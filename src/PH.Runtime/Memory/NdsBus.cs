using System.Buffers.Binary;
using PH.RomTools.Nds;

namespace PH.Runtime.Memory;

/// <summary>
/// Nintendo DS ARM9 memory map and MMIO bus:
/// Main RAM (4 MiB), ITCM (32 KiB), DTCM (16 KiB), Shared WRAM (32 KiB),
/// Palette RAM, VRAM (656 KiB across banks A-I), OAM, BIOS/Vectors, and I/O registers.
/// </summary>
public sealed class NdsBus
{
    public const int MainRamSize = 4 * 1024 * 1024;
    public const int ItcmSize = 32 * 1024;
    public const int DtcmSize = 16 * 1024;
    public const int SharedWramSize = 32 * 1024;
    public const int PaletteRamSize = 2 * 1024;
    public const int OamSize = 2 * 1024;

    // VRAM banks: A(128K), B(128K), C(128K), D(128K), E(64K), F(16K), G(16K), H(32K), I(16K)
    public byte[] MainRam { get; } = new byte[MainRamSize];
    public byte[] Itcm { get; } = new byte[ItcmSize];
    public byte[] Dtcm { get; } = new byte[DtcmSize];
    public byte[] SharedWram { get; } = new byte[SharedWramSize];
    public byte[] PaletteRam { get; } = new byte[PaletteRamSize];
    public byte[] Oam { get; } = new byte[OamSize];
    public Video.VramController Vram { get; } = new();

    // Raw MMIO backing store for registers that simply latch written values (0x04000000..0x040010FF)
    public byte[] IoRegs { get; } = new byte[0x1200];

    // CP15 TCM configuration
    public bool ItcmEnabled { get; set; } = true;
    public uint ItcmSizeBytes { get; set; } = 0x02000000; // NDS default: ITCM mirrors across 0x00000000..0x01FFFFFF
    public bool DtcmEnabled { get; set; } = true;
    public uint DtcmBase { get; set; } = 0x027E0000;
    public uint DtcmSizeBytes { get; set; } = 0x4000;

    // Interrupt state
    public uint Ime { get; set; }
    public uint Ie { get; set; }
    public uint If { get; set; }
    public int GxIrqCountdown { get; set; }

    // Display timing
    public ushort VCount { get; set; }
    public ushort DispStat { get; set; }

    // Input state (active-low bits, 0 = pressed, 1 = released)
    public ushort KeyInput { get; set; } = 0x03FF; // A,B,Sel,Start,R,L,U,D,RSh,LSh all released
    public ushort ExtKeyIn { get; set; } = 0x2C00; // Nitro SDK HW_BUTTON_XY_BUF: bit10=X, bit11=Y, bit13=Debug (1=released), bit15=LidClosed (1=closed)

    // 100% Native Analog Movement Vector (WASD / Arrows / XInput Gamepad) -> consumed directly by AZEP PlayerControl hooks (0x020B0328 / 0x020B034C), ZERO touch simulation!
    public float NativeMoveX { get; set; }     // -1.0 (West/Left) .. +1.0 (East/Right)
    public float NativeMoveY { get; set; }     // -1.0 (North/Up)  .. +1.0 (South/Down)
    public float NativeMoveSpeed { get; set; } // 0.0 (Stop) .. 1.0 (Full Run)

    // Hardware Subsystems
    public Hardware.MathCoprocessor Math { get; } = new();
    public Hardware.TimerController Timers { get; } = new();
    public Hardware.IpcPxiController Pxi { get; }
    public Hardware.CartridgeController Cartridge { get; }
    public Hardware.GxCommandLog Gx { get; } = new();
    public Audio.NdsSoundEngine Sound { get; }

    // Diagnostics / Trace
    public bool TraceMmio { get; set; }
    public uint DebugLastPc { get; set; }
    public Dictionary<uint, long> UnknownMmioWrites { get; } = new();

    public NdsRom Rom { get; }

    public int FirmwareLanguage { get; }

    public NdsBus(NdsRom rom, int firmwareLanguage = 5)
    {
        Rom = rom;
        FirmwareLanguage = System.Math.Clamp(firmwareLanguage, 1, 5);
        Sound = new Audio.NdsSoundEngine(this);
        Pxi = new Hardware.IpcPxiController(this);
        Cartridge = new Hardware.CartridgeController(rom);
        InitializeBootEnvironment();
    }

    private void InitializeBootEnvironment()
    {
        // Populate NDS BIOS boot info area in Main RAM (0x027FF800..0x027FFFFF)
        // Chip ID, Header copy at 0x027FFE00, User settings at 0x027FFC80, ARM7 ready flags.
        Write32(0x027FF800, 0x00000FC2); // Cartridge Chip ID (128MB Macronix)
        Write32(0x027FF804, 0x00000FC2);
        Write16(0x027FF808, Rom.Header.HeaderCrc);
        Write16(0x027FF80A, Rom.Header.SecureAreaCrc);
        Write16(0x027FF850, 0x5835);     // ARM7 BIOS CRC
        Write16(0x027FF864, 0x0000);     // Boot indicator (normal cart boot)
        Write32(0x027FF868, 0x00000000);
        Write16(0x027FF874, Rom.Header.HeaderCrc);
        Write16(0x027FF876, Rom.Header.SecureAreaCrc);

        // Copy cartridge header (first 0x170 bytes) to 0x027FFE00 as NDS firmware does
        byte[] rawHeader = File.ReadAllBytes(Rom.FilePath);
        Array.Copy(rawHeader, 0, MainRam, 0x003FFE00, 0x170);

        // NDS Firmware User Settings at 0x027FFC80 (Version 5, Language = Spanish (4), calibration)
        int u = 0x003FFC80;
        MainRam[u + 0x00] = 5; // Version
        MainRam[u + 0x02] = 1; // Favorite color
        MainRam[u + 0x03] = 1; // Birth month
        MainRam[u + 0x04] = 1; // Birth day
        // Nickname "Link" in UTF-16LE
        string nick = "Link";
        for (int i = 0; i < nick.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x06 + i * 2, 2), nick[i]);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x1A, 2), (ushort)nick.Length);
        // Touch calibration (valid non-zero 1:1 16x mapping across 256x192 for Nitro SDK TP_GetUserInfo!)
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x58, 2), 0x0200); // ADC X1 (32 * 16)
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x5A, 2), 0x0200); // ADC Y1 (32 * 16)
        MainRam[u + 0x5C] = 32;  // SCR X1
        MainRam[u + 0x5D] = 32;  // SCR Y1
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x5E, 2), 0x0E00); // ADC X2 (224 * 16)
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x60, 2), 0x0A00); // ADC Y2 (160 * 16)
        MainRam[u + 0x62] = 224; // SCR X2
        MainRam[u + 0x63] = 160; // SCR Y2
        // Language & flags: bits 0..2 = Language (0=JP, 1=EN, 2=FR, 3=DE, 4=IT, 5=ES!)
        BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan(u + 0x64, 2), (ushort)(FirmwareLanguage & 7));

        // Shared IPC key/touch/RTC state area in Main RAM (0x027FFFA8)
        Write16(0x027FFFA8, ExtKeyIn);

        // ARM7 PXI callback ready bitmask (checked by PXI_IsCallbackReady at 0x027FFF8C)
        Write32(0x027FFF8C, 0xFFFFFFFF);

        // Load decompressed arm9.bin into Main RAM at Arm9RamAddress (0x02000000)
        // Note: crt0 checks ModuleParams.CompressedStaticEnd; since BlzDecompressor already cleared it to 0,
        // crt0 skips in-RAM BLZ decompression and proceeds straight to autoload (ITCM/DTCM) & NitroMain!
        byte[] arm9 = Rom.ReadArm9Decompressed(out _);
        uint arm9RamOffset = Rom.Header.Arm9RamAddress & 0x003FFFFF;
        Array.Copy(arm9, 0, MainRam, (int)arm9RamOffset, arm9.Length);
    }

    public void RequestInterrupt(uint bitMask)
    {
        If |= bitMask;
    }

    public bool HasPendingInterrupt => (Ime & 1) != 0 && (Ie & If) != 0;

    public byte Read8(uint addr)
    {
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            return Dtcm[(addr - DtcmBase) & (DtcmSize - 1)];
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            return Itcm[addr & (ItcmSize - 1)];
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                return MainRam[addr & (MainRamSize - 1)];
            case 0x03:
                return SharedWram[addr & (SharedWramSize - 1)];
            case 0x04:
                return (byte)(ReadMmio32(addr & ~3u) >> (int)((addr & 3) * 8));
            case 0x05:
                return PaletteRam[addr & (PaletteRamSize - 1)];
            case 0x06:
                return ReadVram8(addr);
            case 0x07:
                return Oam[addr & (OamSize - 1)];
            default:
                return 0;
        }
    }

    public ushort Read16(uint addr)
    {
        addr &= ~1u;
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(Dtcm.AsSpan((int)((addr - DtcmBase) & (DtcmSize - 1)), 2));
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(Itcm.AsSpan((int)(addr & (ItcmSize - 1)), 2));
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                return BinaryPrimitives.ReadUInt16LittleEndian(MainRam.AsSpan((int)(addr & (MainRamSize - 1)), 2));
            case 0x03:
                return BinaryPrimitives.ReadUInt16LittleEndian(SharedWram.AsSpan((int)(addr & (SharedWramSize - 1)), 2));
            case 0x04:
                return ReadMmio16(addr);
            case 0x05:
                return BinaryPrimitives.ReadUInt16LittleEndian(PaletteRam.AsSpan((int)(addr & (PaletteRamSize - 1)), 2));
            case 0x06:
                return ReadVram16(addr);
            case 0x07:
                return BinaryPrimitives.ReadUInt16LittleEndian(Oam.AsSpan((int)(addr & (OamSize - 1)), 2));
            default:
                return 0;
        }
    }

    public uint Read32(uint addr)
    {
        addr &= ~3u;
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(Dtcm.AsSpan((int)((addr - DtcmBase) & (DtcmSize - 1)), 4));
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(Itcm.AsSpan((int)(addr & (ItcmSize - 1)), 4));
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                return BinaryPrimitives.ReadUInt32LittleEndian(MainRam.AsSpan((int)(addr & (MainRamSize - 1)), 4));
            case 0x03:
                return BinaryPrimitives.ReadUInt32LittleEndian(SharedWram.AsSpan((int)(addr & (SharedWramSize - 1)), 4));
            case 0x04:
                return ReadMmio32(addr);
            case 0x05:
                return BinaryPrimitives.ReadUInt32LittleEndian(PaletteRam.AsSpan((int)(addr & (PaletteRamSize - 1)), 4));
            case 0x06:
                return ReadVram32(addr);
            case 0x07:
                return BinaryPrimitives.ReadUInt32LittleEndian(Oam.AsSpan((int)(addr & (OamSize - 1)), 4));
            default:
                return 0;
        }
    }

    public void Write8(uint addr, byte value)
    {
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            Dtcm[(addr - DtcmBase) & (DtcmSize - 1)] = value;
            return;
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            Itcm[addr & (ItcmSize - 1)] = value;
            return;
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                MainRam[addr & (MainRamSize - 1)] = value;
                break;
            case 0x03:
                SharedWram[addr & (SharedWramSize - 1)] = value;
                break;
            case 0x04:
                WriteMmio8(addr, value);
                break;
            case 0x05:
                PaletteRam[addr & (PaletteRamSize - 1)] = value;
                break;
            case 0x06:
                WriteVram8(addr, value);
                break;
            case 0x07:
                Oam[addr & (OamSize - 1)] = value;
                break;
        }
    }

    public void Write16(uint addr, ushort value)
    {
        addr &= ~1u;
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(Dtcm.AsSpan((int)((addr - DtcmBase) & (DtcmSize - 1)), 2), value);
            return;
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(Itcm.AsSpan((int)(addr & (ItcmSize - 1)), 2), value);
            return;
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                BinaryPrimitives.WriteUInt16LittleEndian(MainRam.AsSpan((int)(addr & (MainRamSize - 1)), 2), value);
                break;
            case 0x03:
                BinaryPrimitives.WriteUInt16LittleEndian(SharedWram.AsSpan((int)(addr & (SharedWramSize - 1)), 2), value);
                break;
            case 0x04:
                WriteMmio16(addr, value);
                break;
            case 0x05:
                BinaryPrimitives.WriteUInt16LittleEndian(PaletteRam.AsSpan((int)(addr & (PaletteRamSize - 1)), 2), value);
                break;
            case 0x06:
                WriteVram16(addr, value);
                break;
            case 0x07:
                BinaryPrimitives.WriteUInt16LittleEndian(Oam.AsSpan((int)(addr & (OamSize - 1)), 2), value);
                break;
        }
    }

    public void Write32(uint addr, uint value)
    {
        addr &= ~3u;
        if (DtcmEnabled && addr >= DtcmBase && addr < DtcmBase + DtcmSizeBytes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Dtcm.AsSpan((int)((addr - DtcmBase) & (DtcmSize - 1)), 4), value);
            return;
        }
        if (ItcmEnabled && addr < ItcmSizeBytes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Itcm.AsSpan((int)(addr & (ItcmSize - 1)), 4), value);
            return;
        }

        uint region = addr >> 24;
        switch (region)
        {
            case 0x02:
                BinaryPrimitives.WriteUInt32LittleEndian(MainRam.AsSpan((int)(addr & (MainRamSize - 1)), 4), value);
                break;
            case 0x03:
                BinaryPrimitives.WriteUInt32LittleEndian(SharedWram.AsSpan((int)(addr & (SharedWramSize - 1)), 4), value);
                break;
            case 0x04:
                WriteMmio32(addr, value);
                break;
            case 0x05:
                BinaryPrimitives.WriteUInt32LittleEndian(PaletteRam.AsSpan((int)(addr & (PaletteRamSize - 1)), 4), value);
                break;
            case 0x06:
                WriteVram32(addr, value);
                break;
            case 0x07:
                BinaryPrimitives.WriteUInt32LittleEndian(Oam.AsSpan((int)(addr & (OamSize - 1)), 4), value);
                break;
        }
    }

    private ushort ReadMmio16(uint addr)
    {
        return addr switch
        {
            0x04000004 => (ushort)((DispStat & 0xFFF8) | (VCount >= 192 ? 1 : 0) | (VCount == ((DispStat >> 8) | ((DispStat & 0x80) << 1)) ? 4 : 0)),
            0x04000006 => VCount,
            0x04000100 => Timers.ReadCounter(0),
            0x04000102 => Timers.ReadControl(0),
            0x04000104 => Timers.ReadCounter(1),
            0x04000106 => Timers.ReadControl(1),
            0x04000108 => Timers.ReadCounter(2),
            0x0400010A => Timers.ReadControl(2),
            0x0400010C => Timers.ReadCounter(3),
            0x0400010E => Timers.ReadControl(3),
            0x04000130 => KeyInput,
            0x04000180 => Pxi.ReadIpcSync(),
            0x04000184 => Pxi.ReadFifoCnt(),
            0x040001A0 => Cartridge.AuxSpiCnt,
            0x040001A2 => Cartridge.ReadAuxSpiData(),
            0x04000208 => (ushort)Ime,
            0x04000280 => Math.DivCnt,
            0x040002B0 => Math.SqrtCnt,
            _ => (addr - 0x04000000) < (uint)IoRegs.Length - 1
                ? BinaryPrimitives.ReadUInt16LittleEndian(IoRegs.AsSpan((int)(addr - 0x04000000), 2))
                : (ushort)0
        };
    }

    private uint ReadMmio32(uint addr)
    {
        if (addr == 0x04100000) return Pxi.ReadFifoRecv();
        if (addr == 0x04100010) return Cartridge.ReadCardData(this);

        return addr switch
        {
            0x04000004 => (uint)ReadMmio16(0x04000004) | ((uint)VCount << 16),
            0x04000100 => (uint)Timers.ReadCounter(0) | ((uint)Timers.ReadControl(0) << 16),
            0x04000104 => (uint)Timers.ReadCounter(1) | ((uint)Timers.ReadControl(1) << 16),
            0x04000108 => (uint)Timers.ReadCounter(2) | ((uint)Timers.ReadControl(2) << 16),
            0x0400010C => (uint)Timers.ReadCounter(3) | ((uint)Timers.ReadControl(3) << 16),
            0x04000130 => KeyInput | ((uint)ReadMmio16(0x04000132) << 16),
            0x04000180 => Pxi.ReadIpcSync(),
            0x04000184 => Pxi.ReadFifoCnt(),
            0x040001A4 => Cartridge.RomCtrl,
            0x04000208 => Ime,
            0x04000210 => Ie,
            0x04000214 => If,
            0x04000280 => Math.DivCnt,
            0x04000290 => (uint)Math.DivNumer,
            0x04000294 => (uint)(Math.DivNumer >> 32),
            0x04000298 => (uint)Math.DivDenom,
            0x0400029C => (uint)(Math.DivDenom >> 32),
            0x040002A0 => (uint)Math.DivResult,
            0x040002A4 => (uint)(Math.DivResult >> 32),
            0x040002A8 => (uint)Math.DivRemResult,
            0x040002AC => (uint)(Math.DivRemResult >> 32),
            0x040002B0 => Math.SqrtCnt,
            0x040002B4 => Math.SqrtResult,
            0x040002B8 => (uint)Math.SqrtParam,
            0x040002BC => (uint)(Math.SqrtParam >> 32),
            0x04000600 => Gx.ReadGxStat(),
            >= 0x04000620 and <= 0x0400062C => Gx.ReadPosResult((int)((addr - 0x04000620) >> 2)),
            >= 0x04000640 and <= 0x0400067C => Gx.ReadClipMtxResult((int)((addr - 0x04000640) >> 2)),
            >= 0x04000680 and <= 0x040006A0 => Gx.ReadVecMtxResult((int)((addr - 0x04000680) >> 2)),
            _ => (addr - 0x04000000) < (uint)IoRegs.Length - 3
                ? BinaryPrimitives.ReadUInt32LittleEndian(IoRegs.AsSpan((int)(addr - 0x04000000), 4))
                : 0u
        };
    }

    private void WriteMmio8(uint addr, byte value)
    {
        if (addr >= 0x040001A8 && addr <= 0x040001AF)
        {
            Cartridge.WriteCommandByte((int)(addr - 0x040001A8), value);
            return;
        }
        switch (addr)
        {
            case >= 0x04000360 and <= 0x0400037F:
                Gx.WriteFogTable8((int)(addr - 0x04000360), value);
                break;
            case 0x04000340:
                Gx.WriteAlphaTestRef(value);
                break;
            case 0x04000180: Pxi.WriteIpcSync((ushort)((Pxi.ReadIpcSync() & 0xFF00) | value)); return;
            case 0x04000181: Pxi.WriteIpcSync((ushort)((Pxi.ReadIpcSync() & 0x00FF) | (value << 8))); return;
            case 0x04000184: Pxi.WriteFifoCnt((ushort)((Pxi.ReadFifoCnt() & 0xFF00) | value)); return;
            case 0x04000185: Pxi.WriteFifoCnt((ushort)((Pxi.ReadFifoCnt() & 0x00FF) | (value << 8))); return;
            case 0x040001A0: Cartridge.AuxSpiCnt = (ushort)((Cartridge.AuxSpiCnt & 0xFF00) | value); return;
            case 0x040001A1: Cartridge.AuxSpiCnt = (ushort)((Cartridge.AuxSpiCnt & 0x00FF) | (value << 8)); return;
            case 0x04000208: Ime = (uint)(value & 1); return;
            case >= 0x04000240 and <= 0x04000246: Vram.WriteVramCnt((int)(addr - 0x04000240), value); break;
            case 0x04000248: Vram.WriteVramCnt(7, value); break;
            case 0x04000249: Vram.WriteVramCnt(8, value); break;
        }
        uint off = addr - 0x04000000;
        if (off < (uint)IoRegs.Length)
        {
            IoRegs[off] = value;
        }
    }

    private void WriteMmio16(uint addr, ushort value)
    {
        switch (addr)
        {
            case 0x04000004:
                DispStat = (ushort)((uint)(DispStat & 0x0007) | (value & 0xFFF8u));
                return;
            case 0x04000060:
                Gx.WriteDisp3dCnt(value);
                break;
            case 0x04000340:
                Gx.WriteAlphaTestRef((byte)value);
                break;
            case 0x0400035C:
                Gx.WriteFogOffset(value);
                break;
            case >= 0x04000360 and <= 0x0400037E:
                {
                    int fi = (int)(addr - 0x04000360);
                    Gx.WriteFogTable8(fi, (byte)value);
                    Gx.WriteFogTable8(fi + 1, (byte)(value >> 8));
                }
                break;
            case >= 0x04000380 and <= 0x040003BE:
                Gx.WriteToonTable16((int)((addr - 0x04000380) >> 1), value);
                break;
            case 0x04000100: Timers.WriteReload(0, value); return;
            case 0x04000102: Timers.WriteControl(0, value); return;
            case 0x04000104: Timers.WriteReload(1, value); return;
            case 0x04000106: Timers.WriteControl(1, value); return;
            case 0x04000108: Timers.WriteReload(2, value); return;
            case 0x0400010A: Timers.WriteControl(2, value); return;
            case 0x0400010C: Timers.WriteReload(3, value); return;
            case 0x0400010E: Timers.WriteControl(3, value); return;
            case 0x04000180:
                Pxi.WriteIpcSync(value);
                return;
            case 0x04000184:
                Pxi.WriteFifoCnt(value);
                return;
            case 0x040001A0:
                Cartridge.AuxSpiCnt = value;
                return;
            case 0x040001A2:
                Cartridge.WriteAuxSpiData(value);
                return;
            case 0x04000208:
                Ime = (uint)(value & 1);
                return;
            case 0x04000210:
                Ie = (Ie & 0xFFFF0000) | value;
                return;
            case 0x04000212:
                Ie = (Ie & 0x0000FFFF) | ((uint)value << 16);
                return;
            case 0x04000214:
                If &= ~(uint)value;
                return;
            case 0x04000216:
                If &= ~((uint)value << 16);
                if ((value & 0x0020) != 0 && Gx.WantsGxfifoIrq) GxIrqCountdown = 12;
                return;
            case 0x04000280:
                Math.WriteDivCnt(value);
                return;
            case 0x040002B0:
                Math.WriteSqrtCnt(value);
                return;
        }

        uint off = addr - 0x04000000;
        // Capture previous DMA Enable state before writing DMAxCNT_H (NDS Immediate DMA only triggers on 0->1 edge!)
        bool dmaWasEnabled = false;
        int dmaChannel = -1;
        if (addr is 0x040000BA or 0x040000C6 or 0x040000D2 or 0x040000DE)
        {
            dmaChannel = (int)((addr - 0x040000B0) / 12);
            dmaWasEnabled = (BinaryPrimitives.ReadUInt16LittleEndian(IoRegs.AsSpan((int)off, 2)) & 0x8000) != 0;
        }

        if (off < (uint)IoRegs.Length - 1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(IoRegs.AsSpan((int)off, 2), value);
        }

        if (addr >= 0x04000240 && addr <= 0x04000248)
        {
            SyncVramCntPair(addr, value);
        }

        if (dmaChannel >= 0)
        {
            MaybeRunDma(dmaChannel, risingEdge: !dmaWasEnabled);
        }
    }

    private void WriteMmio32(uint addr, uint value)
    {
        if (addr >= 0x04000400 && addr < 0x04000600)
        {
            Gx.WriteRegister(addr, value);
            Gx.CheckGxfifoIrq(this);
            return;
        }
        if (addr == 0x04000060)
        {
            Gx.WriteDisp3dCnt((ushort)value);
        }
        else if (addr == 0x04000340)
        {
            Gx.WriteAlphaTestRef((byte)value);
        }
        else if (addr == 0x04000358)
        {
            Gx.WriteFogColor(value);
        }
        else if (addr == 0x0400035C)
        {
            Gx.WriteFogOffset((ushort)value);
        }
        else if (addr >= 0x04000360 && addr <= 0x0400037C)
        {
            int fi = (int)(addr - 0x04000360);
            Gx.WriteFogTable8(fi + 0, (byte)value);
            Gx.WriteFogTable8(fi + 1, (byte)(value >> 8));
            Gx.WriteFogTable8(fi + 2, (byte)(value >> 16));
            Gx.WriteFogTable8(fi + 3, (byte)(value >> 24));
        }
        else if (addr >= 0x04000380 && addr <= 0x040003BC)
        {
            int idx = (int)((addr - 0x04000380) >> 1);
            Gx.WriteToonTable16(idx, (ushort)value);
            Gx.WriteToonTable16(idx + 1, (ushort)(value >> 16));
        }
        else if (addr == 0x04000350)
        {
            Gx.WriteClearColor(value);
        }
        else if (addr == 0x04000600)
        {
            Gx.WriteGxStat(value, this);
            return;
        }

        switch (addr)
        {
            case 0x04000004:
                DispStat = (ushort)((uint)(DispStat & 0x0007) | (value & 0xFFF8u));
                return;
            case 0x04000100: Timers.WriteReload(0, (ushort)value); Timers.WriteControl(0, (ushort)(value >> 16)); return;
            case 0x04000104: Timers.WriteReload(1, (ushort)value); Timers.WriteControl(1, (ushort)(value >> 16)); return;
            case 0x04000108: Timers.WriteReload(2, (ushort)value); Timers.WriteControl(2, (ushort)(value >> 16)); return;
            case 0x0400010C: Timers.WriteReload(3, (ushort)value); Timers.WriteControl(3, (ushort)(value >> 16)); return;
            case 0x04000180:
                Pxi.WriteIpcSync((ushort)value);
                return;
            case 0x04000184:
                Pxi.WriteFifoCnt((ushort)value);
                return;
            case 0x04000188:
                Pxi.WriteFifoSend(value);
                return;
            case 0x040001A0:
                Cartridge.AuxSpiCnt = (ushort)value;
                Cartridge.WriteAuxSpiData((ushort)(value >> 16));
                return;
            case 0x040001A4:
                Cartridge.WriteRomCtrl(value, this);
                return;
            case 0x040001A8:
                Cartridge.WriteCommandWord(0, value);
                return;
            case 0x040001AC:
                Cartridge.WriteCommandWord(1, value);
                return;
            case 0x04000208:
                Ime = value & 1;
                return;
            case 0x04000210:
                Ie = value;
                return;
            case 0x04000214:
                If &= ~value;
                if ((value & (1u << 21)) != 0 && Gx.WantsGxfifoIrq) GxIrqCountdown = 12;
                return;
            case 0x04000280:
                Math.WriteDivCnt((ushort)value);
                return;
            case 0x04000290:
                Math.WriteDivNumerLow(value);
                return;
            case 0x04000294:
                Math.WriteDivNumerHigh(value);
                return;
            case 0x04000298:
                Math.WriteDivDenomLow(value);
                return;
            case 0x0400029C:
                Math.WriteDivDenomHigh(value);
                return;
            case 0x040002B0:
                Math.WriteSqrtCnt((ushort)value);
                return;
            case 0x040002B8:
                Math.WriteSqrtParamLow(value);
                return;
            case 0x040002BC:
                Math.WriteSqrtParamHigh(value);
                return;
        }

        uint off = addr - 0x04000000;
        bool dmaWasEnabled = false;
        int dmaChannel = -1;
        if (addr is 0x040000B8 or 0x040000C4 or 0x040000D0 or 0x040000DC)
        {
            dmaChannel = (int)((addr - 0x040000B0) / 12);
            dmaWasEnabled = (BinaryPrimitives.ReadUInt32LittleEndian(IoRegs.AsSpan((int)off, 4)) & 0x80000000) != 0;
        }

        if (off < (uint)IoRegs.Length - 3)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(IoRegs.AsSpan((int)off, 4), value);
        }

        if (addr >= 0x04000240 && addr <= 0x04000248)
        {
            SyncVramCntPair(addr, (ushort)value);
            SyncVramCntPair(addr + 2, (ushort)(value >> 16));
        }

        if (dmaChannel >= 0)
        {
            MaybeRunDma(dmaChannel, risingEdge: !dmaWasEnabled);
        }
    }

    public void MaybeRunDma(int channel, bool risingEdge = false)
    {
        int baseOff = 0xB0 + channel * 12;
        uint src = BinaryPrimitives.ReadUInt32LittleEndian(IoRegs.AsSpan(baseOff, 4));
        uint dst = BinaryPrimitives.ReadUInt32LittleEndian(IoRegs.AsSpan(baseOff + 4, 4));
        uint cnt = BinaryPrimitives.ReadUInt32LittleEndian(IoRegs.AsSpan(baseOff + 8, 4));

        if ((cnt & 0x80000000) == 0)
        {
            return; // Not enabled
        }

        uint mode = (cnt >> 27) & 7;
        // Mode 0 = Immediate (ONLY on 0->1 enable edge!), Mode 5 = DS Cartridge, Mode 7 = GXFIFO
        if (mode == 0 && !risingEdge)
        {
            return;
        }
        if (mode != 0 && mode != 5 && mode != 7)
        {
            return;
        }

        if (mode == 5 && !Cartridge.HasDataReady)
        {
            return;
        }

        uint count = cnt & 0x1FFFFF;
        if (count == 0) count = 0x200000;

        bool is32 = ((cnt >> 26) & 1) != 0;
        uint dstCtrl = (cnt >> 21) & 3;
        uint srcCtrl = (cnt >> 23) & 3;
        bool repeat = ((cnt >> 25) & 1) != 0;
        bool irq = ((cnt >> 30) & 1) != 0;

        int step = is32 ? 4 : 2;
        uint curSrc = src;
        uint curDst = dst;

        if (mode == 5)
        {
            // DS Cartridge DMA: hardware issues one DRQ per 32-bit word until the entire card block finishes.
            while (Cartridge.HasDataReady)
            {
                for (uint i = 0; i < count && Cartridge.HasDataReady; i++)
                {
                    uint w = Read32(curSrc);
                    Write32(curDst, w);
                    if (dstCtrl == 0 || dstCtrl == 3) curDst += 4;
                    else if (dstCtrl == 1) curDst -= 4;
                }
            }
            if (dstCtrl != 3)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(IoRegs.AsSpan(baseOff + 4, 4), curDst);
            }
        }
        else
        {
            for (uint i = 0; i < count; i++)
            {
                if (is32)
                {
                    Write32(curDst, Read32(curSrc));
                }
                else
                {
                    Write16(curDst, Read16(curSrc));
                }

                if (srcCtrl == 0) curSrc += (uint)step;
                else if (srcCtrl == 1) curSrc -= (uint)step;

                if (dstCtrl == 0 || dstCtrl == 3) curDst += (uint)step;
                else if (dstCtrl == 1) curDst -= (uint)step;
            }
        }

        if (!repeat || mode == 0)
        {
            cnt &= ~0x80000000u;
            BinaryPrimitives.WriteUInt32LittleEndian(IoRegs.AsSpan(baseOff + 8, 4), cnt);
        }

        if (irq)
        {
            RequestInterrupt(1u << (8 + channel));
        }

        if (mode == 7 || (dst >= 0x04000400 && dst < 0x04000600))
        {
            Gx.CheckGxfifoIrq(this);
        }
    }

    private void SyncVramCntPair(uint addr, ushort val)
    {
        for (int i = 0; i < 2; i++)
        {
            uint a = addr + (uint)i;
            byte b = (byte)((val >> (i * 8)) & 0xFF);
            if (a is >= 0x04000240 and <= 0x04000246) Vram.WriteVramCnt((int)(a - 0x04000240), b);
            else if (a == 0x04000248) Vram.WriteVramCnt(7, b);
            else if (a == 0x04000249) Vram.WriteVramCnt(8, b);
        }
    }

    private byte ReadVram8(uint addr) => Vram.ReadCpu8(addr);
    private ushort ReadVram16(uint addr) => Vram.ReadCpu16(addr);
    private uint ReadVram32(uint addr) => Vram.ReadCpu32(addr);
    private void WriteVram8(uint addr, byte v) => Vram.WriteCpu8(addr, v);
    private void WriteVram16(uint addr, ushort v) => Vram.WriteCpu16(addr, v);
    private void WriteVram32(uint addr, uint v) => Vram.WriteCpu32(addr, v);
}
