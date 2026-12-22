using System.Buffers.Binary;

namespace PH.Runtime.Video;

/// <summary>
/// Hardware-accurate Nintendo DS VRAM Bank Mapper (Banks A..I, 656 KiB total).
/// Routes CPU reads/writes in 0x06000000..0x068A3FFF and provides direct slices
/// for Engine A/B 2D BG/OBJ, Extended Palettes, and 3D Texture/Palette slots.
/// </summary>
public sealed class VramController
{
    public const int PageSize = 16 * 1024; // 16 KiB granularity

    public byte[] BankA { get; } = new byte[128 * 1024];
    public byte[] BankB { get; } = new byte[128 * 1024];
    public byte[] BankC { get; } = new byte[128 * 1024];
    public byte[] BankD { get; } = new byte[128 * 1024];
    public byte[] BankE { get; } = new byte[64 * 1024];
    public byte[] BankF { get; } = new byte[16 * 1024];
    public byte[] BankG { get; } = new byte[16 * 1024];
    public byte[] BankH { get; } = new byte[32 * 1024];
    public byte[] BankI { get; } = new byte[16 * 1024];

    // Incremented whenever LCDC VRAM is written, DISPCAPCNT writes a bank, or VRAM bank mappings change (invalidates GPU texture cache cleanly!)
    public long TexVersion { get; private set; } = 1;
    public void NotifyTextureModified() => TexVersion++;

    // VRAMCNT registers: A(0), B(1), C(2), D(3), E(4), F(5), G(6), H(7), I(8)
    public byte[] VramCnt { get; } = new byte[9];

    private readonly (byte[]? Bank, int Offset)[] _bgA = new (byte[]?, int)[32];   // 512 KiB
    private readonly (byte[]? Bank, int Offset)[] _bgB = new (byte[]?, int)[8];    // 128 KiB
    private readonly (byte[]? Bank, int Offset)[] _objA = new (byte[]?, int)[16];  // 256 KiB
    private readonly (byte[]? Bank, int Offset)[] _objB = new (byte[]?, int)[8];   // 128 KiB
    private readonly (byte[]? Bank, int Offset)[] _lcdc = new (byte[]?, int)[41];  // 656 KiB
    private readonly (byte[]? Bank, int Offset)[] _tex = new (byte[]?, int)[32];   // 512 KiB (4 slots x 128 KiB)
    private readonly (byte[]? Bank, int Offset)[] _texPltt = new (byte[]?, int)[6];// 96 KiB (6 slots x 16 KiB)
    private readonly (byte[]? Bank, int Offset)[] _bgExtPlttA = new (byte[]?, int)[2]; // 32 KiB
    private readonly (byte[]? Bank, int Offset)[] _bgExtPlttB = new (byte[]?, int)[2]; // 32 KiB
    private readonly (byte[]? Bank, int Offset)[] _objExtPlttA = new (byte[]?, int)[1]; // 8 KiB (in 16K page)
    private readonly (byte[]? Bank, int Offset)[] _objExtPlttB = new (byte[]?, int)[1]; // 8 KiB (in 16K page)

    public void WriteVramCnt(int bankIndex, byte value)
    {
        if (bankIndex is < 0 or >= 9) return;
        if (VramCnt[bankIndex] == value) return;
        VramCnt[bankIndex] = value;
        TexVersion++;
        RebuildMappings();
    }

    private void RebuildMappings()
    {
        Array.Clear(_bgA);
        Array.Clear(_bgB);
        Array.Clear(_objA);
        Array.Clear(_objB);
        Array.Clear(_lcdc);
        Array.Clear(_tex);
        Array.Clear(_texPltt);
        Array.Clear(_bgExtPlttA);
        Array.Clear(_bgExtPlttB);
        Array.Clear(_objExtPlttA);
        Array.Clear(_objExtPlttB);

        MapBank128(BankA, VramCnt[0], lcdcPage: 0, canSubBg: false, canSubObj: false);
        MapBank128(BankB, VramCnt[1], lcdcPage: 8, canSubBg: false, canSubObj: false);
        MapBank128(BankC, VramCnt[2], lcdcPage: 16, canSubBg: true, canSubObj: false);
        MapBank128(BankD, VramCnt[3], lcdcPage: 24, canSubBg: false, canSubObj: true);

        // Bank E (64 KiB = 4 pages)
        if ((VramCnt[4] & 0x80) != 0)
        {
            int mst = VramCnt[4] & 7;
            switch (mst)
            {
                case 0: MapPages(_lcdc, 32, BankE, 4); break;
                case 1: MapPages(_bgA, 0, BankE, 4); break;
                case 2: MapPages(_objA, 0, BankE, 4); break;
                case 3: MapPages(_texPltt, 0, BankE, 4); break;
                case 4: MapPages(_bgExtPlttA, 0, BankE, 2); break;
            }
        }

        // Bank F & G (16 KiB = 1 page each)
        MapBank16(BankF, VramCnt[5], lcdcPage: 36);
        MapBank16(BankG, VramCnt[6], lcdcPage: 37);

        // Bank H (32 KiB = 2 pages)
        if ((VramCnt[7] & 0x80) != 0)
        {
            int mst = VramCnt[7] & 3;
            switch (mst)
            {
                case 0: MapPages(_lcdc, 38, BankH, 2); break;
                case 1: MapPages(_bgB, 0, BankH, 2); break;
                case 2: MapPages(_bgExtPlttB, 0, BankH, 2); break;
            }
        }

        // Bank I (16 KiB = 1 page)
        if ((VramCnt[8] & 0x80) != 0)
        {
            int mst = VramCnt[8] & 3;
            switch (mst)
            {
                case 0: MapPages(_lcdc, 40, BankI, 1); break;
                case 1: MapPages(_bgB, 2, BankI, 1); break;
                case 2: MapPages(_objB, 0, BankI, 1); break;
                case 3: _objExtPlttB[0] = (BankI, 0); break;
            }
        }
    }

    private void MapBank128(byte[] bank, byte cnt, int lcdcPage, bool canSubBg, bool canSubObj)
    {
        if ((cnt & 0x80) == 0) return;
        int mst = cnt & 7;
        int ofs = (cnt >> 3) & 3;

        switch (mst)
        {
            case 0: MapPages(_lcdc, lcdcPage, bank, 8); break;
            case 1: MapPages(_bgA, ofs * 8, bank, 8); break;
            case 2: MapPages(_objA, (ofs & 1) * 8, bank, 8); break;
            case 3: MapPages(_tex, ofs * 8, bank, 8); break;
            case 4:
                if (canSubBg) MapPages(_bgB, 0, bank, 8);
                else if (canSubObj) MapPages(_objB, 0, bank, 8);
                break;
        }
    }

    private void MapBank16(byte[] bank, byte cnt, int lcdcPage)
    {
        if ((cnt & 0x80) == 0) return;
        int mst = cnt & 7;
        int ofs = (cnt >> 3) & 3;
        int pageOff = (ofs & 1) + ((ofs >> 1) * 2);

        switch (mst)
        {
            case 0: MapPages(_lcdc, lcdcPage, bank, 1); break;
            case 1: MapPages(_bgA, pageOff, bank, 1); break;
            case 2: MapPages(_objA, pageOff, bank, 1); break;
            case 3:
                int slot = (ofs & 1) + ((ofs >> 1) * 4);
                if (slot < _texPltt.Length) _texPltt[slot] = (bank, 0);
                break;
            case 4:
                if ((ofs & 1) < _bgExtPlttA.Length) _bgExtPlttA[ofs & 1] = (bank, 0);
                break;
            case 5:
                _objExtPlttA[0] = (bank, 0);
                break;
        }
    }

    private static void MapPages((byte[]? Bank, int Offset)[] table, int startPage, byte[] bank, int pageCount)
    {
        for (int i = 0; i < pageCount && startPage + i < table.Length; i++)
        {
            table[startPage + i] = (bank, i * PageSize);
        }
    }

    private bool ResolveCpu(uint addr, out byte[] bank, out int offset)
    {
        uint sub = (addr >> 20) & 0xF;
        (byte[]? b, int off) entry;
        int inPage = (int)(addr & (PageSize - 1));

        switch (sub)
        {
            case 0x0 or 0x1:
                entry = _bgA[(addr >> 14) & 31];
                break;
            case 0x2 or 0x3:
                entry = _bgB[(addr >> 14) & 7];
                break;
            case 0x4 or 0x5:
                entry = _objA[(addr >> 14) & 15];
                break;
            case 0x6 or 0x7:
                entry = _objB[(addr >> 14) & 7];
                break;
            default:
                uint lcdcPage = (addr - 0x06800000) >> 14;
                entry = lcdcPage < (uint)_lcdc.Length ? _lcdc[lcdcPage] : (null, 0);
                break;
        }

        if (entry.b is not null)
        {
            bank = entry.b;
            offset = entry.off + inPage;
            return true;
        }

        bank = Array.Empty<byte>();
        offset = 0;
        return false;
    }

    public byte ReadCpu8(uint addr) => ResolveCpu(addr, out var b, out int o) ? b[o] : (byte)0;
    public ushort ReadCpu16(uint addr) => ResolveCpu(addr & ~1u, out var b, out int o) ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2)) : (ushort)0;
    public uint ReadCpu32(uint addr) => ResolveCpu(addr & ~3u, out var b, out int o) ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4)) : 0u;

    public void WriteCpu8(uint addr, byte v)
    {
        if (ResolveCpu(addr, out var b, out int o))
        {
            b[o] = v;
            if (addr >= 0x06800000) TexVersion++;
        }
    }

    public void WriteCpu16(uint addr, ushort v)
    {
        if (ResolveCpu(addr & ~1u, out var b, out int o))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o, 2), v);
            if (addr >= 0x06800000) TexVersion++;
        }
    }

    public void WriteCpu32(uint addr, uint v)
    {
        if (ResolveCpu(addr & ~3u, out var b, out int o))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), v);
            if (addr >= 0x06800000) TexVersion++;
        }
    }

    public byte ReadBgA8(uint off) => ReadFromTable(_bgA, off & 0x7FFFF);
    public ushort ReadBgA16(uint off) => ReadFromTable16(_bgA, off & 0x7FFFE);
    public byte ReadBgB8(uint off) => ReadFromTable(_bgB, off & 0x1FFFF);
    public ushort ReadBgB16(uint off) => ReadFromTable16(_bgB, off & 0x1FFFE);
    public byte ReadObjA8(uint off) => ReadFromTable(_objA, off & 0x3FFFF);
    public ushort ReadObjA16(uint off) => ReadFromTable16(_objA, off & 0x3FFFE);
    public byte ReadObjB8(uint off) => ReadFromTable(_objB, off & 0x1FFFF);
    public ushort ReadObjB16(uint off) => ReadFromTable16(_objB, off & 0x1FFFE);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public byte ReadTex8(uint off)
    {
        uint m = off & 0x7FFFFu;
        var entry = _tex[m >> 14];
        return entry.Bank is not null ? entry.Bank[entry.Offset + (int)(m & 0x3FFFu)] : (byte)0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public ushort ReadTex16(uint off)
    {
        uint m = off & 0x7FFFEu;
        var entry = _tex[m >> 14];
        if (entry.Bank is null) return 0;
        int o = entry.Offset + (int)(m & 0x3FFFu);
        return (ushort)(entry.Bank[o] | (entry.Bank[o + 1] << 8));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public ushort ReadTexPltt16(uint off)
    {
        uint m = (off < (6 * PageSize) ? off : (off % (6 * PageSize))) & ~1u;
        var entry = _texPltt[m >> 14];
        if (entry.Bank is null) return 0;
        int o = entry.Offset + (int)(m & 0x3FFEu);
        return (ushort)(entry.Bank[o] | (entry.Bank[o + 1] << 8));
    }
    public ushort ReadLcdc16(uint off) => ReadFromTable16(_lcdc, off % (41 * PageSize));

    public ushort ReadBgExtPltt16(bool isEngineB, int slot, int paletteIndex, int colorIndex)
    {
        uint off = (uint)(slot * 8192 + paletteIndex * 512 + colorIndex * 2);
        var table = isEngineB ? _bgExtPlttB : _bgExtPlttA;
        return ReadFromTable16(table, off);
    }

    public ushort ReadObjExtPltt16(bool isEngineB, int paletteIndex, int colorIndex)
    {
        uint off = (uint)(paletteIndex * 512 + colorIndex * 2);
        var table = isEngineB ? _objExtPlttB : _objExtPlttA;
        return ReadFromTable16(table, off);
    }

    private static byte ReadFromTable((byte[]? Bank, int Offset)[] table, uint off)
    {
        int page = (int)(off >> 14);
        if ((uint)page >= (uint)table.Length) return 0;
        var entry = table[page];
        return entry.Bank is not null ? entry.Bank[entry.Offset + (int)(off & (PageSize - 1))] : (byte)0;
    }

    private static ushort ReadFromTable16((byte[]? Bank, int Offset)[] table, uint off)
    {
        int page = (int)(off >> 14);
        if ((uint)page >= (uint)table.Length) return 0;
        var entry = table[page];
        return entry.Bank is not null
            ? BinaryPrimitives.ReadUInt16LittleEndian(entry.Bank.AsSpan(entry.Offset + (int)(off & (PageSize - 1)), 2))
            : (ushort)0;
    }
}
