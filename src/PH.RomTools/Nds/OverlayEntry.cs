using System.Buffers.Binary;

namespace PH.RomTools.Nds;

/// <summary>
/// Represents a 32-byte entry in the ARM9 or ARM7 Overlay Table (OVT).
/// </summary>
public sealed class OverlayEntry
{
    public const int EntrySizeBytes = 32;

    public required uint OverlayId { get; init; }
    public required uint RamAddress { get; init; }
    public required uint RamSize { get; init; }
    public required uint BssSize { get; init; }
    public required uint StaticInitStart { get; init; }
    public required uint StaticInitEnd { get; init; }
    public required uint FileId { get; init; }
    public required uint CompressedSize { get; init; }
    public required byte Flags { get; init; }

    public bool IsCompressed => (Flags & 0x01) != 0;
    public bool IsSigned => (Flags & 0x02) != 0;
    public uint RamEndAddress => RamAddress + RamSize;
    public uint TotalRamFootprint => RamSize + BssSize;

    public static IReadOnlyList<OverlayEntry> ParseTable(ReadOnlySpan<byte> rom, uint tableOffset, uint tableSize)
    {
        if (tableSize == 0)
        {
            return Array.Empty<OverlayEntry>();
        }

        if (tableSize % EntrySizeBytes != 0)
        {
            throw new InvalidDataException(
                $"Overlay table size 0x{tableSize:X} is not a multiple of {EntrySizeBytes} bytes.");
        }

        int count = checked((int)(tableSize / EntrySizeBytes));
        var list = new List<OverlayEntry>(count);
        ReadOnlySpan<byte> table = rom.Slice(checked((int)tableOffset), checked((int)tableSize));

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = table.Slice(i * EntrySizeBytes, EntrySizeBytes);
            uint compAndFlags = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x1C, 4));

            list.Add(new OverlayEntry
            {
                OverlayId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x00, 4)),
                RamAddress = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x04, 4)),
                RamSize = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x08, 4)),
                BssSize = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x0C, 4)),
                StaticInitStart = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x10, 4)),
                StaticInitEnd = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x14, 4)),
                FileId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0x18, 4)),
                CompressedSize = compAndFlags & 0x00FFFFFF,
                Flags = (byte)(compAndFlags >> 24)
            });
        }

        return list;
    }
}
