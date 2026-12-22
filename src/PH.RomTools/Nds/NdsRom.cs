using System.Security.Cryptography;

namespace PH.RomTools.Nds;

public sealed record ValidationCheck(string Name, bool Passed, string Detail);

public sealed record AzepValidationReport(bool IsValid, IReadOnlyList<ValidationCheck> Checks);

/// <summary>
/// High-level Nintendo DS ROM reader tailored for The Legend of Zelda: Phantom Hourglass (AZEP).
/// </summary>
public sealed class NdsRom
{
    private readonly byte[] _romBytes;

    public string FilePath { get; }
    public long FileSize => _romBytes.Length;
    public NdsHeader Header { get; }
    public Arm9ModuleParams? Arm9ModuleParams { get; }
    public IReadOnlyList<OverlayEntry> Arm9Overlays { get; }
    public IReadOnlyList<OverlayEntry> Arm7Overlays { get; }
    public NitroFs NitroFs { get; }

    private NdsRom(
        string filePath,
        byte[] romBytes,
        NdsHeader header,
        Arm9ModuleParams? arm9ModuleParams,
        IReadOnlyList<OverlayEntry> arm9Overlays,
        IReadOnlyList<OverlayEntry> arm7Overlays,
        NitroFs nitroFs)
    {
        FilePath = filePath;
        _romBytes = romBytes;
        Header = header;
        Arm9ModuleParams = arm9ModuleParams;
        Arm9Overlays = arm9Overlays;
        Arm7Overlays = arm7Overlays;
        NitroFs = nitroFs;
    }

    public static NdsRom Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"ROM file not found: {path}", path);
        }

        byte[] romBytes = File.ReadAllBytes(path);
        NdsHeader header = NdsHeader.Parse(romBytes);
        Arm9ModuleParams? moduleParams = Arm9ModuleParams.TryFind(romBytes, header);
        IReadOnlyList<OverlayEntry> arm9Overlays = OverlayEntry.ParseTable(romBytes, header.Arm9OverlayOffset, header.Arm9OverlaySize);
        IReadOnlyList<OverlayEntry> arm7Overlays = OverlayEntry.ParseTable(romBytes, header.Arm7OverlayOffset, header.Arm7OverlaySize);
        NitroFs nitroFs = NitroFs.Parse(romBytes, header);

        return new NdsRom(path, romBytes, header, moduleParams, arm9Overlays, arm7Overlays, nitroFs);
    }

    public string ComputeSha256Hex()
    {
        byte[] hash = SHA256.HashData(_romBytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public AzepValidationReport ValidateAzep()
    {
        var checks = new List<ValidationCheck>
        {
            new("Game Code == AZEP (Europe)",
                Header.IsPhantomHourglassEurope,
                $"Found '{Header.GameCode}' (Title: '{Header.GameTitle}')"),

            new("Maker Code == 01 (Nintendo)",
                Header.MakerCode == "01",
                $"Found '{Header.MakerCode}'"),

            new("Header CRC-16",
                Header.IsHeaderCrcValid,
                $"Header=0x{Header.HeaderCrc:X4}, Computed=0x{Header.ComputedHeaderCrc:X4}"),

            new("Nintendo Logo CRC-16",
                Header.IsLogoCrcValid,
                $"Header=0x{Header.LogoCrc:X4}, Computed=0x{Header.ComputedLogoCrc:X4}, Expected=0x{NdsHeader.ExpectedNintendoLogoCrc:X4}"),

            new("ROM File Size >= TotalUsedRomSize",
                FileSize >= Header.TotalUsedRomSize,
                $"File={FileSize:N0} B, Used={Header.TotalUsedRomSize:N0} B, Capacity={Header.DeviceCapacityBytes:N0} B"),

            new("ARM9 Bounds",
                Header.Arm9RomOffset + Header.Arm9Size <= (ulong)FileSize,
                $"Offset=0x{Header.Arm9RomOffset:X8}, Size=0x{Header.Arm9Size:X}"),

            new("ARM7 Bounds",
                Header.Arm7RomOffset + Header.Arm7Size <= (ulong)FileSize,
                $"Offset=0x{Header.Arm7RomOffset:X8}, Size=0x{Header.Arm7Size:X}"),

            new("Nitro SDK ModuleParams Found",
                Arm9ModuleParams is not null,
                Arm9ModuleParams is not null
                    ? $"Offset=0x{Arm9ModuleParams.ParamsOffsetInArm9:X}, SDK={Arm9ModuleParams.SdkVersionFormatted}, BLZ={Arm9ModuleParams.IsArm9Compressed}"
                    : "ModuleParams signature not found in arm9.bin")
        };

        bool allPassed = checks.All(c => c.Passed);
        return new AzepValidationReport(allPassed, checks);
    }

    public ReadOnlySpan<byte> GetArm9RawSpan() =>
        _romBytes.AsSpan(checked((int)Header.Arm9RomOffset), checked((int)Header.Arm9Size));

    public ReadOnlySpan<byte> GetArm7RawSpan() =>
        _romBytes.AsSpan(checked((int)Header.Arm7RomOffset), checked((int)Header.Arm7Size));

    public byte[] ReadArm9Decompressed(out BlzFooterInfo? blzFooter)
    {
        return BlzDecompressor.DecompressArm9(GetArm9RawSpan(), Header.Arm9RamAddress, Arm9ModuleParams, out blzFooter);
    }

    public ReadOnlySpan<byte> GetFileRawSpan(uint fileId)
    {
        if (fileId >= NitroFs.FatEntries.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(fileId), $"FileId {fileId} out of FAT range ({NitroFs.FatEntries.Count}).");
        }

        FatEntry fat = NitroFs.FatEntries[(int)fileId];
        return _romBytes.AsSpan(checked((int)fat.StartOffset), checked((int)fat.Size));
    }

    public ReadOnlySpan<byte> GetFileRawSpan(NitroFile file) =>
        _romBytes.AsSpan(checked((int)file.RomOffset), checked((int)file.Size));

    public ReadOnlySpan<byte> GetOverlayRawSpan(OverlayEntry overlay) => GetFileRawSpan(overlay.FileId);

    public byte[] ReadOverlayDecompressed(OverlayEntry overlay)
    {
        ReadOnlySpan<byte> raw = GetOverlayRawSpan(overlay);
        if (!overlay.IsCompressed)
        {
            return raw.ToArray();
        }

        // CompressedSize in the overlay table indicates the BLZ stream length; raw FAT length usually matches it.
        int streamLen = overlay.CompressedSize > 0 && overlay.CompressedSize <= raw.Length
            ? (int)overlay.CompressedSize
            : raw.Length;

        return BlzDecompressor.Decompress(raw.Slice(0, streamLen));
    }
}
