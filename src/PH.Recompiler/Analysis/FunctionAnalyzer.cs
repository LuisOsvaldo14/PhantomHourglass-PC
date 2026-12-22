using PH.Runtime.Isa;

namespace PH.Recompiler.Analysis;

public sealed class DiscoveredFunction
{
    public required uint EntryAddress { get; init; }
    public required bool IsThumb { get; init; }
    public required string SegmentName { get; init; }
    public int? OverlayId { get; init; }
    public string Name => OverlayId is int ov
        ? $"ov{ov:D2}_{(IsThumb ? "t" : "a")}_{EntryAddress:X8}"
        : $"sub_{(IsThumb ? "t" : "a")}_{EntryAddress:X8}";

    public SortedDictionary<uint, DecodedInstruction> Instructions { get; } = new();
    public HashSet<uint> InternalLabels { get; } = new();
    public HashSet<uint> DirectCalls { get; } = new();
    public HashSet<uint> SwiNumbers { get; } = new();
    public bool HasIndirectBranch { get; set; }
}

public sealed class AnalysisResult
{
    public required string ScopeName { get; init; }
    public required SortedDictionary<uint, DiscoveredFunction> Functions { get; init; }
    public int TotalInstructions => Functions.Values.Sum(f => f.Instructions.Count);
    public int ArmFunctions => Functions.Values.Count(f => !f.IsThumb);
    public int ThumbFunctions => Functions.Values.Count(f => f.IsThumb);
}

/// <summary>
/// Recursive-descent + prologue/call-target function & CFG analyzer for ARM9 static code, ITCM, and overlays.
/// </summary>
public sealed class FunctionAnalyzer
{
    private readonly ArmImage _image;

    public FunctionAnalyzer(ArmImage image)
    {
        _image = image;
    }

    public AnalysisResult AnalyzeStaticArm9()
    {
        var seeds = new Queue<(uint Addr, bool IsThumb)>();
        var discovered = new SortedDictionary<uint, DiscoveredFunction>();

        // 1. Primary entry point (crt0)
        seeds.Enqueue((_image.EntryAddress, false));

        // 2. Scan arm9 static & ITCM for standard ARM/Thumb function prologues + BL/BLX targets
        ScanSegmentForSeeds(_image.Arm9Static, seeds);
        foreach (var seg in _image.AutoloadSegments)
        {
            if (seg.Name == "ITCM")
            {
                ScanSegmentForSeeds(seg, seeds);
            }
        }

        ProcessSeeds(seeds, null, discovered);

        return new AnalysisResult
        {
            ScopeName = "arm9+ITCM",
            Functions = discovered
        };
    }

    public AnalysisResult AnalyzeOverlay(int overlayId)
    {
        var ovSeg = _image.Overlays[overlayId];
        var ovEntry = _image.Rom.Arm9Overlays[overlayId];

        var seeds = new Queue<(uint Addr, bool IsThumb)>();
        var discovered = new SortedDictionary<uint, DiscoveredFunction>();

        // Static initializer pointers (sinit table) in overlay
        if (ovEntry.StaticInitStart >= ovSeg.RamAddress && ovEntry.StaticInitEnd > ovEntry.StaticInitStart)
        {
            for (uint p = ovEntry.StaticInitStart; p < ovEntry.StaticInitEnd && p + 4 <= ovSeg.EndAddress; p += 4)
            {
                uint fnPtr = ovSeg.ReadUInt32(p);
                uint addr = fnPtr & ~1u;
                bool isThumb = (fnPtr & 1) != 0;
                if (ovSeg.Contains(addr))
                {
                    seeds.Enqueue((addr, isThumb));
                }
            }
        }

        ScanSegmentForSeeds(ovSeg, seeds);
        ProcessSeeds(seeds, ovSeg, discovered);

        return new AnalysisResult
        {
            ScopeName = ovSeg.Name,
            Functions = discovered
        };
    }

    private void ScanSegmentForSeeds(MemorySegment seg, Queue<(uint Addr, bool IsThumb)> seeds)
    {
        // Pass 1: ARM BL/BLX targets and standard ARM prologues (STMDB SP!, {..., LR})
        for (uint addr = seg.RamAddress; addr + 4 <= seg.EndAddress; addr += 4)
        {
            uint word = seg.ReadUInt32(addr);

            // Standard ARM function prologue: STMFD SP!, {..., LR} (0xE92D4xxx)
            if ((word & 0xFFFF4000) == 0xE92D4000 && (word & 0x00008000) == 0)
            {
                seeds.Enqueue((addr, false));
            }

            // Unconditional ARM BL or BLX <label>
            uint top8 = word >> 24;
            if (top8 == 0xEB || top8 == 0xFA || top8 == 0xFB)
            {
                var inst = ArmDecoder.Decode(addr, word);
                if (inst.DirectBranchTarget is uint target && seg.Contains(target))
                {
                    seeds.Enqueue((target, inst.TargetIsThumb));
                }
            }
        }

        // Pass 2: Standard Thumb function prologues (PUSH {..., LR} = 0xB5xx) and 32-bit Thumb BL/BLX
        for (uint addr = seg.RamAddress; addr + 2 <= seg.EndAddress; addr += 2)
        {
            ushort hw = seg.ReadUInt16(addr);
            if ((hw & 0xFF00) == 0xB500)
            {
                seeds.Enqueue((addr, true));
            }
            else if ((hw >> 11) == 0b11110 && addr + 4 <= seg.EndAddress)
            {
                ushort nextHw = seg.ReadUInt16(addr + 2);
                uint nextTop = (uint)(nextHw >> 11);
                if (nextTop is 0b11111 or 0b11101)
                {
                    var inst = ThumbDecoder.Decode(addr, hw, nextHw);
                    if (inst.DirectBranchTarget is uint target && seg.Contains(target))
                    {
                        seeds.Enqueue((target, inst.TargetIsThumb));
                    }
                }
            }
        }
    }

    private void ProcessSeeds(
        Queue<(uint Addr, bool IsThumb)> seeds,
        MemorySegment? overlay,
        SortedDictionary<uint, DiscoveredFunction> discovered)
    {
        var seen = new HashSet<uint>();

        while (seeds.Count > 0)
        {
            var (entry, isThumb) = seeds.Dequeue();
            entry &= isThumb ? ~1u : ~3u;
            uint key = entry | (isThumb ? 1u : 0u);

            if (!seen.Add(key))
            {
                continue;
            }

            MemorySegment? owner = overlay is not null && overlay.Contains(entry)
                ? overlay
                : (overlay is null ? _image.FindStaticSegment(entry) : null);

            if (owner is null)
            {
                continue;
            }

            var fn = TraceFunction(entry, isThumb, owner, overlay, seeds);
            if (fn.Instructions.Count > 0)
            {
                discovered[key] = fn;
            }
        }
    }

    private DiscoveredFunction TraceFunction(
        uint entry,
        bool isThumb,
        MemorySegment owner,
        MemorySegment? overlay,
        Queue<(uint Addr, bool IsThumb)> newFunctionSeeds)
    {
        var fn = new DiscoveredFunction
        {
            EntryAddress = entry,
            IsThumb = isThumb,
            SegmentName = owner.Name,
            OverlayId = owner.OverlayId
        };

        var work = new Queue<uint>();
        var visited = new HashSet<uint>();
        work.Enqueue(entry);
        fn.InternalLabels.Add(entry);

        const int MaxInstructionsPerFunction = 4096;

        while (work.Count > 0 && fn.Instructions.Count < MaxInstructionsPerFunction)
        {
            uint pc = work.Dequeue();

            while (owner.Contains(pc) && visited.Add(pc) && fn.Instructions.Count < MaxInstructionsPerFunction)
            {
                DecodedInstruction inst;
                if (isThumb)
                {
                    if (!owner.Contains(pc + 1)) break;
                    ushort hw = owner.ReadUInt16(pc);
                    ushort nextHw = pc + 4 <= owner.EndAddress ? owner.ReadUInt16(pc + 2) : (ushort)0;
                    inst = ThumbDecoder.Decode(pc, hw, nextHw);
                }
                else
                {
                    if (pc + 4 > owner.EndAddress) break;
                    uint word = owner.ReadUInt32(pc);
                    inst = ArmDecoder.Decode(pc, word);
                }

                if (inst.Opcode == ArmOpcode.Unknown)
                {
                    break;
                }

                fn.Instructions[pc] = inst;

                if (inst.Opcode == ArmOpcode.Swi)
                {
                    uint swiNum = inst.IsThumb ? inst.Immediate : (inst.Immediate >> 16);
                    fn.SwiNumbers.Add(swiNum);
                }

                uint nextPc = pc + inst.Size;

                // Handle direct calls (BL / BLX imm)
                if (inst.Opcode is ArmOpcode.Bl or ArmOpcode.BlxImm && inst.DirectBranchTarget is uint callTarget)
                {
                    fn.DirectCalls.Add(callTarget);
                    if (owner.Contains(callTarget) || (overlay is null && _image.FindStaticSegment(callTarget) is not null))
                    {
                        newFunctionSeeds.Enqueue((callTarget, inst.TargetIsThumb));
                    }
                    pc = nextPc;
                    continue;
                }

                // Handle direct branches (B)
                if (inst.Opcode == ArmOpcode.B && inst.DirectBranchTarget is uint branchTarget)
                {
                    // Treat far jumps (> 8 KiB) as tail calls to another function
                    long delta = Math.Abs((long)branchTarget - entry);
                    bool isTailCall = inst.IsUnconditional && delta > 8192;

                    if (isTailCall)
                    {
                        fn.DirectCalls.Add(branchTarget);
                        if (owner.Contains(branchTarget) || (overlay is null && _image.FindStaticSegment(branchTarget) is not null))
                        {
                            newFunctionSeeds.Enqueue((branchTarget, isThumb));
                        }
                        break;
                    }

                    if (owner.Contains(branchTarget))
                    {
                        fn.InternalLabels.Add(branchTarget);
                        work.Enqueue(branchTarget);
                    }

                    if (inst.IsUnconditional)
                    {
                        break;
                    }
                    pc = nextPc;
                    continue;
                }

                // Indirect branches / returns
                if (inst.Opcode is ArmOpcode.Bx or ArmOpcode.BlxReg)
                {
                    if (inst.Opcode == ArmOpcode.Bx)
                    {
                        if (inst.Rm != 14)
                        {
                            fn.HasIndirectBranch = true;
                        }
                        if (inst.IsUnconditional)
                        {
                            break;
                        }
                    }
                    else
                    {
                        fn.HasIndirectBranch = true;
                    }
                    pc = nextPc;
                    continue;
                }

                // Writes to PC (POP {..., PC}, LDM {..., PC}, MOV PC, LR, LDR PC, [...], etc.)
                if (inst.WritesPc)
                {
                    if (!(inst.Opcode == ArmOpcode.Ldm && inst.Rn == 13) &&
                        !(inst.Opcode == ArmOpcode.Mov && !inst.IsImmediate && inst.Rm == 14))
                    {
                        fn.HasIndirectBranch = true;
                    }

                    if (inst.IsUnconditional)
                    {
                        break;
                    }
                }

                pc = nextPc;
            }
        }

        return fn;
    }
}
