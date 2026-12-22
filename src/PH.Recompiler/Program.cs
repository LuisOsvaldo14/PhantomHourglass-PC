using PH.Recompiler.Analysis;
using PH.Recompiler.CodeGen;
using PH.Runtime.Isa;
using PH.RomTools.Nds;

namespace PH.Recompiler;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "analyze";
        string? romPath = DiscoverDefaultRom();

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--rom")
            {
                romPath = args[i + 1];
            }
        }

        if (romPath is null)
        {
            Console.Error.WriteLine("Could not find a .nds ROM in ./rom/. Pass --rom <path>.");
            return 1;
        }

        NdsRom rom = NdsRom.Load(romPath);
        ArmImage image = ArmImage.Load(rom);

        return command switch
        {
            "analyze" => CommandAnalyze(image),
            "disasm" => CommandDisasm(image, args),
            "emit" => CommandEmit(image, args),
            _ => PrintUsage()
        };
    }

    private static int CommandAnalyze(ArmImage image)
    {
        var analyzer = new FunctionAnalyzer(image);

        Console.WriteLine("======================================================================");
        Console.WriteLine("  PH.Recompiler - ARMv5TE/Thumb Static Analyzer (AZEP)");
        Console.WriteLine("======================================================================");
        Console.WriteLine($"ARM9 Entry      : 0x{image.EntryAddress:X8}");
        Console.WriteLine($"ARM9 Static     : 0x{image.Arm9Static.RamAddress:X8} .. 0x{image.Arm9Static.EndAddress:X8} ({image.Arm9Static.Data.Length:N0} B)");
        foreach (var seg in image.AutoloadSegments)
        {
            Console.WriteLine($"Autoload {seg.Name,-6} : 0x{seg.RamAddress:X8} .. 0x{seg.EndAddress:X8} ({seg.Data.Length:N0} B, BSS 0x{seg.BssSize:X})");
        }
        Console.WriteLine();

        var arm9Res = analyzer.AnalyzeStaticArm9();
        var swis = arm9Res.Functions.Values.SelectMany(f => f.SwiNumbers).Distinct().OrderBy(x => x).ToList();
        Console.WriteLine($"[arm9 + ITCM] Functions: {arm9Res.Functions.Count:N0} (ARM: {arm9Res.ArmFunctions:N0}, Thumb: {arm9Res.ThumbFunctions:N0}) | Instructions: {arm9Res.TotalInstructions:N0}");
        Console.WriteLine($"[arm9 + ITCM] Distinct BIOS SWIs referenced: {string.Join(", ", swis.Select(s => $"0x{s:X2}"))}");

        int totalOvFuncs = 0;
        int totalOvInsts = 0;
        for (int i = 0; i < image.Overlays.Count; i++)
        {
            var ovRes = analyzer.AnalyzeOverlay(i);
            totalOvFuncs += ovRes.Functions.Count;
            totalOvInsts += ovRes.TotalInstructions;
        }

        Console.WriteLine($"[62 Overlays] Functions: {totalOvFuncs:N0} | Instructions: {totalOvInsts:N0}");
        Console.WriteLine($"[TOTAL AZEP ] Functions: {arm9Res.Functions.Count + totalOvFuncs:N0} | Instructions: {arm9Res.TotalInstructions + totalOvInsts:N0}");
        Console.WriteLine();

        if (arm9Res.Functions.TryGetValue(image.EntryAddress, out var entryFn))
        {
            Console.WriteLine($"--- Entry Point Disassembly ({entryFn.Name} @ 0x{entryFn.EntryAddress:X8}, first 35 instructions) ---");
            foreach (var inst in entryFn.Instructions.Values.Take(35))
            {
                Console.WriteLine($"  0x{inst.Address:X8}: {inst.RawWord:X8}   {inst.FormatDisassembly()}");
            }
        }

        return 0;
    }

    private static int CommandDisasm(ArmImage image, string[] args)
    {
        uint addr = image.EntryAddress;
        int count = 40;
        bool thumb = false;
        int? overlayId = null;

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--thumb")
            {
                thumb = true;
            }
            else if (args[i] == "--overlay" && i + 1 < args.Length && int.TryParse(args[i + 1], out int ovId))
            {
                overlayId = ovId;
                i++;
            }
            else if (args[i].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                addr = Convert.ToUInt32(args[i], 16);
            }
            else if (int.TryParse(args[i], out int n))
            {
                count = n;
            }
        }

        MemorySegment? ov = overlayId.HasValue && overlayId.Value >= 0 && overlayId.Value < image.Overlays.Count
            ? image.Overlays[overlayId.Value]
            : image.Overlays.FirstOrDefault(o => o.Contains(addr));
        for (int i = 0; i < count; i++)
        {
            DecodedInstruction inst;
            if (thumb)
            {
                if (!image.TryReadUInt16(addr, ov, out ushort hw)) break;
                image.TryReadUInt16(addr + 2, ov, out ushort nextHw);
                inst = ThumbDecoder.Decode(addr, hw, nextHw);
                Console.WriteLine($"  0x{inst.Address:X8}: {inst.RawWord:X4}       {inst.FormatDisassembly()}");
            }
            else
            {
                if (!image.TryReadUInt32(addr, ov, out uint w)) break;
                inst = ArmDecoder.Decode(addr, w);
                Console.WriteLine($"  0x{inst.Address:X8}: {inst.RawWord:X8}   {inst.FormatDisassembly()}");
            }
            addr += inst.Size;
        }

        return 0;
    }

    private static int CommandEmit(ArmImage image, string[] args)
    {
        string outDir = Path.Combine("src", "PH.Generated");
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--out") outDir = args[i + 1];
        }

        var analyzer = new FunctionAnalyzer(image);
        Console.WriteLine("Analyzing arm9 + ITCM...");
        var arm9Res = analyzer.AnalyzeStaticArm9();
        Console.WriteLine("Analyzing permanent Overlay 0 (core 3D/gameplay engine)...");
        var ov0Res = analyzer.AnalyzeOverlay(0);

        var emitter = new CSharpRecompiler();
        Console.WriteLine($"Emitting {arm9Res.Functions.Count + ov0Res.Functions.Count:N0} statically recompiled C# functions (arm9+ITCM: {arm9Res.Functions.Count:N0}, Overlay 0: {ov0Res.Functions.Count:N0}) to {outDir}...");
        emitter.EmitProject(arm9Res, outDir, ov0Res);
        Console.WriteLine("Done! Generated PH.Generated project successfully.");
        return 0;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            PH.Recompiler - ARMv5TE/Thumb Analyzer & Static Recompiler (AZEP)

            Commands:
              analyze                   Analyze arm9.bin, ITCM, and all 62 overlays
              disasm <0xADDR> [count]   Disassemble ARM (or --thumb) instructions at address
              emit [--out <dir>]        Emit statically recompiled C# project (default: src/PH.Generated)
            """);
        return 0;
    }

    private static string? DiscoverDefaultRom()
    {
        string[] candidateDirs = ["rom", "Rom", Path.Combine("..", "..", "rom"), Path.Combine("..", "..", "Rom")];
        foreach (string dir in candidateDirs)
        {
            if (Directory.Exists(dir))
            {
                string? nds = Directory.EnumerateFiles(dir, "*.nds").FirstOrDefault();
                if (nds is not null) return Path.GetFullPath(nds);
            }
        }
        return null;
    }
}
