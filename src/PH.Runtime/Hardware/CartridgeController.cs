using System.Buffers.Binary;
using PH.RomTools.Nds;
using PH.Runtime.Memory;

namespace PH.Runtime.Hardware;

/// <summary>
/// Nintendo DS Game Card (ROM + Save SPI) controller.
/// Serves NitroROM reads directly from PH.RomTools.NdsRom when AZEP executes NitroFS/Overlay reads.
/// </summary>
public sealed class CartridgeController
{
    private readonly NdsRom _rom;
    private readonly byte[] _romData;
    private readonly byte[] _cmd = new byte[8];

    public ushort AuxSpiCnt { get; set; }
    public uint RomCtrl { get; private set; }

    private uint _readOffset;
    private uint _bytesRemaining;
    private bool _isChipIdRead;

    public bool HasDataReady => _bytesRemaining > 0;
    public long TotalRomReads { get; private set; }
    public long TotalRomBytesRead { get; private set; }
    public string LastCommandSummary { get; private set; } = "(none)";

    public CartridgeController(NdsRom rom)
    {
        _rom = rom;
        _romData = File.ReadAllBytes(rom.FilePath);
    }

    public void WriteCommandByte(int index, byte value)
    {
        if (index is >= 0 and < 8)
        {
            _cmd[index] = value;
        }
    }

    public void WriteCommandWord(int wordIndex, uint value)
    {
        int baseIdx = wordIndex * 4;
        _cmd[baseIdx + 0] = (byte)value;
        _cmd[baseIdx + 1] = (byte)(value >> 8);
        _cmd[baseIdx + 2] = (byte)(value >> 16);
        _cmd[baseIdx + 3] = (byte)(value >> 24);
    }

    public void WriteRomCtrl(uint value, NdsBus bus)
    {
        RomCtrl = value & ~0x80800000u;
        if ((value & 0x80000000) == 0)
        {
            return;
        }

        uint blockSizeCode = (value >> 24) & 7;
        uint blockBytes = blockSizeCode switch
        {
            0 => 0,
            7 => 4,
            _ => 0x100u << (int)blockSizeCode
        };

        byte opcode = _cmd[0];
        _isChipIdRead = false;

        switch (opcode)
        {
            case 0xB7: // Standard encrypted/main-mode ROM data read (big-endian offset in cmd[1..4])
                _readOffset = ((uint)_cmd[1] << 24) | ((uint)_cmd[2] << 16) | ((uint)_cmd[3] << 8) | _cmd[4];
                if (_readOffset < 0x8000)
                {
                    _readOffset = 0x8000 + (_readOffset & 0x1FF);
                }
                _bytesRemaining = blockBytes;
                TotalRomReads++;
                LastCommandSummary = $"op=0x{opcode:X2} off=0x{_readOffset:X8} len={blockBytes} AuxSpiCnt=0x{AuxSpiCnt:X4} RomCtrl=0x{value:X8}";
                break;

            case 0xB8: // Get Chip ID
            case 0x90:
                _isChipIdRead = true;
                _bytesRemaining = blockBytes > 0 ? blockBytes : 4;
                break;

            case 0x00: // Header read
                _readOffset = 0;
                _bytesRemaining = blockBytes;
                break;

            default:
                _bytesRemaining = blockBytes;
                break;
        }

        if (_bytesRemaining > 0)
        {
            RomCtrl |= 0x80800000u; // Busy + Data Word Ready
            // Trigger any pending Cartridge DMA (mode 5)
            for (int ch = 0; ch < 4; ch++)
            {
                bus.MaybeRunDma(ch);
            }
        }
        else if ((AuxSpiCnt & 0x4000) != 0)
        {
            bus.RequestInterrupt(1u << 19); // Card transfer complete IRQ
        }
    }

    public uint ReadCardData(NdsBus bus)
    {
        if (_bytesRemaining == 0)
        {
            return 0xFFFFFFFF;
        }

        uint word;
        if (_isChipIdRead)
        {
            word = 0x00000FC2; // 128 MiB Macronix
        }
        else
        {
            uint off = _readOffset;
            if (off + 4 <= (uint)_romData.Length)
            {
                word = BinaryPrimitives.ReadUInt32LittleEndian(_romData.AsSpan((int)off, 4));
            }
            else
            {
                word = 0xFFFFFFFF;
            }
            _readOffset = (off & ~0xFFFu) | ((off + 4) & 0xFFFu);
            TotalRomBytesRead += 4;
        }

        _bytesRemaining = _bytesRemaining >= 4 ? _bytesRemaining - 4 : 0;
        if (_bytesRemaining == 0)
        {
            RomCtrl &= ~0x80800000u;
            if ((AuxSpiCnt & 0x4000) != 0)
            {
                bus.RequestInterrupt(1u << 19); // Card transfer complete IRQ
            }
        }

        return word;
    }

    public ushort ReadAuxSpiData() => 0x0000;
    public void WriteAuxSpiData(ushort value) { }
}
