using PH.Runtime.Cpu;
using PH.Runtime.Memory;

namespace PH.Runtime.Hardware;

/// <summary>
/// High-Level Emulation (HLE) of Nintendo DS ARM9 BIOS Software Interrupts (SWI 0x00..0x1F).
/// </summary>
public static class BiosSwi
{
    public static void Execute(Arm9Cpu cpu, uint swiNumber)
    {
        switch (swiNumber)
        {
            case 0x03: // WaitByLoop(r0 = count)
                cpu.Cycles += Math.Max(1, cpu.R[0] * 4L);
                break;

            case 0x04: // IntrWait(r0 = discardOldFlags, r1 = waitFlags)
                HandleIntrWait(cpu, cpu.R[0] != 0, cpu.R[1]);
                break;

            case 0x05: // VBlankIntrWait()
                HandleIntrWait(cpu, true, 0x00000001);
                break;

            case 0x06: // Halt()
                cpu.Halted = true;
                break;

            case 0x09: // Div(r0 = num, r1 = denom) -> r0=quot, r1=rem, r3=abs(quot)
                {
                    int num = (int)cpu.R[0];
                    int den = (int)cpu.R[1];
                    if (den == 0)
                    {
                        cpu.R[0] = (uint)(num < 0 ? 1 : -1);
                        cpu.R[1] = (uint)num;
                        cpu.R[3] = 1;
                    }
                    else
                    {
                        int q = num / den;
                        int r = num % den;
                        cpu.R[0] = (uint)q;
                        cpu.R[1] = (uint)r;
                        cpu.R[3] = (uint)Math.Abs(q);
                    }
                }
                break;

            case 0x0B: // CpuSet(r0 = src, r1 = dst, r2 = mode/count)
                CpuSet(cpu.Bus, cpu.R[0], cpu.R[1], cpu.R[2]);
                break;

            case 0x0C: // CpuFastSet(r0 = src, r1 = dst, r2 = mode/count)
                CpuFastSet(cpu.Bus, cpu.R[0], cpu.R[1], cpu.R[2]);
                break;

            case 0x0D: // Sqrt(r0 = val)
                cpu.R[0] = (uint)Math.Sqrt(cpu.R[0]);
                break;

            case 0x0E: // GetCRC16(r0 = initial, r1 = addr, r2 = len)
                {
                    uint crc = cpu.R[0] & 0xFFFF;
                    uint addr = cpu.R[1];
                    uint len = cpu.R[2];
                    for (uint i = 0; i < len; i++)
                    {
                        crc ^= cpu.Bus.Read8(addr + i);
                        for (int b = 0; b < 8; b++)
                        {
                            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
                        }
                    }
                    cpu.R[0] = crc & 0xFFFF;
                }
                break;

            case 0x0F: // IsDebugger()
                cpu.R[0] = 0;
                break;

            case 0x11: // LZ77UnCompWram(r0 = src, r1 = dst)
            case 0x12: // LZ77UnCompVram(r0 = src, r1 = dst)
                Lz77UnComp(cpu.Bus, cpu.R[0], cpu.R[1]);
                break;

            case 0x14: // RLUnCompWram
            case 0x15: // RLUnCompVram
                RlUnComp(cpu.Bus, cpu.R[0], cpu.R[1]);
                break;

            default:
                cpu.Log($"[BIOS] Unhandled SWI 0x{swiNumber:X2} at PC=0x{cpu.LastPc:X8} (r0=0x{cpu.R[0]:X8}, r1=0x{cpu.R[1]:X8}, r2=0x{cpu.R[2]:X8})");
                break;
        }
    }

    private static void HandleIntrWait(Arm9Cpu cpu, bool discardOld, uint flags)
    {
        // BIOS IRQ check flags live at DTCM_TOP - 8 (0x027E3FF8)
        uint checkFlagsAddr = cpu.Bus.DtcmBase + cpu.Bus.DtcmSizeBytes - 8;
        if (discardOld)
        {
            uint cur = cpu.Bus.Read32(checkFlagsAddr);
            cpu.Bus.Write32(checkFlagsAddr, cur & ~flags);
        }

        // Advance frame to next VBlank if waiting for VBlank so execution progresses cleanly
        if ((flags & 1) != 0)
        {
            cpu.Bus.VCount = 192;
            cpu.Bus.RequestInterrupt(1);
            uint cur = cpu.Bus.Read32(checkFlagsAddr);
            cpu.Bus.Write32(checkFlagsAddr, cur | 1);
            cpu.FrameCount++;
        }
    }

    private static void CpuSet(NdsBus bus, uint src, uint dst, uint cnt)
    {
        uint count = cnt & 0x1FFFFF;
        bool fixedSrc = (cnt & (1u << 24)) != 0;
        bool is32 = (cnt & (1u << 26)) != 0;

        if (is32)
        {
            uint fillVal = bus.Read32(src);
            for (uint i = 0; i < count; i++)
            {
                uint v = fixedSrc ? fillVal : bus.Read32(src + i * 4);
                bus.Write32(dst + i * 4, v);
            }
        }
        else
        {
            ushort fillVal = bus.Read16(src);
            for (uint i = 0; i < count; i++)
            {
                ushort v = fixedSrc ? fillVal : bus.Read16(src + i * 2);
                bus.Write16(dst + i * 2, v);
            }
        }
    }

    private static void CpuFastSet(NdsBus bus, uint src, uint dst, uint cnt)
    {
        uint count = (cnt & 0x1FFFFF) & ~7u;
        bool fixedSrc = (cnt & (1u << 24)) != 0;
        uint fillVal = bus.Read32(src);
        for (uint i = 0; i < count; i++)
        {
            uint v = fixedSrc ? fillVal : bus.Read32(src + i * 4);
            bus.Write32(dst + i * 4, v);
        }
    }

    private static void Lz77UnComp(NdsBus bus, uint src, uint dst)
    {
        uint header = bus.Read32(src);
        uint decompSize = header >> 8;
        src += 4;
        uint written = 0;

        while (written < decompSize)
        {
            byte flags = bus.Read8(src++);
            for (int bit = 0; bit < 8 && written < decompSize; bit++)
            {
                if ((flags & 0x80) == 0)
                {
                    bus.Write8(dst + written, bus.Read8(src++));
                    written++;
                }
                else
                {
                    byte b1 = bus.Read8(src++);
                    byte b2 = bus.Read8(src++);
                    int len = ((b1 >> 4) & 0xF) + 3;
                    int disp = (((b1 & 0xF) << 8) | b2) + 1;
                    for (int j = 0; j < len && written < decompSize; j++)
                    {
                        byte b = bus.Read8(dst + written - (uint)disp);
                        bus.Write8(dst + written, b);
                        written++;
                    }
                }
                flags <<= 1;
            }
        }
    }

    private static void RlUnComp(NdsBus bus, uint src, uint dst)
    {
        uint header = bus.Read32(src);
        uint decompSize = header >> 8;
        src += 4;
        uint written = 0;

        while (written < decompSize)
        {
            byte flag = bus.Read8(src++);
            if ((flag & 0x80) == 0)
            {
                int len = (flag & 0x7F) + 1;
                for (int i = 0; i < len && written < decompSize; i++)
                {
                    bus.Write8(dst + written++, bus.Read8(src++));
                }
            }
            else
            {
                int len = (flag & 0x7F) + 3;
                byte val = bus.Read8(src++);
                for (int i = 0; i < len && written < decompSize; i++)
                {
                    bus.Write8(dst + written++, val);
                }
            }
        }
    }
}
