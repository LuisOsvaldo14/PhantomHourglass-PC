namespace PH.Runtime.Isa;

public enum ArmCondition : byte
{
    EQ = 0x0, // Z == 1
    NE = 0x1, // Z == 0
    CS = 0x2, // C == 1 (HS)
    CC = 0x3, // C == 0 (LO)
    MI = 0x4, // N == 1
    PL = 0x5, // N == 0
    VS = 0x6, // V == 1
    VC = 0x7, // V == 0
    HI = 0x8, // C == 1 && Z == 0
    LS = 0x9, // C == 0 || Z == 1
    GE = 0xA, // N == V
    LT = 0xB, // N != V
    GT = 0xC, // Z == 0 && N == V
    LE = 0xD, // Z == 1 || N != V
    AL = 0xE, // Always
    NV = 0xF  // Unconditional extension in ARMv5
}

public enum ShiftType : byte
{
    Lsl = 0,
    Lsr = 1,
    Asr = 2,
    Ror = 3
}

public enum ArmOpcode : byte
{
    Unknown = 0,

    // Data Processing (16 standard ALU ops)
    And, Eor, Sub, Rsb, Add, Adc, Sbc, Rsc,
    Tst, Teq, Cmp, Cmn, Orr, Mov, Bic, Mvn,

    // Multiply & DSP Multiply
    Mul, Mla, Umull, Umlal, Smull, Smlal,
    SmlaXy, SmlawY, SmulwY, SmlalXy, SmulXy,

    // Saturating DSP & Misc
    Clz, Qadd, Qsub, Qdadd, Qdsub,

    // Branch
    B, Bl, Bx, BlxReg, BlxImm,

    // Load / Store
    Ldr, Str, Ldrb, Strb,
    Ldrh, Strh, Ldrsb, Ldrsh,
    Ldrd, Strd,
    Ldm, Stm,
    Swp, Swpb,

    // Status Registers
    Mrs, MsrReg, MsrImm,

    // Coprocessor / System / Hints
    Swi, Bkpt, Mcr, Mrc, Cdp, Ldc, Stc, Pld
}

/// <summary>
/// Decoded ARMv5TE (32-bit ARM or 16-bit Thumb) instruction with full semantic metadata
/// suitable for both disassembly/CFG analysis and static C# code generation.
/// </summary>
public readonly struct DecodedInstruction
{
    public uint Address { get; init; }
    public uint RawWord { get; init; }
    public byte Size { get; init; } // 4 for ARM or 32-bit Thumb BL/BLX, 2 for 16-bit Thumb
    public bool IsThumb { get; init; }
    public ArmCondition Condition { get; init; }
    public ArmOpcode Opcode { get; init; }

    public byte Rd { get; init; }
    public byte Rn { get; init; }
    public byte Rm { get; init; }
    public byte Rs { get; init; }

    public bool SetFlags { get; init; }
    public bool IsImmediate { get; init; }
    public uint Immediate { get; init; }
    public int SignedOffset { get; init; }

    public ShiftType ShiftType { get; init; }
    public byte ShiftAmount { get; init; }
    public bool ShiftByRegister { get; init; }

    // Load/Store flags
    public bool PreIndex { get; init; }
    public bool AddOffset { get; init; }
    public bool WriteBack { get; init; }
    public bool SBit { get; init; } // LDM/STM user bank or CPSR restore; PSR SPSR select
    public ushort RegisterList { get; init; }

    // PSR / DSP / Coprocessor extras
    public byte FieldMask { get; init; }     // MSR field mask (c,x,s,f) or DSP x/y flags (bit0=x, bit1=y)
    public byte Coprocessor { get; init; }   // p0..p15
    public byte CpOpc1 { get; init; }
    public byte CpOpc2 { get; init; }

    public bool IsUnconditional => Condition is ArmCondition.AL or ArmCondition.NV;

    public bool WritesPc =>
        Opcode switch
        {
            ArmOpcode.B or ArmOpcode.Bl or ArmOpcode.Bx or ArmOpcode.BlxReg or ArmOpcode.BlxImm => true,
            ArmOpcode.Ldm => (RegisterList & (1 << 15)) != 0,
            ArmOpcode.Ldr or ArmOpcode.And or ArmOpcode.Eor or ArmOpcode.Sub or ArmOpcode.Rsb
                or ArmOpcode.Add or ArmOpcode.Adc or ArmOpcode.Sbc or ArmOpcode.Rsc
                or ArmOpcode.Orr or ArmOpcode.Mov or ArmOpcode.Bic or ArmOpcode.Mvn => Rd == 15,
            _ => false
        };

    public uint? DirectBranchTarget =>
        Opcode switch
        {
            ArmOpcode.B or ArmOpcode.Bl => (uint)(Address + (IsThumb ? 4 : 8) + SignedOffset),
            ArmOpcode.BlxImm => IsThumb
                ? (uint)((Address + 4 + SignedOffset) & ~3)
                : (uint)(Address + 8 + SignedOffset),
            _ => null
        };

    public bool TargetIsThumb =>
        Opcode switch
        {
            ArmOpcode.BlxImm => !IsThumb,
            ArmOpcode.B or ArmOpcode.Bl => IsThumb,
            _ => IsThumb
        };

    public string FormatDisassembly()
    {
        string cond = Condition == ArmCondition.AL || Condition == ArmCondition.NV
            ? ""
            : Condition.ToString().ToLowerInvariant();
        string s = SetFlags && Opcode is not (ArmOpcode.Cmp or ArmOpcode.Cmn or ArmOpcode.Tst or ArmOpcode.Teq)
            ? "s"
            : "";

        return Opcode switch
        {
            ArmOpcode.B => $"b{cond} 0x{DirectBranchTarget:X8}",
            ArmOpcode.Bl => $"bl{cond} 0x{DirectBranchTarget:X8}",
            ArmOpcode.BlxImm => $"blx 0x{DirectBranchTarget:X8}",
            ArmOpcode.Bx => $"bx{cond} {Reg(Rm)}",
            ArmOpcode.BlxReg => $"blx{cond} {Reg(Rm)}",
            ArmOpcode.Swi => $"swi{cond} 0x{Immediate:X}",
            ArmOpcode.Pld => "pld [...]",
            ArmOpcode.Bkpt => $"bkpt 0x{Immediate:X}",
            ArmOpcode.Clz => $"clz{cond} {Reg(Rd)}, {Reg(Rm)}",
            ArmOpcode.Mov or ArmOpcode.Mvn => $"{Opcode.ToString().ToLowerInvariant()}{cond}{s} {Reg(Rd)}, {FormatOp2()}",
            ArmOpcode.Cmp or ArmOpcode.Cmn or ArmOpcode.Tst or ArmOpcode.Teq => $"{Opcode.ToString().ToLowerInvariant()}{cond} {Reg(Rn)}, {FormatOp2()}",
            ArmOpcode.And or ArmOpcode.Eor or ArmOpcode.Sub or ArmOpcode.Rsb
                or ArmOpcode.Add or ArmOpcode.Adc or ArmOpcode.Sbc or ArmOpcode.Rsc
                or ArmOpcode.Orr or ArmOpcode.Bic => $"{Opcode.ToString().ToLowerInvariant()}{cond}{s} {Reg(Rd)}, {Reg(Rn)}, {FormatOp2()}",
            ArmOpcode.Mul => $"mul{cond}{s} {Reg(Rd)}, {Reg(Rm)}, {Reg(Rs)}",
            ArmOpcode.Mla => $"mla{cond}{s} {Reg(Rd)}, {Reg(Rm)}, {Reg(Rs)}, {Reg(Rn)}",
            ArmOpcode.Umull or ArmOpcode.Umlal or ArmOpcode.Smull or ArmOpcode.Smlal =>
                $"{Opcode.ToString().ToLowerInvariant()}{cond}{s} {Reg(Rn)}, {Reg(Rd)}, {Reg(Rm)}, {Reg(Rs)}",
            ArmOpcode.Ldr or ArmOpcode.Str or ArmOpcode.Ldrb or ArmOpcode.Strb
                or ArmOpcode.Ldrh or ArmOpcode.Strh or ArmOpcode.Ldrsb or ArmOpcode.Ldrsh
                or ArmOpcode.Ldrd or ArmOpcode.Strd => FormatLoadStore(cond),
            ArmOpcode.Ldm or ArmOpcode.Stm => FormatLdmStm(cond),
            ArmOpcode.Mrs => $"mrs{cond} {Reg(Rd)}, {(SBit ? "spsr" : "cpsr")}",
            ArmOpcode.MsrReg => $"msr{cond} {(SBit ? "spsr" : "cpsr")}_{FieldMask:X}, {Reg(Rm)}",
            ArmOpcode.MsrImm => $"msr{cond} {(SBit ? "spsr" : "cpsr")}_{FieldMask:X}, #0x{Immediate:X}",
            ArmOpcode.Mcr => $"mcr{cond} p{Coprocessor}, {CpOpc1}, {Reg(Rd)}, c{Rn}, c{Rm}, {CpOpc2}",
            ArmOpcode.Mrc => $"mrc{cond} p{Coprocessor}, {CpOpc1}, {Reg(Rd)}, c{Rn}, c{Rm}, {CpOpc2}",
            ArmOpcode.Unknown => $".word 0x{RawWord:X8}",
            _ => $"{Opcode.ToString().ToLowerInvariant()}{cond} r{Rd}, r{Rn}, r{Rm}"
        };
    }

    private string FormatOp2()
    {
        if (IsImmediate)
        {
            return $"#0x{Immediate:X}";
        }
        if (ShiftByRegister)
        {
            return $"{Reg(Rm)}, {ShiftType.ToString().ToLowerInvariant()} {Reg(Rs)}";
        }
        if (ShiftAmount == 0 && ShiftType == ShiftType.Lsl)
        {
            return Reg(Rm);
        }
        if (ShiftAmount == 0 && ShiftType == ShiftType.Ror)
        {
            return $"{Reg(Rm)}, rrx";
        }
        int amt = ShiftAmount == 0 && ShiftType is ShiftType.Lsr or ShiftType.Asr ? 32 : ShiftAmount;
        return $"{Reg(Rm)}, {ShiftType.ToString().ToLowerInvariant()} #{amt}";
    }

    private string FormatLoadStore(string cond)
    {
        string mnem = Opcode.ToString().ToLowerInvariant() + cond;
        string sign = AddOffset ? "" : "-";
        string off = IsImmediate
            ? (Immediate == 0 ? "" : $", #{sign}0x{Immediate:X}")
            : $", {sign}{FormatOp2()}";

        if (PreIndex)
        {
            string wb = WriteBack ? "!" : "";
            return $"{mnem} {Reg(Rd)}, [{Reg(Rn)}{off}]{wb}";
        }
        return $"{mnem} {Reg(Rd)}, [{Reg(Rn)}]{off}";
    }

    private string FormatLdmStm(string cond)
    {
        string mode = (PreIndex, AddOffset) switch
        {
            (false, false) => "da",
            (false, true) => "ia",
            (true, false) => "db",
            (true, true) => "ib"
        };
        var regs = new List<string>();
        for (int i = 0; i < 16; i++)
        {
            if ((RegisterList & (1 << i)) != 0)
            {
                regs.Add(Reg((byte)i));
            }
        }
        string wb = WriteBack ? "!" : "";
        string caret = SBit ? "^" : "";
        return $"{Opcode.ToString().ToLowerInvariant()}{mode}{cond} {Reg(Rn)}{wb}, {{{string.Join(", ", regs)}}}{caret}";
    }

    private static string Reg(byte r) => r switch
    {
        13 => "sp",
        14 => "lr",
        15 => "pc",
        _ => $"r{r}"
    };
}
