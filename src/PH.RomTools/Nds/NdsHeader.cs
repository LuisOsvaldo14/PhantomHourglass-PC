using System.Buffers.Binary;
using System.Text;

namespace PH.RomTools.Nds;

/// <summary>
/// Represents the 512-byte Nintendo DS cartridge header (0x000..0x1FF).
/// </summary>
public sealed class NdsHeader
{
    public const int HeaderSizeBytes = 0x200;
    public const ushort ExpectedNintendoLogoCrc = 0xCF56;

    public required string GameTitle { get; init; }
    public required string GameCode { get; init; }
    public required string MakerCode { get; init; }
    public required byte UnitCode { get; init; }
    public required byte EncryptionSeedSelect { get; init; }
    public required byte DeviceCapacityCode { get; init; }
    public required byte RomVersion { get; init; }
    public required byte InternalFlags { get; init; }

    public required uint Arm9RomOffset { get; init; }
    public required uint Arm9EntryAddress { get; init; }
    public required uint Arm9RamAddress { get; init; }
    public required uint Arm9Size { get; init; }

    public required uint Arm7RomOffset { get; init; }
    public required uint Arm7EntryAddress { get; init; }
    public required uint Arm7RamAddress { get; init; }
    public required uint Arm7Size { get; init; }

    public required uint FntOffset { get; init; }
    public required uint FntSize { get; init; }
    public required uint FatOffset { get; init; }
    public required uint FatSize { get; init; }

    public required uint Arm9OverlayOffset { get; init; }
    public required uint Arm9OverlaySize { get; init; }
    public required uint Arm7OverlayOffset { get; init; }
    public required uint Arm7OverlaySize { get; init; }

    public required uint IconBannerOffset { get; init; }
    public required ushort SecureAreaCrc { get; init; }
    public required uint TotalUsedRomSize { get; init; }
    public required uint RomHeaderSize { get; init; }

    public required ushort LogoCrc { get; init; }
    public required ushort ComputedLogoCrc { get; init; }
    public required ushort HeaderCrc { get; init; }
    public required ushort ComputedHeaderCrc { get; init; }

    public long DeviceCapacityBytes => 131072L << DeviceCapacityCode;
    public bool IsLogoCrcValid => LogoCrc == ExpectedNintendoLogoCrc && ComputedLogoCrc == LogoCrc;
    public bool IsHeaderCrcValid => ComputedHeaderCrc == HeaderCrc;
    public bool IsPhantomHourglassEurope => GameCode == "AZEP";

    public string UnitCodeDescription => UnitCode switch
    {
        0x00 => "NDS",
        0x02 => "NDS + DSi",
        0x03 => "DSi only",
        _ => $"Unknown (0x{UnitCode:X2})"
    };

    public static NdsHeader Parse(ReadOnlySpan<byte> rom)
    {
        if (rom.Length < HeaderSizeBytes)
        {
            throw new InvalidDataException($"ROM is too small ({rom.Length} bytes) to contain a valid 512-byte NDS header.");
        }

        string gameTitle = ReadAsciiTrimmed(rom.Slice(0x000, 12));
        string gameCode = ReadAsciiTrimmed(rom.Slice(0x00C, 4));
        string makerCode = ReadAsciiTrimmed(rom.Slice(0x010, 2));

        ushort logoCrc = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(0x15C, 2));
        ushort computedLogoCrc = Crc16.Compute(rom.Slice(0x0C0, 0x9C));

        ushort headerCrc = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(0x15E, 2));
        ushort computedHeaderCrc = Crc16.Compute(rom.Slice(0x000, 0x15E));

        return new NdsHeader
        {
            GameTitle = gameTitle,
            GameCode = gameCode,
            MakerCode = makerCode,
            UnitCode = rom[0x012],
            EncryptionSeedSelect = rom[0x013],
            DeviceCapacityCode = rom[0x014],
            RomVersion = rom[0x01E],
            InternalFlags = rom[0x01F],

            Arm9RomOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x020, 4)),
            Arm9EntryAddress = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x024, 4)),
            Arm9RamAddress = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x028, 4)),
            Arm9Size = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x02C, 4)),

            Arm7RomOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x030, 4)),
            Arm7EntryAddress = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x034, 4)),
            Arm7RamAddress = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x038, 4)),
            Arm7Size = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x03C, 4)),

            FntOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x040, 4)),
            FntSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x044, 4)),
            FatOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x048, 4)),
            FatSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x04C, 4)),

            Arm9OverlayOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x050, 4)),
            Arm9OverlaySize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x054, 4)),
            Arm7OverlayOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x058, 4)),
            Arm7OverlaySize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x05C, 4)),

            IconBannerOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x068, 4)),
            SecureAreaCrc = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(0x06C, 2)),
            TotalUsedRomSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x080, 4)),
            RomHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x084, 4)),

            LogoCrc = logoCrc,
            ComputedLogoCrc = computedLogoCrc,
            HeaderCrc = headerCrc,
            ComputedHeaderCrc = computedHeaderCrc
        };
    }

    private static string ReadAsciiTrimmed(ReadOnlySpan<byte> bytes)
    {
        int len = bytes.IndexOf((byte)0);
        if (len < 0)
        {
            len = bytes.Length;
        }
        return Encoding.ASCII.GetString(bytes.Slice(0, len));
    }
}
