using System.Numerics;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using PH.Runtime.Hardware;
using PH.Runtime.Isa;
using PH.Runtime.Memory;

namespace PH.Runtime.Cpu;

/// <summary>
/// ARM946E-S (ARMv5TE) CPU state, statically recompiled function dispatcher,
/// CP15 system coprocessor, IRQ delivery, and exact ARMv5TE fallback executor.
/// </summary>
public sealed class Arm9Cpu
{
    public const uint BiosIrqReturnSentinel = 0xFFFF0028;

    public NdsBus Bus { get; }

    // General-purpose registers R0..R15 (R13=SP, R14=LR, R15=PC)
    public readonly uint[] R = new uint[16];
    public uint Cpsr = 0x0000001F; // System mode, ARM state, IRQs enabled
    public uint Pc;
    public uint LastPc;

    // Banked registers per ARM mode
    private readonly uint[] _usrR8_12 = new uint[5];
    private readonly uint[] _fiqR8_12 = new uint[5];
    private uint _usrSp, _usrLr;
    private uint _fiqSp, _fiqLr, _fiqSpsr;
    private uint _irqSp, _irqLr, _irqSpsr;
    private uint _svcSp, _svcLr, _svcSpsr;
    private uint _abtSp, _abtLr, _abtSpsr;
    private uint _undSp, _undLr, _undSpsr;

    // CP15 control state
    public uint Cp15Control { get; set; } = 0x00052078; // High vectors + ITCM/DTCM enabled
    public uint Cp15DtcmReg { get; set; } = 0x027E000A; // Base 0x027E0000, size 16 KiB
    public uint Cp15ItcmReg { get; set; } = 0x00000020; // Size 32 MiB mirror

    // Execution metrics & dispatch table for statically recompiled C# functions
    public long Cycles;
    public long InstructionsExecuted;
    public long StaticRecompHits;
    public long FallbackSteps;
    public long FrameCount;
    public bool Halted;
    public bool TraceEnabled;

    public Dictionary<uint, Action<Arm9Cpu>> RecompiledFunctions { get; } = new();
    public Dictionary<uint, Func<Arm9Cpu, bool>> NativeHooks { get; } = new();
    public Action? OnVBlankCapture { get; set; }
    public Dictionary<uint, long>? FallbackProfile { get; set; }
    public List<string> Logs { get; } = new();

    private struct DecodeCacheEntry
    {
        public uint Key;
        public uint RawWord;
        public Action<Arm9Cpu>? RecompFn;
        public Func<Arm9Cpu, bool>? NativeHook;
        public DecodedInstruction Inst;
    }

    private readonly DecodeCacheEntry[] _decodeCache = new DecodeCacheEntry[65536];

    public bool FlagN { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x80000000) != 0; set => Cpsr = value ? Cpsr | 0x80000000 : Cpsr & ~0x80000000u; }
    public bool FlagZ { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x40000000) != 0; set => Cpsr = value ? Cpsr | 0x40000000 : Cpsr & ~0x40000000u; }
    public bool FlagC { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x20000000) != 0; set => Cpsr = value ? Cpsr | 0x20000000 : Cpsr & ~0x20000000u; }
    public bool FlagV { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x10000000) != 0; set => Cpsr = value ? Cpsr | 0x10000000 : Cpsr & ~0x10000000u; }
    public bool FlagQ { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x08000000) != 0; set => Cpsr = value ? Cpsr | 0x08000000 : Cpsr & ~0x08000000u; }
    public bool IrqDisabled { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x00000080) != 0; }
    public bool IsThumb { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Cpsr & 0x00000020) != 0; set => Cpsr = value ? Cpsr | 0x00000020u : Cpsr & ~0x00000020u; }

    public Arm9Cpu(NdsBus bus)
    {
        Bus = bus;
        for (int i = 0; i < _decodeCache.Length; i++) _decodeCache[i].Key = 0xFFFFFFFFu;
        RegisterNativeAzepHooks();
        Reset();
    }

    /// <summary>
    /// Registers 100% native ARM9 gameplay hooks verified via Ghidra 12.2 on AZEP overlay_0000:
    /// - 0x020B0328 (PlayerControl::GetMoveAngle): returns 16-bit NDS world movement angle directly from WASD/Gamepad stick!
    /// - 0x020B034C (PlayerControl::GetMoveSpeed): returns 0..0x1000 fixed-point speed directly from WASD/Gamepad stick!
    /// Zero fake screen touches: if mouse touch is active (touchTimer >= 0), falls through to original ARM9 code seamlessly.
    /// </summary>
    private void RegisterNativeAzepHooks()
    {
        if (Bus.Rom.Header.GameCode != "AZEP") return;

        // 0x020B0328: PlayerControl::GetMoveAngle(PlayerControl* this)
        NativeHooks[0x020B0328u] = static cpu =>
        {
            if (cpu.Bus.NativeMoveSpeed <= 0.01f) return false;
            if (cpu.ReadInstructionRawFast(0x020B0328u, false) != 0xE1D016F0u) return false; // Verify overlay_0000 loaded
            uint ctrlPtr = cpu.R[0];
            if (ctrlPtr < 0x02000000u || ctrlPtr >= 0x023FFF00u) return false;
            short touchTimer = (short)cpu.Bus.Read16(ctrlPtr + 0x60u);
            if (touchTimer >= 0) return false; // Let active mouse stylus take priority!

            // Exact NDS FX_Atan2Idx(dx, dz) convention: South (+Y)=0, East (+X)=+0x4000, North (-Y)=±0x8000, West (-X)=-0x4000
            double rad = Math.Atan2(cpu.Bus.NativeMoveX, cpu.Bus.NativeMoveY);
            short angle16 = (short)Math.Round(rad * (32768.0 / Math.PI));
            cpu.R[0] = unchecked((uint)(int)angle16);
            cpu.ReturnToLr();
            return true;
        };

        // 0x020B034C: PlayerControl::GetMoveSpeed(PlayerControl* this)
        NativeHooks[0x020B034Cu] = static cpu =>
        {
            if (cpu.Bus.NativeMoveSpeed <= 0.01f) return false;
            if (cpu.ReadInstructionRawFast(0x020B034Cu, false) != 0xE92D4010u) return false; // Verify overlay_0000 loaded
            uint ctrlPtr = cpu.R[0];
            if (ctrlPtr < 0x02000000u || ctrlPtr >= 0x023FFF00u) return false;
            short touchTimer = (short)cpu.Bus.Read16(ctrlPtr + 0x60u);
            if (touchTimer >= 0) return false; // Let active mouse stylus take priority!

            int speedFx12 = Math.Clamp((int)MathF.Round(cpu.Bus.NativeMoveSpeed * 4096f), 0, 0x1000);
            cpu.R[0] = (uint)speedFx12;
            cpu.ReturnToLr();
            return true;
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReturnToLr()
    {
        uint lr = R[14];
        IsThumb = (lr & 1u) != 0;
        Pc = lr & (IsThumb ? ~1u : ~3u);
        R[15] = Pc;
    }

    public void Reset()
    {
        Array.Clear(R);
        Cpsr = 0x000000DF; // System mode, IRQ+FIQ disabled until crt0 enables them
        Pc = Bus.Rom.Header.Arm9EntryAddress;
        R[13] = 0x03002F7C;
        _irqSp = 0x03003F80;
        _svcSp = 0x03003FC0;
        R[15] = Pc;
        Halted = false;
    }

    public void Log(string message)
    {
        if (Logs.Count < 256)
        {
            Logs.Add(message);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CheckCondition(ArmCondition cond) => cond switch
    {
        ArmCondition.EQ => FlagZ,
        ArmCondition.NE => !FlagZ,
        ArmCondition.CS => FlagC,
        ArmCondition.CC => !FlagC,
        ArmCondition.MI => FlagN,
        ArmCondition.PL => !FlagN,
        ArmCondition.VS => FlagV,
        ArmCondition.VC => !FlagV,
        ArmCondition.HI => FlagC && !FlagZ,
        ArmCondition.LS => !FlagC || FlagZ,
        ArmCondition.GE => FlagN == FlagV,
        ArmCondition.LT => FlagN != FlagV,
        ArmCondition.GT => !FlagZ && (FlagN == FlagV),
        ArmCondition.LE => FlagZ || (FlagN != FlagV),
        ArmCondition.AL or ArmCondition.NV => true,
        _ => false
    };

    /// <summary>
    /// Runs until FrameCount advances by 1 (1:1 VBlank lockstep for smooth 60 FPS PC gameplay).
    /// </summary>
    public void RunOneFrame(long maxSteps = 400_000)
    {
        long targetFrame = FrameCount + 1;
        const long CyclesPerScanline = 2130;
        long nextScanlineCycle = Cycles + CyclesPerScanline;
        long lastTimerCycle = Cycles;

        for (long step = 0; step < maxSteps && FrameCount < targetFrame; step++)
        {
            if (Cycles >= nextScanlineCycle)
            {
                nextScanlineCycle = Cycles + CyclesPerScanline;
                long busDelta = Math.Max(1, (Cycles - lastTimerCycle) >> 1);
                lastTimerCycle = Cycles;
                Bus.Timers.Tick(busDelta, Bus);
                AdvanceScanline();
            }

            if (Bus.GxIrqCountdown > 0 && --Bus.GxIrqCountdown == 0)
            {
                Bus.Gx.CheckGxfifoIrq(Bus);
            }

            if (Bus.HasPendingInterrupt)
            {
                Halted = false;
                if (!IrqDisabled) EnterIrq();
            }

            if (Halted)
            {
                Cycles = nextScanlineCycle;
                continue;
            }

            if (Pc == BiosIrqReturnSentinel)
            {
                ReturnFromBiosIrq();
                continue;
            }

            if (Pc >= 0x02400000 || (Pc < 0x01FF8000 && Pc != 0))
            {
                Log($"[TRAP] PC out of code bounds: 0x{Pc:X8}");
                break;
            }

            uint key = Pc | (IsThumb ? 1u : 0u);
            ref DecodeCacheEntry ce = ref _decodeCache[(Pc >> 1) & 0xFFFF];
            if (ce.Key == key)
            {
                if (ce.NativeHook is not null && ce.NativeHook(this))
                {
                    StaticRecompHits++;
                    continue;
                }
                if (ce.RecompFn is not null)
                {
                    StaticRecompHits++;
                    ce.RecompFn(this);
                    continue;
                }
                uint raw = ReadInstructionRawFast(Pc, IsThumb);
                if (ce.RawWord == raw)
                {
                    FallbackSteps++;
                    if (FallbackProfile is not null) RecordFallbackProfile();
                    ExecuteInstruction(in ce.Inst);
                    continue;
                }
            }

            DispatchUncached(key, ref ce);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadInstructionRawFast(uint pc, bool thumb)
    {
        if (pc >= 0x02000000 && pc < 0x023FFFFC)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(Bus.MainRam.AsSpan((int)(pc & 0x3FFFFFu), 4));
        }
        return thumb
            ? (uint)(Bus.Read16(pc) | (Bus.Read16(pc + 2) << 16))
            : Bus.Read32(pc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordFallbackProfile()
    {
        uint pkey = (Pc & ~0xFFu) | (IsThumb ? 1u : 0u);
        FallbackProfile!.TryGetValue(pkey, out long c);
        FallbackProfile[pkey] = c + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DispatchUncached(uint key, ref DecodeCacheEntry ce)
    {
        ce.Key = key;
        if (NativeHooks.TryGetValue(key, out var hook))
        {
            ce.NativeHook = hook;
            if (hook(this))
            {
                ce.RecompFn = null;
                StaticRecompHits++;
                return;
            }
        }
        else
        {
            ce.NativeHook = null;
        }
        if (RecompiledFunctions.TryGetValue(key, out var fn))
        {
            ce.RecompFn = fn;
            StaticRecompHits++;
            fn(this);
            return;
        }

        ce.RecompFn = null;
        bool thumb = (key & 1u) != 0;
        uint raw = ReadInstructionRawFast(Pc, thumb);
        ce.RawWord = raw;
        ce.Inst = thumb
            ? ThumbDecoder.Decode(Pc, (ushort)(raw & 0xFFFF), (ushort)(raw >> 16))
            : ArmDecoder.Decode(Pc, raw);

        FallbackSteps++;
        if (FallbackProfile is not null) RecordFallbackProfile();
        ExecuteInstruction(in ce.Inst);
    }

    /// <summary>
    /// Runs up to maxSteps instructions/dispatches, advancing VCOUNT and delivering VBlank/PXI IRQs.
    /// </summary>
    public void RunSteps(long maxSteps)
    {
        const long CyclesPerScanline = 2130; // ~67 MHz / (263 * 60 Hz)
        long nextScanlineCycle = Cycles + CyclesPerScanline;
        long lastTimerCycle = Cycles;

        for (long step = 0; step < maxSteps; step++)
        {
            if (Cycles >= nextScanlineCycle)
            {
                nextScanlineCycle = Cycles + CyclesPerScanline;
                long busDelta = Math.Max(1, (Cycles - lastTimerCycle) >> 1);
                lastTimerCycle = Cycles;
                Bus.Timers.Tick(busDelta, Bus);
                AdvanceScanline();
            }

            if (Bus.GxIrqCountdown > 0 && --Bus.GxIrqCountdown == 0)
            {
                Bus.Gx.CheckGxfifoIrq(Bus);
            }

            if (Bus.HasPendingInterrupt)
            {
                Halted = false;
                if (!IrqDisabled)
                {
                    EnterIrq();
                }
            }

            if (Halted)
            {
                Cycles = nextScanlineCycle;
                continue;
            }

            // BIOS IRQ return trampoline sentinel
            if (Pc == BiosIrqReturnSentinel)
            {
                ReturnFromBiosIrq();
                continue;
            }

            if (Pc >= 0x021C0000 || (Pc < 0x01FF8000 && Pc != 0))
            {
                Log($"[TRAP] PC out of code bounds: 0x{Pc:X8} (Thumb={IsThumb}, SP=0x{R[13]:X8}, LR=0x{R[14]:X8})");
                break;
            }

            // Try statically recompiled C# function first (keyed by PC | ThumbBit to prevent ARM/Thumb collisions!)
            if (RecompiledFunctions.TryGetValue(Pc | (IsThumb ? 1u : 0u), out var fn))
            {
                StaticRecompHits++;
                fn(this);
                continue;
            }

            StepSingleInstruction();
        }
    }

    private void AdvanceScanline()
    {
        ushort v = (ushort)((Bus.VCount + 1) % 263);
        Bus.VCount = v;

        // Advance hardware SND_Alarm timers (523,656 Hz) for NNS_SndStrm ocean waves & streaming audio!
        Bus.Sound.TickScanline(Bus.Pxi);

        if (v == 192)
        {
            FrameCount++;
            OnVBlankCapture?.Invoke();
            // Keep SNDiSharedWork (playerStatus, channelStatus, tickCounter, vars) 100% live every VBlank!
            Bus.Pxi.SyncSndSharedWork();
            // ARM7 VBlank service: increment Nitro SDK HW_VBLANK_COUNT (0x027FFC3C) and refresh HW_BUTTON_XY_BUF (0x027FFFA8)
            uint vbCount = Bus.Read32(0x027FFC3C) + 1;
            Bus.Write32(0x027FFC3C, vbCount);
            Bus.Write16(0x027FFFA8, Bus.ExtKeyIn);
            if ((Bus.DispStat & 0x0008) != 0)
            {
                Bus.RequestInterrupt(1u << 0); // VBlank IRQ
            }
        }

        int vmatch = (Bus.DispStat >> 8) | ((Bus.DispStat & 0x80) << 1);
        if (v == vmatch && (Bus.DispStat & 0x0020) != 0)
        {
            Bus.RequestInterrupt(1u << 2); // VCount match IRQ
        }
    }

    private void EnterIrq()
    {
        uint oldCpsr = Cpsr;
        uint returnLr = Pc + 4;

        SwitchMode(Cpsr & 0x1F, 0x12); // IRQ mode
        Cpsr = (Cpsr & ~0x3Fu) | 0x92u; // IRQ mode, ARM state, IRQ disabled
        _irqSpsr = oldCpsr;
        R[14] = returnLr;

        // Replicate NDS ARM9 BIOS 0xFFFF0018 handler:
        // PUSH {r0-r3, r12, lr}; r0 = 0x04000000; lr = BiosIrqReturnSentinel; pc = [DTCM_TOP - 4]
        uint sp = R[13];
        sp -= 24;
        Bus.Write32(sp + 0, R[0]);
        Bus.Write32(sp + 4, R[1]);
        Bus.Write32(sp + 8, R[2]);
        Bus.Write32(sp + 12, R[3]);
        Bus.Write32(sp + 16, R[12]);
        Bus.Write32(sp + 20, R[14]);
        R[13] = sp;

        R[0] = 0x04000000;
        R[14] = BiosIrqReturnSentinel;
        uint userHandler = Bus.Read32(Bus.DtcmBase + Bus.DtcmSizeBytes - 4);
        if (userHandler != 0)
        {
            BranchExchange(userHandler);
        }
        else
        {
            ReturnFromBiosIrq();
        }
    }

    private void ReturnFromBiosIrq()
    {
        uint sp = R[13];
        R[0] = Bus.Read32(sp + 0);
        R[1] = Bus.Read32(sp + 4);
        R[2] = Bus.Read32(sp + 8);
        R[3] = Bus.Read32(sp + 12);
        R[12] = Bus.Read32(sp + 16);
        uint savedLr = Bus.Read32(sp + 20);
        R[13] = sp + 24;

        uint restoredCpsr = _irqSpsr;
        SwitchMode(Cpsr & 0x1F, restoredCpsr & 0x1F);
        Cpsr = restoredCpsr;
        Pc = savedLr - 4;
        if (IsThumb) Pc &= ~1u; else Pc &= ~3u;
        R[15] = Pc;
    }

    public void StepSingleInstruction()
    {
        LastPc = Pc;
        DecodedInstruction inst;

        if (IsThumb)
        {
            ushort hw = Bus.Read16(Pc);
            ushort nextHw = Bus.Read16(Pc + 2);
            inst = ThumbDecoder.Decode(Pc, hw, nextHw);
        }
        else
        {
            uint word = Bus.Read32(Pc);
            inst = ArmDecoder.Decode(Pc, word);
        }

        FallbackSteps++;
        if (FallbackProfile is not null)
        {
            uint key = (Pc & ~0xFFu) | (IsThumb ? 1u : 0u);
            FallbackProfile.TryGetValue(key, out long c);
            FallbackProfile[key] = c + 1;
        }
        ExecuteInstruction(inst);
    }

    public void ExecuteInstruction(in DecodedInstruction inst)
    {
        InstructionsExecuted++;
        Cycles += 2;
        LastPc = inst.Address;
        Bus.DebugLastPc = inst.Address;

        uint pcReadVal = inst.Address + (inst.IsThumb ? 4u : 8u);
        uint nextPc = inst.Address + inst.Size;
        R[15] = pcReadVal;

        if (!CheckCondition(inst.Condition))
        {
            Pc = nextPc;
            R[15] = Pc;
            return;
        }

        bool branched = false;

        switch (inst.Opcode)
        {
            case ArmOpcode.B:
                Pc = inst.DirectBranchTarget!.Value;
                branched = true;
                break;

            case ArmOpcode.Bl:
                R[14] = inst.IsThumb ? (nextPc | 1u) : nextPc;
                Pc = inst.DirectBranchTarget!.Value;
                branched = true;
                break;

            case ArmOpcode.BlxImm:
                R[14] = inst.IsThumb ? (nextPc | 1u) : nextPc;
                IsThumb = inst.TargetIsThumb;
                Pc = inst.DirectBranchTarget!.Value;
                branched = true;
                break;

            case ArmOpcode.Bx:
                BranchExchange(ReadReg(inst.Rm, pcReadVal));
                branched = true;
                break;

            case ArmOpcode.BlxReg:
                {
                    uint target = ReadReg(inst.Rm, pcReadVal);
                    R[14] = inst.IsThumb ? (nextPc | 1u) : nextPc;
                    BranchExchange(target);
                    branched = true;
                }
                break;

            case ArmOpcode.And:
            case ArmOpcode.Eor:
            case ArmOpcode.Sub:
            case ArmOpcode.Rsb:
            case ArmOpcode.Add:
            case ArmOpcode.Adc:
            case ArmOpcode.Sbc:
            case ArmOpcode.Rsc:
            case ArmOpcode.Tst:
            case ArmOpcode.Teq:
            case ArmOpcode.Cmp:
            case ArmOpcode.Cmn:
            case ArmOpcode.Orr:
            case ArmOpcode.Mov:
            case ArmOpcode.Bic:
            case ArmOpcode.Mvn:
                branched = ExecuteAlu(inst, pcReadVal);
                break;

            case ArmOpcode.Mul:
                {
                    uint res = R[inst.Rm] * R[inst.Rs];
                    R[inst.Rd] = res;
                    if (inst.SetFlags) SetNz(res);
                }
                break;

            case ArmOpcode.Mla:
                {
                    uint res = R[inst.Rm] * R[inst.Rs] + R[inst.Rn];
                    R[inst.Rd] = res;
                    if (inst.SetFlags) SetNz(res);
                }
                break;

            case ArmOpcode.Umull:
                {
                    ulong res = (ulong)R[inst.Rm] * R[inst.Rs];
                    R[inst.Rn] = (uint)res;
                    R[inst.Rd] = (uint)(res >> 32);
                    if (inst.SetFlags) SetNz64(res);
                }
                break;

            case ArmOpcode.Umlal:
                {
                    ulong acc = ((ulong)R[inst.Rd] << 32) | R[inst.Rn];
                    ulong res = acc + (ulong)R[inst.Rm] * R[inst.Rs];
                    R[inst.Rn] = (uint)res;
                    R[inst.Rd] = (uint)(res >> 32);
                    if (inst.SetFlags) SetNz64(res);
                }
                break;

            case ArmOpcode.Smull:
                {
                    long res = (long)(int)R[inst.Rm] * (int)R[inst.Rs];
                    R[inst.Rn] = (uint)res;
                    R[inst.Rd] = (uint)(res >> 32);
                    if (inst.SetFlags) SetNz64((ulong)res);
                }
                break;

            case ArmOpcode.Smlal:
                {
                    long acc = ((long)R[inst.Rd] << 32) | R[inst.Rn];
                    long res = acc + (long)(int)R[inst.Rm] * (int)R[inst.Rs];
                    R[inst.Rn] = (uint)res;
                    R[inst.Rd] = (uint)(res >> 32);
                    if (inst.SetFlags) SetNz64((ulong)res);
                }
                break;

            case ArmOpcode.SmlaXy:
            case ArmOpcode.SmulXy:
            case ArmOpcode.SmlawY:
            case ArmOpcode.SmulwY:
            case ArmOpcode.SmlalXy:
                ExecuteDspMultiply(inst);
                break;

            case ArmOpcode.Clz:
                R[inst.Rd] = (uint)BitOperations.LeadingZeroCount(R[inst.Rm]);
                break;

            case ArmOpcode.Qadd:
            case ArmOpcode.Qsub:
            case ArmOpcode.Qdadd:
            case ArmOpcode.Qdsub:
                ExecuteSaturatingDsp(inst);
                break;

            case ArmOpcode.Ldr:
            case ArmOpcode.Str:
            case ArmOpcode.Ldrb:
            case ArmOpcode.Strb:
            case ArmOpcode.Ldrh:
            case ArmOpcode.Strh:
            case ArmOpcode.Ldrsb:
            case ArmOpcode.Ldrsh:
            case ArmOpcode.Ldrd:
            case ArmOpcode.Strd:
                branched = ExecuteLoadStore(inst, pcReadVal);
                break;

            case ArmOpcode.Ldm:
            case ArmOpcode.Stm:
                branched = ExecuteLdmStm(inst, pcReadVal);
                break;

            case ArmOpcode.Swp:
                {
                    uint addr = R[inst.Rn];
                    uint oldVal = BitOperations.RotateRight(Bus.Read32(addr), (int)(addr & 3) * 8);
                    Bus.Write32(addr, R[inst.Rm]);
                    R[inst.Rd] = oldVal;
                }
                break;

            case ArmOpcode.Swpb:
                {
                    uint addr = R[inst.Rn];
                    byte oldVal = Bus.Read8(addr);
                    Bus.Write8(addr, (byte)R[inst.Rm]);
                    R[inst.Rd] = oldVal;
                }
                break;

            case ArmOpcode.Mrs:
                R[inst.Rd] = inst.SBit ? GetCurrentSpsr() : Cpsr;
                break;

            case ArmOpcode.MsrReg:
            case ArmOpcode.MsrImm:
                {
                    uint val = inst.Opcode == ArmOpcode.MsrImm ? inst.Immediate : R[inst.Rm];
                    WritePsr(inst.SBit, inst.FieldMask, val);
                }
                break;

            case ArmOpcode.Swi:
                {
                    uint swiNum = inst.IsThumb ? inst.Immediate : (inst.Immediate >> 16);
                    BiosSwi.Execute(this, swiNum);
                }
                break;

            case ArmOpcode.Mcr:
                ExecuteMcr(inst);
                break;

            case ArmOpcode.Mrc:
                ExecuteMrc(inst);
                break;

            case ArmOpcode.Pld:
            case ArmOpcode.Cdp:
            case ArmOpcode.Ldc:
            case ArmOpcode.Stc:
            case ArmOpcode.Bkpt:
                break;

            default:
                Log($"[CPU] Unknown instruction 0x{inst.RawWord:X8} at 0x{inst.Address:X8} (Thumb={inst.IsThumb})");
                break;
        }

        if (!branched)
        {
            Pc = nextPc;
            R[15] = Pc;
        }
    }

    private bool ExecuteAlu(in DecodedInstruction inst, uint pcReadVal)
    {
        uint rnVal = inst.Rn == 15
            ? (inst.IsThumb ? (inst.IsImmediate ? (pcReadVal & ~3u) : pcReadVal) : (inst.ShiftByRegister ? pcReadVal + 4 : pcReadVal))
            : R[inst.Rn];

        uint op2 = EvalShifterOperand(inst, pcReadVal, out bool shifterCarry);
        uint res = 0;
        bool writeRd = true;

        switch (inst.Opcode)
        {
            case ArmOpcode.And:
                res = rnVal & op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
            case ArmOpcode.Eor:
                res = rnVal ^ op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
            case ArmOpcode.Sub:
                res = SubWithFlags(rnVal, op2, true, inst.SetFlags);
                break;
            case ArmOpcode.Rsb:
                res = SubWithFlags(op2, rnVal, true, inst.SetFlags);
                break;
            case ArmOpcode.Add:
                res = AddWithFlags(rnVal, op2, false, inst.SetFlags);
                break;
            case ArmOpcode.Adc:
                res = AddWithFlags(rnVal, op2, FlagC, inst.SetFlags);
                break;
            case ArmOpcode.Sbc:
                res = SubWithFlags(rnVal, op2, FlagC, inst.SetFlags);
                break;
            case ArmOpcode.Rsc:
                res = SubWithFlags(op2, rnVal, FlagC, inst.SetFlags);
                break;
            case ArmOpcode.Tst:
                SetLogicalFlags(rnVal & op2, shifterCarry);
                writeRd = false;
                break;
            case ArmOpcode.Teq:
                SetLogicalFlags(rnVal ^ op2, shifterCarry);
                writeRd = false;
                break;
            case ArmOpcode.Cmp:
                SubWithFlags(rnVal, op2, true, true);
                writeRd = false;
                break;
            case ArmOpcode.Cmn:
                AddWithFlags(rnVal, op2, false, true);
                writeRd = false;
                break;
            case ArmOpcode.Orr:
                res = rnVal | op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
            case ArmOpcode.Mov:
                res = op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
            case ArmOpcode.Bic:
                res = rnVal & ~op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
            case ArmOpcode.Mvn:
                res = ~op2;
                if (inst.SetFlags) SetLogicalFlags(res, shifterCarry);
                break;
        }

        if (!writeRd)
        {
            return false;
        }

        if (inst.Rd == 15)
        {
            if (inst.SetFlags && !inst.IsThumb)
            {
                uint spsr = GetCurrentSpsr();
                SwitchMode(Cpsr & 0x1F, spsr & 0x1F);
                Cpsr = spsr;
            }
            Pc = IsThumb ? (res & ~1u) : (res & ~3u);
            R[15] = Pc;
            return true;
        }

        R[inst.Rd] = res;
        return false;
    }

    private uint EvalShifterOperand(in DecodedInstruction inst, uint pcReadVal, out bool carryOut)
    {
        carryOut = FlagC;

        if (inst.IsImmediate)
        {
            if (inst.ShiftAmount != 0)
            {
                carryOut = (inst.Immediate & 0x80000000) != 0;
            }
            return inst.Immediate;
        }

        uint rmVal = inst.Rm == 15
            ? (inst.ShiftByRegister ? pcReadVal + 4 : pcReadVal)
            : R[inst.Rm];

        int amount;
        if (inst.ShiftByRegister)
        {
            amount = (int)(R[inst.Rs] & 0xFF);
            if (amount == 0) return rmVal;
        }
        else
        {
            amount = inst.ShiftAmount;
            if (amount == 0)
            {
                switch (inst.ShiftType)
                {
                    case ShiftType.Lsl:
                        return rmVal;
                    case ShiftType.Lsr:
                        carryOut = (rmVal & 0x80000000) != 0;
                        return 0;
                    case ShiftType.Asr:
                        carryOut = (rmVal & 0x80000000) != 0;
                        return carryOut ? 0xFFFFFFFF : 0u;
                    case ShiftType.Ror: // RRX
                        carryOut = (rmVal & 1) != 0;
                        return (FlagC ? 0x80000000u : 0u) | (rmVal >> 1);
                }
            }
        }

        switch (inst.ShiftType)
        {
            case ShiftType.Lsl:
                if (amount < 32)
                {
                    carryOut = ((rmVal >> (32 - amount)) & 1) != 0;
                    return rmVal << amount;
                }
                carryOut = amount == 32 && (rmVal & 1) != 0;
                return 0;

            case ShiftType.Lsr:
                if (amount < 32)
                {
                    carryOut = ((rmVal >> (amount - 1)) & 1) != 0;
                    return rmVal >> amount;
                }
                carryOut = amount == 32 && (rmVal & 0x80000000) != 0;
                return 0;

            case ShiftType.Asr:
                if (amount < 32)
                {
                    carryOut = ((rmVal >> (amount - 1)) & 1) != 0;
                    return (uint)((int)rmVal >> amount);
                }
                carryOut = (rmVal & 0x80000000) != 0;
                return carryOut ? 0xFFFFFFFF : 0u;

            case ShiftType.Ror:
                {
                    int rot = amount & 31;
                    uint res = rot == 0 ? rmVal : BitOperations.RotateRight(rmVal, rot);
                    carryOut = (res & 0x80000000) != 0;
                    return res;
                }
        }

        return rmVal;
    }

    private bool ExecuteLoadStore(in DecodedInstruction inst, uint pcReadVal)
    {
        uint baseAddr = inst.Rn == 15
            ? (inst.IsThumb ? (pcReadVal & ~3u) : pcReadVal)
            : R[inst.Rn];

        uint offset = inst.IsImmediate
            ? inst.Immediate
            : EvalShifterOperand(inst, pcReadVal, out _);

        uint ea = inst.PreIndex
            ? (inst.AddOffset ? baseAddr + offset : baseAddr - offset)
            : baseAddr;

        uint writeBackAddr = inst.AddOffset ? baseAddr + offset : baseAddr - offset;
        bool branched = false;

        switch (inst.Opcode)
        {
            case ArmOpcode.Ldr:
                {
                    uint val = BitOperations.RotateRight(Bus.Read32(ea), (int)(ea & 3) * 8);
                    if (inst.WriteBack && inst.Rn != 15 && inst.Rn != inst.Rd) R[inst.Rn] = writeBackAddr;
                    if (inst.Rd == 15)
                    {
                        BranchExchange(val);
                        branched = true;
                    }
                    else
                    {
                        R[inst.Rd] = val;
                    }
                    return branched;
                }
            case ArmOpcode.Str:
                {
                    uint val = inst.Rd == 15 ? pcReadVal + 4 : R[inst.Rd];
                    Bus.Write32(ea, val);
                    break;
                }
            case ArmOpcode.Ldrb:
                R[inst.Rd] = Bus.Read8(ea);
                break;
            case ArmOpcode.Strb:
                Bus.Write8(ea, (byte)R[inst.Rd]);
                break;
            case ArmOpcode.Ldrh:
                R[inst.Rd] = Bus.Read16(ea);
                break;
            case ArmOpcode.Strh:
                Bus.Write16(ea, (ushort)R[inst.Rd]);
                break;
            case ArmOpcode.Ldrsb:
                R[inst.Rd] = (uint)(sbyte)Bus.Read8(ea);
                break;
            case ArmOpcode.Ldrsh:
                R[inst.Rd] = (uint)(short)Bus.Read16(ea);
                break;
            case ArmOpcode.Ldrd:
                R[inst.Rd] = Bus.Read32(ea);
                R[inst.Rd + 1] = Bus.Read32(ea + 4);
                break;
            case ArmOpcode.Strd:
                Bus.Write32(ea, R[inst.Rd]);
                Bus.Write32(ea + 4, R[inst.Rd + 1]);
                break;
        }

        if (inst.WriteBack && inst.Rn != 15)
        {
            bool isLoadToRn = inst.Opcode is ArmOpcode.Ldr or ArmOpcode.Ldrb or ArmOpcode.Ldrh or ArmOpcode.Ldrsb or ArmOpcode.Ldrsh or ArmOpcode.Ldrd
                && inst.Rn == inst.Rd;
            if (!isLoadToRn)
            {
                R[inst.Rn] = writeBackAddr;
            }
        }

        return false;
    }

    private bool ExecuteLdmStm(in DecodedInstruction inst, uint pcReadVal)
    {
        ushort list = inst.RegisterList;
        int regCount = BitOperations.PopCount(list);
        uint baseAddr = R[inst.Rn];
        uint startAddr;
        uint finalAddr;

        if (inst.AddOffset)
        {
            startAddr = inst.PreIndex ? baseAddr + 4 : baseAddr;
            finalAddr = baseAddr + (uint)(regCount * 4);
        }
        else
        {
            finalAddr = baseAddr - (uint)(regCount * 4);
            startAddr = inst.PreIndex ? finalAddr : finalAddr + 4;
        }

        bool branched = false;
        uint addr = startAddr;
        uint mode = Cpsr & 0x1F;
        bool inUserOrSys = mode is 0x10 or 0x1F;

        if (inst.Opcode == ArmOpcode.Ldm)
        {
            bool rnInList = (list & (1 << inst.Rn)) != 0;
            uint loadedPc = 0;
            bool loadsPc = (list & (1 << 15)) != 0;
            bool userBank = inst.SBit && !loadsPc && !inUserOrSys;

            for (int r = 0; r < 16; r++)
            {
                if ((list & (1 << r)) == 0) continue;
                uint val = Bus.Read32(addr);
                addr += 4;
                if (r == 15)
                {
                    loadedPc = val;
                }
                else if (userBank && r == 13)
                {
                    _usrSp = val;
                }
                else if (userBank && r == 14)
                {
                    _usrLr = val;
                }
                else if (userBank && mode == 0x11 && r is >= 8 and <= 12)
                {
                    _usrR8_12[r - 8] = val;
                }
                else
                {
                    R[r] = val;
                }
            }

            if (inst.WriteBack && !rnInList)
            {
                R[inst.Rn] = finalAddr;
            }

            if (loadsPc)
            {
                if (inst.SBit)
                {
                    uint spsr = GetCurrentSpsr();
                    SwitchMode(Cpsr & 0x1F, spsr & 0x1F);
                    Cpsr = spsr;
                    Pc = IsThumb ? (loadedPc & ~1u) : (loadedPc & ~3u);
                    R[15] = Pc;
                }
                else
                {
                    BranchExchange(loadedPc);
                }
                branched = true;
            }
        }
        else // STM
        {
            bool userBank = inst.SBit && !inUserOrSys;
            for (int r = 0; r < 16; r++)
            {
                if ((list & (1 << r)) == 0) continue;
                uint val;
                if (r == 15) val = pcReadVal + 4;
                else if (userBank && r == 13) val = _usrSp;
                else if (userBank && r == 14) val = _usrLr;
                else if (userBank && mode == 0x11 && r is >= 8 and <= 12) val = _usrR8_12[r - 8];
                else val = R[r];

                Bus.Write32(addr, val);
                addr += 4;
            }
            if (inst.WriteBack)
            {
                R[inst.Rn] = finalAddr;
            }
        }

        return branched;
    }

    private void ExecuteDspMultiply(in DecodedInstruction inst)
    {
        short x = (inst.FieldMask & 1) != 0 ? (short)(R[inst.Rm] >> 16) : (short)R[inst.Rm];
        short y = (inst.FieldMask & 2) != 0 ? (short)(R[inst.Rs] >> 16) : (short)R[inst.Rs];

        switch (inst.Opcode)
        {
            case ArmOpcode.SmulXy:
                R[inst.Rd] = (uint)(x * y);
                break;
            case ArmOpcode.SmlaXy:
                {
                    long sum = (long)(x * y) + (int)R[inst.Rn];
                    if (sum > int.MaxValue || sum < int.MinValue) FlagQ = true;
                    R[inst.Rd] = (uint)(int)sum;
                }
                break;
            case ArmOpcode.SmulwY:
                R[inst.Rd] = (uint)(((long)(int)R[inst.Rm] * y) >> 16);
                break;
            case ArmOpcode.SmlawY:
                {
                    long sum = (((long)(int)R[inst.Rm] * y) >> 16) + (int)R[inst.Rn];
                    if (sum > int.MaxValue || sum < int.MinValue) FlagQ = true;
                    R[inst.Rd] = (uint)(int)sum;
                }
                break;
            case ArmOpcode.SmlalXy:
                {
                    long acc = ((long)R[inst.Rd] << 32) | R[inst.Rn];
                    long res = acc + (long)(x * y);
                    R[inst.Rn] = (uint)res;
                    R[inst.Rd] = (uint)(res >> 32);
                }
                break;
        }
    }

    private void ExecuteSaturatingDsp(in DecodedInstruction inst)
    {
        long rm = (int)R[inst.Rm];
        long rn = (int)R[inst.Rn];

        if (inst.Opcode is ArmOpcode.Qdadd or ArmOpcode.Qdsub)
        {
            rn = Saturate32(rn * 2);
        }

        long res = inst.Opcode is ArmOpcode.Qadd or ArmOpcode.Qdadd ? rm + rn : rm - rn;
        R[inst.Rd] = (uint)(int)Saturate32(res);
    }

    private long Saturate32(long val)
    {
        if (val > int.MaxValue) { FlagQ = true; return int.MaxValue; }
        if (val < int.MinValue) { FlagQ = true; return int.MinValue; }
        return val;
    }

    private void ExecuteMcr(in DecodedInstruction inst)
    {
        if (inst.Coprocessor != 15) return;
        uint val = R[inst.Rd];

        if (inst.Rn == 1 && inst.Rm == 0 && inst.CpOpc2 == 0)
        {
            Cp15Control = val;
            Bus.DtcmEnabled = (val & (1u << 16)) != 0;
            Bus.ItcmEnabled = (val & (1u << 18)) != 0;
        }
        else if (inst.Rn == 9 && inst.Rm == 1 && inst.CpOpc2 == 0)
        {
            Cp15DtcmReg = val;
            Bus.DtcmBase = val & 0xFFFFF000;
            uint shift = (val >> 1) & 0x1F;
            Bus.DtcmSizeBytes = Math.Max(0x4000u, 512u << (int)shift);
        }
        else if (inst.Rn == 9 && inst.Rm == 1 && inst.CpOpc2 == 1)
        {
            Cp15ItcmReg = val;
            uint shift = (val >> 1) & 0x1F;
            Bus.ItcmSizeBytes = 512u << (int)shift;
        }
        else if (inst.Rn == 7 && inst.Rm == 0 && inst.CpOpc2 == 4)
        {
            Halted = true; // Wait For Interrupt (WFI)
        }
    }

    private void ExecuteMrc(in DecodedInstruction inst)
    {
        if (inst.Coprocessor != 15) return;
        uint val = (inst.Rn, inst.Rm, inst.CpOpc2) switch
        {
            (0, 0, 0) => 0x41059461u, // ARM946E-S Main ID
            (1, 0, 0) => Cp15Control,
            (9, 1, 0) => Cp15DtcmReg,
            (9, 1, 1) => Cp15ItcmReg,
            _ => 0u
        };

        if (inst.Rd == 15)
        {
            Cpsr = (Cpsr & 0x0FFFFFFF) | (val & 0xF0000000);
        }
        else
        {
            R[inst.Rd] = val;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ExecArm(uint address, uint rawWord)
    {
        var inst = ArmDecoder.Decode(address, rawWord);
        ExecuteInstruction(in inst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ExecThumb(uint address, ushort hw, ushort nextHw = 0)
    {
        var inst = ThumbDecoder.Decode(address, hw, nextHw);
        ExecuteInstruction(in inst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetCmp(uint a, uint b) => SubWithFlags(a, b, true, true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTst(uint a, uint b) => SetLogicalFlags(a & b, FlagC);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint AddS(uint a, uint b) => AddWithFlags(a, b, false, true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint SubS(uint a, uint b) => SubWithFlags(a, b, true, true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Load32Rot(uint addr) => BitOperations.RotateRight(Bus.Read32(addr), (int)(addr & 3) * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BranchExchange(uint target)
    {
        IsThumb = (target & 1) != 0;
        Pc = IsThumb ? (target & ~1u) : (target & ~3u);
        R[15] = Pc;
    }

    private uint ReadReg(byte r, uint pcReadVal) => r == 15 ? pcReadVal : R[r];

    private void SetNz(uint res)
    {
        FlagN = (res & 0x80000000) != 0;
        FlagZ = res == 0;
    }

    private void SetNz64(ulong res)
    {
        FlagN = (res & 0x8000000000000000UL) != 0;
        FlagZ = res == 0;
    }

    private void SetLogicalFlags(uint res, bool carry)
    {
        FlagN = (res & 0x80000000) != 0;
        FlagZ = res == 0;
        FlagC = carry;
    }

    private uint AddWithFlags(uint a, uint b, bool carryIn, bool setFlags)
    {
        ulong wide = (ulong)a + b + (carryIn ? 1UL : 0UL);
        uint res = (uint)wide;
        if (setFlags)
        {
            FlagN = (res & 0x80000000) != 0;
            FlagZ = res == 0;
            FlagC = wide > 0xFFFFFFFFUL;
            FlagV = ((~(a ^ b) & (a ^ res)) & 0x80000000) != 0;
        }
        return res;
    }

    private uint SubWithFlags(uint a, uint b, bool carryIn, bool setFlags)
    {
        ulong borrow = carryIn ? 0UL : 1UL;
        ulong wide = (ulong)a - b - borrow;
        uint res = (uint)wide;
        if (setFlags)
        {
            FlagN = (res & 0x80000000) != 0;
            FlagZ = res == 0;
            FlagC = (ulong)a >= (ulong)b + borrow;
            FlagV = (((a ^ b) & (a ^ res)) & 0x80000000) != 0;
        }
        return res;
    }

    private void WritePsr(bool spsr, byte fieldMask, uint val)
    {
        uint mask = 0;
        if ((fieldMask & 1) != 0) mask |= 0x000000FF;
        if ((fieldMask & 2) != 0) mask |= 0x0000FF00;
        if ((fieldMask & 4) != 0) mask |= 0x00FF0000;
        if ((fieldMask & 8) != 0) mask |= 0xFF000000;

        if (spsr)
        {
            SetCurrentSpsr((GetCurrentSpsr() & ~mask) | (val & mask));
        }
        else
        {
            uint oldMode = Cpsr & 0x1F;
            uint newCpsr = (Cpsr & ~mask) | (val & mask);
            uint newMode = newCpsr & 0x1F;
            if (oldMode != newMode)
            {
                SwitchMode(oldMode, newMode);
            }
            Cpsr = newCpsr;
        }
    }

    private void SwitchMode(uint oldMode, uint newMode)
    {
        if (oldMode == newMode) return;

        // Save old banked SP/LR (and R8..R12 for FIQ)
        switch (oldMode)
        {
            case 0x10: case 0x1F: _usrSp = R[13]; _usrLr = R[14]; break;
            case 0x11:
                for (int i = 0; i < 5; i++) _fiqR8_12[i] = R[8 + i];
                _fiqSp = R[13]; _fiqLr = R[14];
                break;
            case 0x12: _irqSp = R[13]; _irqLr = R[14]; break;
            case 0x13: _svcSp = R[13]; _svcLr = R[14]; break;
            case 0x17: _abtSp = R[13]; _abtLr = R[14]; break;
            case 0x1B: _undSp = R[13]; _undLr = R[14]; break;
        }
        if (oldMode != 0x11 && newMode == 0x11)
        {
            for (int i = 0; i < 5; i++) _usrR8_12[i] = R[8 + i];
        }
        else if (oldMode == 0x11 && newMode != 0x11)
        {
            for (int i = 0; i < 5; i++) R[8 + i] = _usrR8_12[i];
        }

        // Load new banked SP/LR
        switch (newMode)
        {
            case 0x10: case 0x1F: R[13] = _usrSp; R[14] = _usrLr; break;
            case 0x11:
                for (int i = 0; i < 5; i++) R[8 + i] = _fiqR8_12[i];
                R[13] = _fiqSp; R[14] = _fiqLr;
                break;
            case 0x12: R[13] = _irqSp; R[14] = _irqLr; break;
            case 0x13: R[13] = _svcSp; R[14] = _svcLr; break;
            case 0x17: R[13] = _abtSp; R[14] = _abtLr; break;
            case 0x1B: R[13] = _undSp; R[14] = _undLr; break;
        }
    }

    private uint GetCurrentSpsr() => (Cpsr & 0x1F) switch
    {
        0x11 => _fiqSpsr,
        0x12 => _irqSpsr,
        0x13 => _svcSpsr,
        0x17 => _abtSpsr,
        0x1B => _undSpsr,
        _ => Cpsr
    };

    private void SetCurrentSpsr(uint val)
    {
        switch (Cpsr & 0x1F)
        {
            case 0x11: _fiqSpsr = val; break;
            case 0x12: _irqSpsr = val; break;
            case 0x13: _svcSpsr = val; break;
            case 0x17: _abtSpsr = val; break;
            case 0x1B: _undSpsr = val; break;
        }
    }
}
