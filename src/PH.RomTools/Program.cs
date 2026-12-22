using PH.RomTools.Nds;

namespace PH.RomTools;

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
        if (args.Length > 0 && (args[0] is "-h" or "--help" or "help"))
        {
            PrintUsage();
            return 0;
        }

        string command = "info";
        int argIndex = 0;

        if (args.Length > 0 && args[0] is "info" or "overlays" or "fs" or "extract")
        {
            command = args[0];
            argIndex = 1;
        }

        string? romPath = null;
        var remaining = new List<string>();
        for (int i = argIndex; i < args.Length; i++)
        {
            if (args[i] == "--rom" && i + 1 < args.Length)
            {
                romPath = args[++i];
            }
            else
            {
                remaining.Add(args[i]);
            }
        }

        romPath ??= DiscoverDefaultRom();
        if (romPath is null)
        {
            Console.Error.WriteLine("Could not find a .nds ROM in ./rom/. Pass one explicitly with --rom <path>.");
            return 1;
        }

        NdsRom rom = NdsRom.Load(romPath);

        return command switch
        {
            "info" => CommandInfo(rom, remaining),
            "overlays" => CommandOverlays(rom, remaining),
            "fs" => CommandFs(rom, remaining),
            "extract" => CommandExtract(rom, remaining),
            _ => 1
        };
    }

    private static int CommandInfo(NdsRom rom, List<string> args)
    {
        bool computeHash = args.Contains("--hash");
        var h = rom.Header;

        Console.WriteLine("======================================================================");
        Console.WriteLine("  PH.RomTools - Nintendo DS ROM Inspector (Phantom Hourglass AZEP)");
        Console.WriteLine("======================================================================");
        Console.WriteLine($"ROM Path        : {rom.FilePath}");
        Console.WriteLine($"ROM File Size   : {rom.FileSize:N0} bytes ({rom.FileSize / (1024.0 * 1024.0):F2} MiB)");
        if (computeHash)
        {
            Console.WriteLine($"SHA-256         : {rom.ComputeSha256Hex()}");
        }
        Console.WriteLine();

        // 1. AZEP Validation
        var validation = rom.ValidateAzep();
        Console.WriteLine("--- [1] AZEP Validation ---");
        foreach (var check in validation.Checks)
        {
            string status = check.Passed ? "PASS" : "FAIL";
            Console.WriteLine($"  [{status}] {check.Name,-34} : {check.Detail}");
        }
        Console.WriteLine($"  Overall Validation: {(validation.IsValid ? "VALID AZEP ROM" : "VALIDATION FAILED")}");
        Console.WriteLine();

        // 2. Cartridge Header Summary
        Console.WriteLine("--- [2] NDS Header Summary ---");
        Console.WriteLine($"  Title / Code    : {h.GameTitle} / {h.GameCode} (Maker: {h.MakerCode}, Rev: {h.RomVersion}, Unit: {h.UnitCodeDescription})");
        Console.WriteLine($"  ARM9 Binary     : ROM 0x{h.Arm9RomOffset:X8} | RAM 0x{h.Arm9RamAddress:X8} | Entry 0x{h.Arm9EntryAddress:X8} | Size 0x{h.Arm9Size:X} ({h.Arm9Size:N0} B)");
        Console.WriteLine($"  ARM7 Binary     : ROM 0x{h.Arm7RomOffset:X8} | RAM 0x{h.Arm7RamAddress:X8} | Entry 0x{h.Arm7EntryAddress:X8} | Size 0x{h.Arm7Size:X} ({h.Arm7Size:N0} B)");
        Console.WriteLine($"  FNT / FAT       : FNT 0x{h.FntOffset:X8} ({h.FntSize:N0} B) | FAT 0x{h.FatOffset:X8} ({h.FatSize:N0} B, {rom.NitroFs.FatEntries.Count} entries)");
        Console.WriteLine($"  Overlays        : ARM9={rom.Arm9Overlays.Count} (OVT 0x{h.Arm9OverlayOffset:X8}) | ARM7={rom.Arm7Overlays.Count} (OVT 0x{h.Arm7OverlayOffset:X8})");
        Console.WriteLine();

        // 3. ARM9 BLZ Decompression & Autoload Sections
        Console.WriteLine("--- [3] ARM9 BLZ Decompression & Nitro SDK Info ---");
        byte[] arm9Decompressed = rom.ReadArm9Decompressed(out BlzFooterInfo? blzFooter);
        if (rom.Arm9ModuleParams is { } mp)
        {
            Console.WriteLine($"  SDK Version     : {mp.SdkVersionFormatted} (0x{mp.SdkVersion:X8})");
            Console.WriteLine($"  ModuleParams    : arm9+0x{mp.ParamsOffsetInArm9:X} (RAM 0x{h.Arm9RamAddress + (uint)mp.ParamsOffsetInArm9:X8})");
            Console.WriteLine($"  Static BSS      : 0x{mp.StaticBssStart:X8} .. 0x{mp.StaticBssEnd:X8} (0x{mp.StaticBssEnd - mp.StaticBssStart:X} B)");
            Console.WriteLine($"  Autoload Table  : 0x{mp.AutoloadListStart:X8} .. 0x{mp.AutoloadListEnd:X8} (Data @ 0x{mp.AutoloadStart:X8})");

            if (blzFooter is not null)
            {
                double ratio = (double)h.Arm9Size / arm9Decompressed.Length * 100.0;
                Console.WriteLine($"  BLZ Compressed  : YES (CompressedStaticEnd = 0x{mp.CompressedStaticEnd:X8})");
                Console.WriteLine($"  BLZ Prefix      : 0x{blzFooter.UncompressedPrefixLength:X} B uncompressed prefix | Region 0x{blzFooter.CompressedRegionSize:X} B | Footer {blzFooter.FooterSize} B");
                Console.WriteLine($"  Decompressed    : {h.Arm9Size:N0} B -> {arm9Decompressed.Length:N0} B (0x{arm9Decompressed.Length:X} B, ratio {ratio:F1}%) [OK]");
            }
            else
            {
                Console.WriteLine($"  BLZ Compressed  : NO ({arm9Decompressed.Length:N0} B)");
            }

            var autoloads = mp.ParseAutoloadSections(arm9Decompressed, h.Arm9RamAddress);
            if (autoloads.Count > 0)
            {
                Console.WriteLine("  Autoload Sections (from decompressed arm9.bin):");
                foreach (var sec in autoloads)
                {
                    Console.WriteLine($"    [{sec.Index}] {sec.Name,-10} RAM 0x{sec.RamAddress:X8} | Size 0x{sec.Size:X6} ({sec.Size:N0} B) | BSS 0x{sec.BssSize:X6} | Src arm9+0x{sec.SourceOffsetInArm9:X6}");
                }
            }
        }
        else
        {
            Console.WriteLine("  ModuleParams not found; arm9.bin was not BLZ-decompressed.");
        }
        Console.WriteLine();

        // 4. Overlays Summary
        Console.WriteLine("--- [4] ARM9 Overlays Summary ---");
        int compressedOvCount = rom.Arm9Overlays.Count(o => o.IsCompressed);
        long totalOvRam = rom.Arm9Overlays.Sum(o => (long)o.RamSize);
        long totalOvBss = rom.Arm9Overlays.Sum(o => (long)o.BssSize);
        Console.WriteLine($"  Total ARM9 Overlays : {rom.Arm9Overlays.Count} ({compressedOvCount} BLZ-compressed, {rom.Arm9Overlays.Count - compressedOvCount} uncompressed)");
        Console.WriteLine($"  Total Code+Data Size: {totalOvRam:N0} B ({totalOvRam / (1024.0 * 1024.0):F2} MiB) | Total BSS: {totalOvBss:N0} B");
        if (rom.Arm9Overlays.Count > 0)
        {
            uint minAddr = rom.Arm9Overlays.Min(o => o.RamAddress);
            uint maxAddr = rom.Arm9Overlays.Max(o => o.RamEndAddress);
            Console.WriteLine($"  Overlay RAM Span    : 0x{minAddr:X8} .. 0x{maxAddr:X8}");
        }
        Console.WriteLine("  (Run 'overlays --verify' to list all overlays and verify BLZ decompression on every overlay.)");
        Console.WriteLine();

        // 5. NitroFS Summary
        Console.WriteLine("--- [5] NitroFS Summary ---");
        var root = rom.NitroFs.Root;
        Console.WriteLine($"  Directories     : {root.TotalDirectoryCount + 1} (including root '/')");
        Console.WriteLine($"  Named Files     : {root.TotalFileCount:N0} ({root.TotalFileBytes:N0} B / {root.TotalFileBytes / (1024.0 * 1024.0):F2} MiB)");
        Console.WriteLine("  Top-Level Directories:");
        foreach (var sub in root.SubDirectories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"    /{sub.Name,-20} {sub.TotalFileCount,5} files | {sub.TotalDirectoryCount,3} subdirs | {FormatBytes(sub.TotalFileBytes),10}");
        }
        if (root.Files.Count > 0)
        {
            Console.WriteLine($"  Root Files      : {root.Files.Count} ({FormatBytes(root.Files.Sum(f => (long)f.Size))})");
        }

        Console.WriteLine("  Top File Extensions:");
        var extGroups = rom.NitroFs.EnumerateAllFiles()
            .GroupBy(f =>
            {
                string ext = Path.GetExtension(f.Name).ToLowerInvariant();
                return string.IsNullOrEmpty(ext) ? "(no ext)" : ext;
            })
            .Select(g => new { Ext = g.Key, Count = g.Count(), Bytes = g.Sum(f => (long)f.Size) })
            .OrderByDescending(x => x.Bytes)
            .Take(12);

        foreach (var ext in extGroups)
        {
            Console.WriteLine($"    {ext.Ext,-12} {ext.Count,5} files | {FormatBytes(ext.Bytes),10}");
        }

        return validation.IsValid ? 0 : 2;
    }

    private static int CommandOverlays(NdsRom rom, List<string> args)
    {
        bool verifyBlz = args.Contains("--verify");
        bool showArm7 = args.Contains("--arm7");

        var overlays = showArm7 ? rom.Arm7Overlays : rom.Arm9Overlays;
        string cpuName = showArm7 ? "ARM7" : "ARM9";

        Console.WriteLine($"{cpuName} Overlay Table ({overlays.Count} overlays):");
        Console.WriteLine($"{"ID",4} | {"RAM Addr",10} | {"RAM Size",10} | {"BSS Size",10} | {"FileID",6} | {"CompSize",10} | {"Flags",6} | {"Status"}");
        Console.WriteLine(new string('-', 86));

        int verifiedOk = 0;
        int verifiedFail = 0;

        foreach (var ov in overlays)
        {
            string status = ov.IsCompressed ? "BLZ" : "RAW";
            if (verifyBlz)
            {
                try
                {
                    byte[] data = rom.ReadOverlayDecompressed(ov);
                    if (data.Length == ov.RamSize)
                    {
                        status = ov.IsCompressed ? $"BLZ OK ({data.Length:N0} B)" : $"RAW OK ({data.Length:N0} B)";
                        verifiedOk++;
                    }
                    else
                    {
                        status = $"SIZE MISMATCH (got {data.Length}, expected {ov.RamSize})";
                        verifiedFail++;
                    }
                }
                catch (Exception ex)
                {
                    status = $"FAIL: {ex.Message}";
                    verifiedFail++;
                }
            }

            Console.WriteLine(
                $"{ov.OverlayId,4} | 0x{ov.RamAddress:X8} | 0x{ov.RamSize:X8} | 0x{ov.BssSize:X8} | {ov.FileId,6} | 0x{ov.CompressedSize:X8} |   0x{ov.Flags:X2} | {status}");
        }

        if (verifyBlz)
        {
            Console.WriteLine();
            Console.WriteLine($"Verification Summary: {verifiedOk} OK, {verifiedFail} FAILED (Total: {overlays.Count})");
            return verifiedFail == 0 ? 0 : 2;
        }

        return 0;
    }

    private static int CommandFs(NdsRom rom, List<string> args)
    {
        string targetPath = "/";
        bool tree = false;
        int maxDepth = 3;
        string? filter = null;

        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--tree")
            {
                tree = true;
            }
            else if (args[i] == "--depth" && i + 1 < args.Count && int.TryParse(args[i + 1], out int d))
            {
                maxDepth = d;
                i++;
            }
            else if (args[i] == "--filter" && i + 1 < args.Count)
            {
                filter = args[++i];
            }
            else if (!args[i].StartsWith('-'))
            {
                targetPath = args[i];
            }
        }

        if (filter is not null)
        {
            var matches = rom.NitroFs.EnumerateAllFiles()
                .Where(f => f.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Console.WriteLine($"NitroFS Search '{filter}' ({matches.Count} matches):");
            foreach (var f in matches)
            {
                Console.WriteLine($"  [ID {f.FileId,4}] 0x{f.RomOffset:X8} | {FormatBytes(f.Size),10} | {f.FullPath}");
            }
            return 0;
        }

        var dir = rom.NitroFs.FindDirectory(targetPath);
        if (dir is null)
        {
            var file = rom.NitroFs.FindFile(targetPath);
            if (file is not null)
            {
                Console.WriteLine($"File: {file.FullPath}");
                Console.WriteLine($"  File ID    : {file.FileId}");
                Console.WriteLine($"  ROM Offset : 0x{file.RomOffset:X8}");
                Console.WriteLine($"  Size       : {file.Size:N0} B ({FormatBytes(file.Size)})");
                return 0;
            }

            Console.Error.WriteLine($"Path not found in NitroFS: {targetPath}");
            return 1;
        }

        if (tree)
        {
            Console.WriteLine($"NitroFS Tree ({dir.FullPath}, maxDepth={maxDepth}):");
            PrintTree(dir, "", 0, maxDepth);
            return 0;
        }

        Console.WriteLine($"Directory: {dir.FullPath} (DirID 0x{dir.DirectoryId:X4})");
        Console.WriteLine($"  {dir.SubDirectories.Count} subdirectories, {dir.Files.Count} files directly inside ({dir.TotalFileCount} total files recursively)");
        Console.WriteLine();

        foreach (var sub in dir.SubDirectories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  [DIR ] {sub.Name + "/",-28} ({sub.TotalFileCount,5} files, {FormatBytes(sub.TotalFileBytes),10})");
        }
        foreach (var file in dir.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  [FILE] {file.Name,-28}  ID={file.FileId,4}  Off=0x{file.RomOffset:X8}  Size={FormatBytes(file.Size),10}");
        }

        return 0;
    }

    private static void PrintTree(NitroDirectory dir, string indent, int depth, int maxDepth)
    {
        Console.WriteLine($"{indent}{dir.Name} ({dir.TotalFileCount} files, {FormatBytes(dir.TotalFileBytes)})");
        if (depth >= maxDepth)
        {
            if (dir.SubDirectories.Count > 0)
            {
                Console.WriteLine($"{indent}  ... ({dir.SubDirectories.Count} more subdirectories)");
            }
            return;
        }

        foreach (var sub in dir.SubDirectories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            PrintTree(sub, indent + "  ", depth + 1, maxDepth);
        }
    }

    private static int CommandExtract(NdsRom rom, List<string> args)
    {
        string? outDir = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(outDir))
        {
            Console.Error.WriteLine("Usage: extract <outputDir> [--arm9] [--overlays] [--fs]");
            return 1;
        }

        bool extractArm9 = args.Contains("--arm9");
        bool extractOverlays = args.Contains("--overlays");
        bool extractFs = args.Contains("--fs");
        if (!extractArm9 && !extractOverlays && !extractFs)
        {
            extractArm9 = true;
            extractOverlays = true;
            extractFs = true;
        }

        Directory.CreateDirectory(outDir);

        if (extractArm9)
        {
            byte[] arm9 = rom.ReadArm9Decompressed(out _);
            string arm9Path = Path.Combine(outDir, "arm9.bin");
            File.WriteAllBytes(arm9Path, arm9);

            string arm7Path = Path.Combine(outDir, "arm7.bin");
            File.WriteAllBytes(arm7Path, rom.GetArm7RawSpan().ToArray());

            Console.WriteLine($"Extracted decompressed arm9.bin ({arm9.Length:N0} B) and arm7.bin ({rom.Header.Arm7Size:N0} B).");
        }

        if (extractOverlays)
        {
            string ovDir = Path.Combine(outDir, "overlays_arm9");
            Directory.CreateDirectory(ovDir);
            foreach (var ov in rom.Arm9Overlays)
            {
                byte[] data = rom.ReadOverlayDecompressed(ov);
                string ovPath = Path.Combine(ovDir, $"overlay_{ov.OverlayId:D4}_0x{ov.RamAddress:X8}.bin");
                File.WriteAllBytes(ovPath, data);
            }
            Console.WriteLine($"Extracted {rom.Arm9Overlays.Count} decompressed ARM9 overlays to {ovDir}.");
        }

        if (extractFs)
        {
            string fsDir = Path.Combine(outDir, "nitrofs");
            int count = 0;
            foreach (var file in rom.NitroFs.EnumerateAllFiles())
            {
                string relative = file.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string destPath = Path.Combine(fsDir, relative);
                string? parent = Path.GetDirectoryName(destPath);
                if (parent is not null)
                {
                    Directory.CreateDirectory(parent);
                }
                File.WriteAllBytes(destPath, rom.GetFileRawSpan(file).ToArray());
                count++;
            }
            Console.WriteLine($"Extracted {count:N0} NitroFS files to {fsDir}.");
        }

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
                if (nds is not null)
                {
                    return Path.GetFullPath(nds);
                }
            }
        }
        return null;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KiB";
        return $"{bytes / (1024.0 * 1024.0):F2} MiB";
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            PH.RomTools - NDS ROM Parser & Explorer for Phantom Hourglass (AZEP)

            Usage:
              PH.RomTools [command] [options] [--rom <path-to-rom.nds>]

            Commands:
              info [--hash]                              Validate AZEP, decompress arm9.bin (BLZ), summarize overlays & NitroFS (default)
              overlays [--verify] [--arm7]               List overlays (use --verify to test BLZ decompression on every overlay)
              fs [path] [--tree] [--depth N] [--filter]  Explore NitroFS directories, tree, or search by filename
              extract <outDir> [--arm9] [--overlays] [--fs]
                                                         Extract decompressed arm9/arm7, overlays, and/or NitroFS files
            """);
    }
}
