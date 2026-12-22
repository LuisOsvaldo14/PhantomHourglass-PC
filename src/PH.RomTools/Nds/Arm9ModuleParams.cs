using System.Buffers.Binary;

namespace PH.RomTools.Nds;

/// <summary>
/// Nitro SDK ARM9 ModuleParams block (located via the 12-byte Nitro footer after arm9.bin
/// or by scanning for the 0xDEC00621 / 0x2106C0DE signature).
/// </summary>
public sealed class Arm9ModuleParams
{
    public const uint NitroCodeMagic = 0xDEC00621;
    public const uint NitroCodeMagicSwapped = 0x2106C0DE;

    public required int ParamsOffsetInArm9 { get; init; }
    public required uint AutoloadListStart { get; init; }
    public required uint AutoloadListEnd { get; init; }
    public required uint AutoloadStart { get; init; }
    public required uint StaticBssStart { get; init; }
    public required uint StaticBssEnd { get; init; }
    public required uint CompressedStaticEnd { get; init; }
    public required uint SdkVersion { get; init; }

    public bool IsArm9Compressed => CompressedStaticEnd != 0;

    public string SdkVersionFormatted
    {
        get
        {
            uint major = (SdkVersion >> 24) & 0xFF;
            uint minor = (SdkVersion >> 16) & 0xFF;
            uint relstep = SdkVersion & 0xFFFF;
            return $"{major}.{minor}.{relstep}";
        }
    }

    public static Arm9ModuleParams? TryFind(ReadOnlySpan<byte> rom, NdsHeader header)
    {
        int arm9Offset = checked((int)header.Arm9RomOffset);
        int arm9Size = checked((int)header.Arm9Size);
        ReadOnlySpan<byte> arm9 = rom.Slice(arm9Offset, arm9Size);

        // Method 1: Check the 12-byte Nitro footer immediately after arm9.bin in the ROM.
        int footerOffset = arm9Offset + arm9Size;
        if (footerOffset + 12 <= rom.Length)
        {
            uint footerMagic = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(footerOffset, 4));
            if (footerMagic == NitroCodeMagic)
            {
                int paramsOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(footerOffset + 4, 4)));
                if (paramsOffset >= 0 && paramsOffset + 0x1C <= arm9.Length)
                {
                    return ParseAt(arm9, paramsOffset);
                }
            }
        }

        // Method 2: Scan arm9.bin for the 8-byte Nitro signature (0xDEC00621, 0x2106C0DE).
        for (int i = 0x1C; i <= arm9.Length - 8; i += 4)
        {
            uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(i, 4));
            uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(i + 4, 4));
            if (w0 == NitroCodeMagic && w1 == NitroCodeMagicSwapped)
            {
                return ParseAt(arm9, i - 0x1C);
            }
        }

        return null;
    }

    private static Arm9ModuleParams ParseAt(ReadOnlySpan<byte> arm9, int offset)
    {
        return new Arm9ModuleParams
        {
            ParamsOffsetInArm9 = offset,
            AutoloadListStart = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x00, 4)),
            AutoloadListEnd = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x04, 4)),
            AutoloadStart = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x08, 4)),
            StaticBssStart = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x0C, 4)),
            StaticBssEnd = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x10, 4)),
            CompressedStaticEnd = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x14, 4)),
            SdkVersion = BinaryPrimitives.ReadUInt32LittleEndian(arm9.Slice(offset + 0x18, 4))
        };
    }

    /// <summary>
    /// Parses the Nitro SDK autoload table (ITCM, DTCM, etc.) from a decompressed arm9.bin image.
    /// </summary>
    public IReadOnlyList<AutoloadSection> ParseAutoloadSections(ReadOnlySpan<byte> decompressedArm9, uint arm9RamAddress)
    {
        var result = new List<AutoloadSection>();
        if (AutoloadListStart < arm9RamAddress || AutoloadListEnd <= AutoloadListStart)
        {
            return result;
        }

        long tableStart = AutoloadListStart - arm9RamAddress;
        long tableEnd = AutoloadListEnd - arm9RamAddress;
        if (tableStart < 0 || tableEnd > decompressedArm9.Length || (tableEnd - tableStart) % 12 != 0)
        {
            return result;
        }

        uint currentSrcRam = AutoloadStart;
        int index = 0;
        for (long pos = tableStart; pos < tableEnd; pos += 12)
        {
            int p = (int)pos;
            uint loadAddr = BinaryPrimitives.ReadUInt32LittleEndian(decompressedArm9.Slice(p, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(decompressedArm9.Slice(p + 4, 4));
            uint bssSize = BinaryPrimitives.ReadUInt32LittleEndian(decompressedArm9.Slice(p + 8, 4));

            string name = loadAddr switch
            {
                >= 0x01FF8000 and < 0x02000000 => "ITCM",
                >= 0x027E0000 and < 0x027E4000 => "DTCM",
                _ => $"Autoload_{index}"
            };

            result.Add(new AutoloadSection(
                Index: index,
                Name: name,
                SourceOffsetInArm9: currentSrcRam >= arm9RamAddress ? currentSrcRam - arm9RamAddress : 0,
                RamAddress: loadAddr,
                Size: size,
                BssSize: bssSize));

            currentSrcRam += size;
            index++;
        }

        return result;
    }
}

public sealed record AutoloadSection(
    int Index,
    string Name,
    uint SourceOffsetInArm9,
    uint RamAddress,
    uint Size,
    uint BssSize);
