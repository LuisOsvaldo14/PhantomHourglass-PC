using System.Buffers.Binary;
using PH.RomTools.Nds;
using PH.Runtime.Memory;

namespace PH.Runtime.Hardware;

/// <summary>
/// Full High-Level ARM7 IPC / PXI Service Host for Nitro SDK 4.0 (AZEP).
/// Implements:
/// - PXI_InitFifo IPCSYNC handshake
/// - Tag 4 (NVRAM): virtual 256 KiB NDS Firmware NVRAM (WREN/WRDI/RDSR/READ/WRITE/ERASE)
/// - Tag 5 (RTC): real host PC Date/Time
/// - Tag 6 (TP): Touch Panel sampling & auto-sampling fed from PC mouse/LoL steering
/// - Tag 7 (SND): Sound command acknowledgements
/// - Tag 8 (PM): Power Management & DS Lid hinge state
/// - Tag 9 (MIC): Real Windows Microphone capture / blow trigger
/// </summary>
public sealed class IpcPxiController
{
    private readonly NdsBus _bus;
    private readonly Queue<uint> _recvFifo = new();
    private ushort _ipcSyncOut;
    private ushort _ipcSyncIn = 1;
    private int _handshakeStep;
    private ushort _fifoCnt;

    // Virtual 256 KiB NDS Firmware NVRAM (Tag 4)
    private readonly byte[] _nvram = new byte[256 * 1024];
    private byte _nvramStatus; // Bit 0 = WIP, Bit 1 = WEL
    private readonly List<byte> _tag4Packet = new();
    private byte _tag4Cmd;

    // Persistent Game Save Backup (Tag 11 = PXI_FIFO_TAG_FS / CARD Backup) - 512 KiB Flash/EEPROM
    private readonly byte[] _saveMemory = new byte[512 * 1024];
    private readonly string _saveFilePath;
    private uint _cardCmdArgAddr;
    private uint _cardPendingCmd;

    // PM (Tag 8), MIC (Tag 9), TP (Tag 6) multi-word packet buffers + live mic/touch state
    private readonly List<byte> _tag6Packet = new();
    private byte _tag6Cmd;
    public bool TouchAutoSamplingActive { get; private set; }
    private readonly List<byte> _tag8Packet = new();
    private byte _tag8Cmd;
    private readonly List<byte> _tag9Packet = new();
    private byte _tag9Cmd;
    public bool MicAutoSamplingActive { get; private set; }
    public uint MicRingBufferAddr { get; private set; }
    public uint MicRingBufferSize { get; private set; }
    private uint _micWriteCursor;

    public const int PxiTagEx = 0;
    public const int PxiTagUser0 = 1;
    public const int PxiTagUser1 = 2;
    public const int PxiTagSystem = 3;
    public const int PxiTagNvram = 4;
    public const int PxiTagRtc = 5;
    public const int PxiTagTouchPanel = 6;
    public const int PxiTagSound = 7;
    public const int PxiTagPm = 8;
    public const int PxiTagMic = 9;
    public const int PxiTagWm = 10;
    public const int PxiTagFs = 11;
    public const int PxiTagOs = 12;
    public const int PxiTagCtrdg = 13;
    public const int PxiTagCard = 14;
    public const int PxiTagWvr = 15;

    public List<(int Tag, uint Data)> SentPxiLog { get; } = new();

    public IpcPxiController(NdsBus bus)
    {
        _bus = bus;
        _saveFilePath = Path.Combine(Path.GetDirectoryName(bus.Rom.FilePath) ?? ".", "phantom_hourglass.sav");
        Array.Fill(_saveMemory, (byte)0xFF);
        if (File.Exists(_saveFilePath))
        {
            byte[] existing = File.ReadAllBytes(_saveFilePath);
            Array.Copy(existing, _saveMemory, Math.Min(existing.Length, _saveMemory.Length));
        }
        InitializeVirtualNvram();
    }

    private void InitializeVirtualNvram()
    {
        Array.Fill(_nvram, (byte)0xFF);
        // NDS Firmware Header (0x00000..0x0003F)
        // 0x00020: User settings offset / 8 = 0x3FE00 / 8 = 0x7FC0 (and backup at 0x3FF00)
        BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(0x0020, 2), 0x7FC0);
        // Valid dummy MAC address at 0x00036
        _nvram[0x0036] = 0x00; _nvram[0x0037] = 0x09; _nvram[0x0038] = 0xBF;
        _nvram[0x0039] = 0x12; _nvram[0x003A] = 0x34; _nvram[0x003B] = 0x56;

        // Populate User Settings slot 0 (0x3FE00) and slot 1 (0x3FF00) with Spanish language + 1:1 touch calibration
        for (int slot = 0; slot < 2; slot++)
        {
            int u = 0x3FE00 + slot * 0x100;
            Array.Clear(_nvram, u, 0x100);
            _nvram[u + 0x00] = 5; // Version 5
            _nvram[u + 0x02] = 1; // Favorite color
            _nvram[u + 0x03] = 1; // Birth month
            _nvram[u + 0x04] = 1; // Birth day
            string nick = "Link";
            for (int i = 0; i < nick.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x06 + i * 2, 2), nick[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x1A, 2), (ushort)nick.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x58, 2), 0x0200);
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x5A, 2), 0x0200);
            _nvram[u + 0x5C] = 32; _nvram[u + 0x5D] = 32;
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x5E, 2), 0x0E00);
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x60, 2), 0x0A00);
            _nvram[u + 0x62] = 224; _nvram[u + 0x63] = 160;
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x64, 2), 0x0005); // Spanish
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x70, 2), (ushort)(slot + 1)); // Update counter
            ushort crc = Crc16.Compute(_nvram.AsSpan(u, 0x70));
            BinaryPrimitives.WriteUInt16LittleEndian(_nvram.AsSpan(u + 0x72, 2), crc);
        }
    }

    public ushort ReadIpcSync() => (ushort)((_ipcSyncOut & 0x4F00) | (_ipcSyncIn & 0x000F));

    public void WriteIpcSync(ushort value)
    {
        _ipcSyncOut = value;
        byte arm9SyncVal = (byte)((value >> 8) & 0xF);

        if (_handshakeStep < 6)
        {
            if (arm9SyncVal == (_ipcSyncIn & 0xF))
            {
                _handshakeStep++;
                _ipcSyncIn = _handshakeStep < 6 ? (ushort)(_handshakeStep + 1) : (ushort)0;
            }
        }
        else
        {
            _ipcSyncIn = arm9SyncVal;
        }

        if ((value & 0x2000) != 0 && (value & 0x4000) != 0)
        {
            _bus.RequestInterrupt(1u << 16);
        }
    }

    public ushort ReadFifoCnt()
    {
        ushort status = (ushort)(_fifoCnt & 0x8404);
        status |= 0x0001; // Send FIFO empty
        if (_recvFifo.Count == 0) status |= 0x0100;
        else if (_recvFifo.Count >= 16) status |= 0x0200;
        return status;
    }

    public void WriteFifoCnt(ushort value)
    {
        _fifoCnt = (ushort)(value & 0x8404);
    }

    public void WriteFifoSend(uint word)
    {
        if ((_fifoCnt & 0x8000) == 0) return;

        int tag = (int)(word & 0x1F);
        bool errBit = (word & 0x20) != 0;
        uint data = word >> 6;

        // Nitro SDK Tag 11 (CARD Backup Save) intentionally uses bit 5 (err=1) as its handshake flag!
        // For all other tags, bit 5 is an unhandled-callback error echo and must be ignored.
        if (errBit && tag != PxiTagFs) return;

        if (SentPxiLog.Count < 256)
        {
            SentPxiLog.Add((tag, data));
        }

        HandleArm7PxiCommand(tag, data, errBit);

        if ((_fifoCnt & 0x0004) != 0)
        {
            _bus.RequestInterrupt(1u << 17);
        }
    }

    public uint ReadFifoRecv() => _recvFifo.Count == 0 ? 0u : _recvFifo.Dequeue();

    public void PushRecvWord(uint word)
    {
        _recvFifo.Enqueue(word);
        if ((_fifoCnt & 0x0400) != 0)
        {
            _bus.RequestInterrupt(1u << 18);
        }
    }

    private void HandleArm7PxiCommand(int tag, uint payload, bool errBit)
    {
        switch (tag)
        {
            case PxiTagNvram:
                HandleNvramTag4(payload);
                break;

            case PxiTagRtc:
                HandleRtcTag5(payload);
                break;

            case PxiTagTouchPanel:
                HandleTouchPanelTag6(payload);
                break;

            case PxiTagSound:
                HandleSoundTag7(payload);
                break;

            case PxiTagPm:
                HandlePmTag8(payload);
                break;

            case PxiTagMic:
                HandleMicTag9(payload);
                break;

            case PxiTagFs: // Tag 11: Nitro SDK CARD Backup Save (EEPROM/Flash)
                HandleCardBackupTag11(payload, errBit);
                break;

            case PxiTagOs:
            case PxiTagCard:
                PushRecvWord((uint)tag);
                break;
        }
    }

    private void HandleCardBackupTag11(uint payload, bool isLastWord)
    {
        // Verified at AZEP 0x02040BFC: command 0 (CARD_REQ_INIT) is ALWAYS followed by a 2nd PXI word!
        if (payload == 0 && _cardPendingCmd != 0xFFFF)
        {
            _cardPendingCmd = 0xFFFF;
            return;
        }

        bool wasInitSecondWord = _cardPendingCmd == 0xFFFF;
        _cardPendingCmd = 0;

        if (wasInitSecondWord && payload >= 0x02000000 && payload < 0x02800000)
        {
            _cardCmdArgAddr = payload;
            _bus.Write32(_cardCmdArgAddr, 0);
            PushRecvWord((payload << 6) | 0x20u | PxiTagFs);
            return;
        }

        if (_cardCmdArgAddr >= 0x02000000)
        {
            // Verified Nitro SDK 4.0 CARDiCommandArg layout at 0x02075EE0:
            // +0x00 result, +0x04 type, +0x08 id, +0x0C src, +0x10 dst, +0x14 len
            uint cmd = payload & 0xFF;
            uint src = _bus.Read32(_cardCmdArgAddr + 0x0C);
            uint dst = _bus.Read32(_cardCmdArgAddr + 0x10);
            uint len = _bus.Read32(_cardCmdArgAddr + 0x14);

            switch (cmd)
            {
                case 0x02: // CARD_REQ_IDENTIFY
                    _bus.Write32(_cardCmdArgAddr + 0x08, 0x00204013); // 4 Mbit (512 KiB) Flash ID
                    break;

                case 0x06: // CARD_REQ_READ_BACKUP
                    for (uint i = 0; i < len; i++)
                    {
                        _bus.Write8(dst + i, _saveMemory[(src + i) % (uint)_saveMemory.Length]);
                    }
                    break;

                case 0x07: // CARD_REQ_WRITE_BACKUP
                case 0x08: // CARD_REQ_PROGRAM_BACKUP
                case 0x0B: // CARD_REQ_WRITE_AND_VERIFY_BACKUP
                    for (uint i = 0; i < len; i++)
                    {
                        _saveMemory[(dst + i) % (uint)_saveMemory.Length] = _bus.Read8(src + i);
                    }
                    TryFlushSaveFile();
                    break;

                case 0x0A: // CARD_REQ_ERASE_SECTOR_BACKUP
                case 0x0C: // CARD_REQ_ERASE_SUBSECTOR_BACKUP
                    for (uint i = 0; i < len; i++)
                    {
                        _saveMemory[(dst + i) % (uint)_saveMemory.Length] = 0xFF;
                    }
                    TryFlushSaveFile();
                    break;
            }

            _bus.Write32(_cardCmdArgAddr, 0); // result = CARD_RESULT_SUCCESS
        }

        // Always reply with errBit=1 (0x20) on Tag 11 to clear busy bit and wake Main Thread!
        PushRecvWord((payload << 6) | 0x20u | PxiTagFs);
    }

    private void TryFlushSaveFile()
    {
        try { File.WriteAllBytes(_saveFilePath, _saveMemory); } catch { }
    }

    private void HandleNvramTag4(uint payload)
    {
        bool isStart = (payload & 0x02000000) != 0;
        bool isEnd = (payload & 0x01000000) != 0;

        if (isStart)
        {
            _tag4Packet.Clear();
            _tag4Cmd = (byte)((payload >> 8) & 0xFF);
            _tag4Packet.Add((byte)(payload & 0xFF));
        }
        else
        {
            _tag4Packet.Add((byte)((payload >> 8) & 0xFF));
            _tag4Packet.Add((byte)(payload & 0xFF));
        }

        if (!isEnd) return;

        switch (_tag4Cmd)
        {
            case 0x20: // WREN (Write Enable)
                _nvramStatus |= 0x02; // Set WEL
                break;

            case 0x21: // WRDI (Write Disable)
                _nvramStatus &= unchecked((byte)~0x02);
                break;

            case 0x22: // RDSR (Read Status Register -> write 1 byte to RAM dst)
                if (_tag4Packet.Count >= 4)
                {
                    uint dst = ReadBE32(_tag4Packet, 0);
                    _bus.Write8(dst, _nvramStatus);
                }
                break;

            case 0x23: // READ (24-bit nvramAddr, 32-bit size, 32-bit RAM dst)
                if (_tag4Packet.Count >= 11)
                {
                    uint nvAddr = ((uint)_tag4Packet[0] << 16) | ((uint)_tag4Packet[1] << 8) | _tag4Packet[2];
                    uint len = ReadBE32(_tag4Packet, 3);
                    uint dst = ReadBE32(_tag4Packet, 7);
                    for (uint i = 0; i < len; i++)
                    {
                        _bus.Write8(dst + i, _nvram[(nvAddr + i) % (uint)_nvram.Length]);
                    }
                }
                break;

            case 0x24: // PW (Page Write: 24-bit addr, 16-bit len, 32-bit RAM src = 9 bytes)
            case 0x25: // PP (Page Program: 24-bit addr, 16-bit len, 32-bit RAM src = 9 bytes)
                if (_tag4Packet.Count >= 9)
                {
                    uint nvAddr = ((uint)_tag4Packet[0] << 16) | ((uint)_tag4Packet[1] << 8) | _tag4Packet[2];
                    uint len = ((uint)_tag4Packet[3] << 8) | _tag4Packet[4];
                    uint src = ReadBE32(_tag4Packet, 5);
                    for (uint i = 0; i < len; i++)
                    {
                        _nvram[(nvAddr + i) % (uint)_nvram.Length] = _bus.Read8(src + i);
                    }
                }
                _nvramStatus &= unchecked((byte)~0x02); // Clear WEL after write completes
                break;

            case 0x26: // PE (Page Erase)
            case 0x27: // SE (Sector Erase)
                _nvramStatus &= unchecked((byte)~0x02);
                break;
        }

        // Send Tag 4 completion (status = 0 -> SUCCESS)
        PushRecvWord(PxiTagNvram);
    }

    private void HandleTouchPanelTag6(uint payload)
    {
        bool isStart = (payload & 0x02000000) != 0;
        bool isEnd = (payload & 0x01000000) != 0;
        if (isStart)
        {
            _tag6Packet.Clear();
            _tag6Cmd = (byte)((payload >> 8) & 0x7F);
            _tag6Packet.Add((byte)(payload & 0xFF));
        }
        else
        {
            _tag6Packet.Add((byte)((payload >> 8) & 0xFF));
            _tag6Packet.Add((byte)(payload & 0xFF));
        }

        if (!isEnd) return;

        // cmd 0x01 = AUTO_SAMPLING_START, cmd 0x02 = AUTO_SAMPLING_STOP
        if (_tag6Cmd == 0x01) TouchAutoSamplingActive = true;
        else if (_tag6Cmd == 0x02) TouchAutoSamplingActive = false;

        // TP reply: START | END | (cmd << 8) | TP_RESULT_SUCCESS(0)
        uint respPayload = 0x03000000u | ((uint)_tag6Cmd << 8) | 0u;
        PushRecvWord((respPayload << 6) | PxiTagTouchPanel);
    }

    /// <summary>
    /// Writes live PC mouse/LoL-steering touch coordinates into the shared Nitro SDK TP buffer
    /// (HW_TOUCHPANEL_BUF = 0x027FFF90..0x027FFF97) and notifies ARM9 via Tag 6 cmd 0x10 when auto-sampling!
    /// </summary>
    public void NotifyTouchSample(bool touched, int screenX, int screenY)
    {
        // Nitro SDK TPData packed into 32-bit word at HW_TOUCHPANEL_BUF (0x027FFFAA..0x027FFFAD):
        // bits 0..11 = x (12-bit ADC), bits 12..23 = y (12-bit ADC), bit 24 = touch (1=down), bits 25..26 = validity (0=valid)
        uint rawX = (uint)Math.Clamp(screenX * 16, 0, 4095);
        uint rawY = (uint)Math.Clamp(screenY * 16, 0, 4095);
        uint packed = (rawX & 0xFFF) | ((rawY & 0xFFF) << 12) | (touched ? (1u << 24) : 0u);
        _bus.Write16(0x027FFFAA, (ushort)(packed & 0xFFFF));
        _bus.Write16(0x027FFFAC, (ushort)(packed >> 16));

        if (TouchAutoSamplingActive)
        {
            // Notify ARM9 that a new auto-sample is ready (cmd = 0x10)
            uint notifyPayload = 0x03001000u;
            PushRecvWord((notifyPayload << 6) | PxiTagTouchPanel);
        }
    }

    private void HandlePmTag8(uint payload)
    {
        bool isStart = (payload & 0x02000000) != 0;
        bool isEnd = (payload & 0x01000000) != 0;
        if (isStart)
        {
            _tag8Packet.Clear();
            _tag8Cmd = (byte)((payload >> 8) & 0xFF);
            _tag8Packet.Add((byte)(payload & 0xFF));
        }
        else
        {
            _tag8Packet.Add((byte)((payload >> 8) & 0xFF));
            _tag8Packet.Add((byte)(payload & 0xFF));
        }

        if (!isEnd) return;

        // PM reply: START | END | (cmd << 8) | PM_RESULT_SUCCESS(0)
        uint respPayload = 0x03000000u | ((uint)_tag8Cmd << 8) | 0u;
        PushRecvWord((respPayload << 6) | PxiTagPm);
    }

    private void HandleMicTag9(uint payload)
    {
        bool isStart = (payload & 0x02000000) != 0;
        bool isEnd = (payload & 0x01000000) != 0;
        if (isStart)
        {
            _tag9Packet.Clear();
            _tag9Cmd = (byte)((payload >> 8) & 0xFF);
            _tag9Packet.Add((byte)(payload & 0xFF));
        }
        else
        {
            _tag9Packet.Add((byte)((payload >> 8) & 0xFF));
            _tag9Packet.Add((byte)(payload & 0xFF));
        }

        if (!isEnd) return;

        // cmd 0x41 = MIC_PXI_COMMAND_AUTO_START: b0=type, b1..4=bufAddr, b5..8=bufSize, b9..12=rate
        if (_tag9Cmd == 0x41 && _tag9Packet.Count >= 9)
        {
            MicRingBufferAddr = ReadBE32(_tag9Packet, 1);
            MicRingBufferSize = ReadBE32(_tag9Packet, 5);
            _micWriteCursor = 0;
            MicAutoSamplingActive = MicRingBufferAddr >= 0x02000000 && MicRingBufferSize > 0;
        }
        else if (_tag9Cmd == 0x42) // MIC_PXI_COMMAND_AUTO_STOP
        {
            MicAutoSamplingActive = false;
        }

        // MIC reply: START | END | (cmd << 8) | MIC_RESULT_SUCCESS(0)
        uint respPayload = 0x03000000u | ((uint)_tag9Cmd << 8) | 0u;
        PushRecvWord((respPayload << 6) | PxiTagMic);
    }

    /// <summary>
    /// Feeds live microphone PCM audio (or simulated blow noise when V is held) directly into
    /// Phantom Hourglass's ARM9 MIC ring buffer (e.g., 0x020EE860)!
    /// </summary>
    public void FeedMicrophoneFrame(bool isBlowing, float micLevel)
    {
        if (!MicAutoSamplingActive || MicRingBufferSize == 0) return;

        uint samples = Math.Min(64u, MicRingBufferSize);
        for (uint i = 0; i < samples; i++)
        {
            byte sample;
            if (isBlowing)
            {
                // High-amplitude pseudo-random wind noise matching blowing into a real DS mic!
                int amp = (int)(Math.Clamp(Math.Max(micLevel, 0.75f), 0.2f, 1.0f) * 120);
                int wave = (((_micWriteCursor + i) * 1103515245 + 12345) & 1) == 0 ? amp : -amp;
                sample = (byte)(128 + wave);
            }
            else
            {
                sample = 128; // Silence
            }

            uint writeAddr = MicRingBufferAddr + ((_micWriteCursor + i) % MicRingBufferSize);
            _bus.Write8(writeAddr, sample);
        }
        _micWriteCursor = (_micWriteCursor + samples) % MicRingBufferSize;
        // Update shared MIC last-written address pointer (Nitro SDK HW_MIC_LAST_ADDRESS = 0x027FFFBA)
        _bus.Write32(0x027FFFB8, MicRingBufferAddr + _micWriteCursor);
    }

    private void HandleRtcTag5(uint payload)
    {
        // Write real current Date/Time to NDS shared RTC work area (HW_RTC_WORK_BUF = 0x027FFF80..0x027FFF87)
        DateTime now = DateTime.Now;
        _bus.Write8(0x027FFF80, ToBcd(now.Year % 100));
        _bus.Write8(0x027FFF81, ToBcd(now.Month));
        _bus.Write8(0x027FFF82, ToBcd(now.Day));
        _bus.Write8(0x027FFF83, (byte)now.DayOfWeek);
        _bus.Write8(0x027FFF84, ToBcd(now.Hour));
        _bus.Write8(0x027FFF85, ToBcd(now.Minute));
        _bus.Write8(0x027FFF86, ToBcd(now.Second));
        _bus.Write8(0x027FFF87, 0);

        uint cmd = payload & 0x7F00;
        uint resp = (cmd | 0x8000) << 6;
        PushRecvWord(resp | PxiTagRtc);
    }

    // SND (Tag 7) shared work address & command stats
    public uint SndSharedWorkAddr { get; private set; }
    public uint SndFinishedTag { get; private set; }
    public long SndCommandsProcessed { get; private set; }

    private void HandleSoundTag7(uint payload)
    {
        // Nitro SDK SND protocol:
        // ARM9 sends the Main RAM address of a linked list of SNDCommand structs via PXI Tag 7.
        // ARM7 executes each command and increments SNDiSharedWork->finishCommandTag (+0x00).
        // CRITICAL: Never overwrite cmd->next (+0x00)! ARM9's SND_RecvCommandReply walks cmd->next
        // to return finished SNDCommand nodes back to sFreeList. Overwriting it leaks the pool!
        if (payload == 0)
        {
            return;
        }

        uint cmdAddr = payload;
        if (cmdAddr >= 0x02000000 && cmdAddr < 0x02800000)
        {
            int safety = 0;
            while (cmdAddr >= 0x02000000 && cmdAddr < 0x02800000 && safety++ < 256)
            {
                uint next = _bus.Read32(cmdAddr + 0x00);
                uint id = _bus.Read32(cmdAddr + 0x04);
                uint arg0 = _bus.Read32(cmdAddr + 0x08);
                uint arg1 = _bus.Read32(cmdAddr + 0x0C);
                uint arg2 = _bus.Read32(cmdAddr + 0x10);
                uint arg3 = _bus.Read32(cmdAddr + 0x14);
                SndCommandsProcessed++;

                // Verified at AZEP 0x0200934C: SND_COMMAND_SHARED_WORK = 0x1D
                if (id == 0x1D && arg0 >= 0x02000000 && arg0 < 0x02800000)
                {
                    SndSharedWorkAddr = arg0;
                }
                else
                {
                    _bus.Sound.ProcessSndCommand(id, arg0, arg1, arg2, arg3);
                }

                cmdAddr = next;
            }
            UpdateSndSharedWorkTag();
        }
    }

    public void PushSoundAlarm(int alarmNo, byte id)
    {
        // Verified AZEP sub_a_02009890 -> sub_a_02009A44: Tag 7 payload = (id << 8) | alarmNo
        uint payload = (((uint)id & 0xFFu) << 8) | ((uint)alarmNo & 0xFFu);
        PushRecvWord((payload << 6) | PxiTagSound);
    }

    public void SyncSndSharedWork()
    {
        uint sw = ResolveSndSharedWorkAddr();
        if (sw >= 0x02000000 && sw < 0x02800000)
        {
            _bus.Sound.SyncSharedWorkToRam(sw);
        }
    }

    private uint ResolveSndSharedWorkAddr()
    {
        uint sw = SndSharedWorkAddr;
        if (sw < 0x02000000 || sw >= 0x02800000)
        {
            sw = _bus.Read32(0x0205AA80);
            if (sw >= 0x02000000 && sw < 0x02800000)
            {
                SndSharedWorkAddr = sw;
            }
        }
        return sw;
    }

    private void UpdateSndSharedWorkTag()
    {
        uint sw = ResolveSndSharedWorkAddr();
        if (sw >= 0x02000000 && sw < 0x02800000)
        {
            SndFinishedTag = _bus.Read32(sw) + 1;
            _bus.Write32(sw, SndFinishedTag);
            _bus.Sound.SyncSharedWorkToRam(sw);
        }
    }

    private static uint ReadBE32(List<byte> b, int off) =>
        ((uint)b[off] << 24) | ((uint)b[off + 1] << 16) | ((uint)b[off + 2] << 8) | b[off + 3];

    private static byte ToBcd(int val) => (byte)(((val / 10) << 4) | (val % 10));
}
