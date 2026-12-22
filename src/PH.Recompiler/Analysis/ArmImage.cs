using System.Buffers.Binary;
using PH.RomTools.Nds;

namespace PH.Recompiler.Analysis;

public sealed record MemorySegment(
    string Name,
    uint RamAddress,
    byte[] Data,
    uint BssSize,
    int? OverlayId = null)
{
    public uint EndAddress => RamAddress + (uint)Data.Length;
    public bool Contains(uint address) => address >= RamAddress && address < EndAddress;

    public uint ReadUInt32(uint address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan((int)(address - RamAddress), 4));

    public ushort ReadUInt16(uint address) =>
        BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)(address - RamAddress), 2));
}

/// <summary>
/// Represents the complete decompressed ARM9 executable image of AZEP:
/// static arm9.bin, ITCM & DTCM autoload segments, and all 62 overlays.
/// </summary>
public sealed class ArmImage
{
    public NdsRom Rom { get; }
    public uint EntryAddress => Rom.Header.Arm9EntryAddress;
    public MemorySegment Arm9Static { get; }
    public IReadOnlyList<MemorySegment> AutoloadSegments { get; }
    public IReadOnlyList<MemorySegment> Overlays { get; }

    private ArmImage(
        NdsRom rom,
        MemorySegment arm9Static,
        IReadOnlyList<MemorySegment> autoloadSegments,
        IReadOnlyList<MemorySegment> overlays)
    {
        Rom = rom;
        Arm9Static = arm9Static;
        AutoloadSegments = autoloadSegments;
        Overlays = overlays;
    }

    public static ArmImage Load(NdsRom rom)
    {
        byte[] arm9Decomp = rom.ReadArm9Decompressed(out _);
        uint arm9Ram = rom.Header.Arm9RamAddress;
        uint staticBss = 0;

        var autoloadSegments = new List<MemorySegment>();
        int staticCodeLen = arm9Decomp.Length;

        if (rom.Arm9ModuleParams is { } mp)
        {
            staticBss = mp.StaticBssEnd > mp.StaticBssStart ? mp.StaticBssEnd - mp.StaticBssStart : 0;
            if (mp.AutoloadStart > arm9Ram && mp.AutoloadStart - arm9Ram <= arm9Decomp.Length)
            {
                staticCodeLen = (int)(mp.AutoloadStart - arm9Ram);
            }

            foreach (var sec in mp.ParseAutoloadSections(arm9Decomp, arm9Ram))
            {
                if (sec.SourceOffsetInArm9 + sec.Size <= arm9Decomp.Length)
                {
                    byte[] segBytes = arm9Decomp.AsSpan((int)sec.SourceOffsetInArm9, (int)sec.Size).ToArray();
                    autoloadSegments.Add(new MemorySegment(sec.Name, sec.RamAddress, segBytes, sec.BssSize));
                }
            }
        }

        var arm9Static = new MemorySegment("arm9", arm9Ram, arm9Decomp.AsSpan(0, staticCodeLen).ToArray(), staticBss);

        var overlays = new List<MemorySegment>(rom.Arm9Overlays.Count);
        foreach (var ov in rom.Arm9Overlays)
        {
            byte[] ovData = rom.ReadOverlayDecompressed(ov);
            overlays.Add(new MemorySegment($"overlay_{ov.OverlayId:D2}", ov.RamAddress, ovData, ov.BssSize, (int)ov.OverlayId));
        }

        return new ArmImage(rom, arm9Static, autoloadSegments, overlays);
    }

    public MemorySegment? FindStaticSegment(uint address)
    {
        if (Arm9Static.Contains(address)) return Arm9Static;
        foreach (var seg in AutoloadSegments)
        {
            if (seg.Contains(address)) return seg;
        }
        return null;
    }

    public bool TryReadUInt32(uint address, MemorySegment? activeOverlay, out uint value)
    {
        if (activeOverlay is not null && activeOverlay.Contains(address) && address + 4 <= activeOverlay.EndAddress)
        {
            value = activeOverlay.ReadUInt32(address);
            return true;
        }
        var seg = FindStaticSegment(address);
        if (seg is not null && address + 4 <= seg.EndAddress)
        {
            value = seg.ReadUInt32(address);
            return true;
        }
        value = 0;
        return false;
    }

    public bool TryReadUInt16(uint address, MemorySegment? activeOverlay, out ushort value)
    {
        if (activeOverlay is not null && activeOverlay.Contains(address) && address + 2 <= activeOverlay.EndAddress)
        {
            value = activeOverlay.ReadUInt16(address);
            return true;
        }
        var seg = FindStaticSegment(address);
        if (seg is not null && address + 2 <= seg.EndAddress)
        {
            value = seg.ReadUInt16(address);
            return true;
        }
        value = 0;
        return false;
    }
}
