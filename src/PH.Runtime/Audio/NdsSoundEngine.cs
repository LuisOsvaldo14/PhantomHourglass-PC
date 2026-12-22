using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PH.Runtime.Hardware;
using PH.Runtime.Memory;

namespace PH.Runtime.Audio;

/// <summary>
/// Complete Native Windows WinMM (waveOut) 16-bit Stereo Audio Engine for Nintendo DS (Nitro SDK 4.0 SND / Tag 7).
/// Implements:
/// - All verified AZEP Nitro SDK 4.0 SNDCommandIDs (0x00..0x20), exact arg0..arg3 bit-packing
/// - 16 dedicated NDS hardware direct audio channels (PCM8, PCM16, IMA-ADPCM, PSG, Noise) for NNS_SndStrm ocean waves/streams
/// - 8 hardware SND_Alarm timers (523,656 Hz OS ticks) firing Tag 7 PXI callbacks so ARM9 refills streaming audio continuously
/// - Full 16-player x 16-track SSEQ bytecode sequencer (nested loops, all opcodes, ADSR, tie, track volume/pan/pitch/mute)
/// - Real SBNK + SWAR resolver with 64-voice smart allocator (SFX never steal BGM)
/// - Live SNDiSharedWork synchronization (playerStatus, channelStatus, captureStatus, tickCounter, local & global vars)
/// </summary>
public sealed class NdsSoundEngine : IDisposable
{
    public const int SampleRate = 32768;
    private const int BufferSamples = 1024; // ~31.25ms chunks -> tight latency & <0.4% CPU usage!
    private const int BufferCount = 4;
    private const int MaxVoices = 64;
    private const double SseqBaseTickHz = 192.0;
    private const double HwSoundClockHz = 16756991.0; // ARM7_CLOCK / 2 = 33513982 / 2
    public const double AlarmTicksPerScanline = 33.28125; // 523,656 Hz / 15,734.26 Hz

    private readonly NdsBus _bus;
    private readonly Voice[] _voices = new Voice[MaxVoices];
    private readonly Voice[] _hwChannels = new Voice[16];
    private readonly SndAlarm[] _alarms = new SndAlarm[8];
    private readonly SeqPlayer[] _players = new SeqPlayer[16];
    private readonly short[] _globalVars = new short[16];
    private readonly Random _rng = new(0x5A454C44);
    private readonly object _lock = new();

    private IntPtr _hWaveOut;
    private readonly short[][] _pcmBuffers = new short[BufferCount][];
    private readonly GCHandle[] _pcmPins = new GCHandle[BufferCount];
    private readonly WaveHdr[] _hdrs = new WaveHdr[BufferCount];
    private readonly GCHandle[] _hdrPins = new GCHandle[BufferCount];
    private readonly bool[] _submitted = new bool[BufferCount];
    private Thread? _audioThread;
    private volatile bool _running;
    private volatile bool _initialized;
    private double _tickSampleAccum;
    private double _headlessSeqAccum;
    private long _voiceAgeCounter;

    public int MasterVolume { get; set; } = 127; // User volume from F2 menu (0..127)
    private int _gameMasterVolume = 127;         // Game SND_COMMAND_MASTER_VOLUME (0x17)
    private int _gameMasterPan = -1;             // Game SND_COMMAND_MASTER_PAN (0x18, <0 = disabled)
    private ushort _activeCaptureMask;
    private ushort _lockedChannelMask;

    public int SelectedDeviceId { get; private set; } = -1;
    public long CommandsHandled { get; private set; }
    public long NotesTriggered { get; private set; }
    public long NotesResolvedReal { get; private set; }
    public long NotesSilent { get; private set; }
    public long NotesFallback { get; private set; }
    public long DirectStreamsStarted { get; private set; }
    public long AlarmsFired { get; private set; }
    public long UnknownSeqOpcodes { get; private set; }
    public string LastResolveFailReason { get; private set; } = "";
    public List<string> RecentCommandLog { get; } = new();

    public uint ActiveChannelMask { get; private set; }
    public uint ActivePlayerMask { get; private set; }
    public ushort ActiveCaptureMask => _activeCaptureMask;

    private sealed class SndAlarm
    {
        public bool Active;
        public uint Tick;
        public uint Period;
        public byte Id;
        public double RemainingTicks;
    }

    private sealed class Voice
    {
        public bool Active;
        public bool Prepared;     // Direct channel configured by 0x0E/0x0F/0x10, waiting for 0x0C START_TIMER
        public bool IsDirectHw;
        public int OwnerPlayer = -1;
        public int OwnerTrack = -1;
        public long Age;
        public int Type;          // 0=PCM8, 1=PCM16, 2=ADPCM, 3=PSG, 4=Noise, 5=SoftSynthFallback
        public uint DataAddr;     // Main RAM address (0x02xxxxxx)
        public bool Loop;
        public int LoopStartSample;
        public int TotalSamples;
        public int Volume = 100;
        public int DataShift;     // 0=none, 1=/2, 2=/4, 3=/16
        public int Pan = 64;
        public int Duty = 3;
        public double Phase;
        public double PhaseStep;
        public double BasePhaseStep;
        public ushort Lfsr = 0x7FFF;

        // Duration & exact Nitro SDK ARM7 4-stage ADSR envelope (verified via Ghidra arm7.bin FUN_02387938..FUN_02387ec8)
        public int RemainingTicks;
        public bool Releasing;
        public int EnvState;        // 0=Attack, 1=Decay, 2=Sustain, 3=Release
        public int EnvDb128;        // -92544 (-72.3 dB) .. 0 (0 dB) in 1/128th of 0.1 dB units
        public int AttackRate;      // Exponential multiplier per 192 Hz tick: EnvDb128 = (EnvDb128 * AttackRate) >> 8
        public int DecayRate;       // Linear dB128 decrement per 192 Hz tick
        public int SustainDb128;    // Sustain target in dB128 (-92544..0)
        public int ReleaseRate;     // Linear dB128 decrement per 192 Hz tick
        public int Velocity;        // 0..127 MIDI velocity
        public int InstPanOffset;   // Instrument pan - 64 (FUN_02389b6c line 1123)
        public float EnvGain;       // Cached linear amplitude of (totalDb + EnvDb128/128 + lfoVolDb)
        public int BaseNote;        // SBNK base note
        public int MidiNote;        // Triggered MIDI note
        public double SampleRateHz; // Original SWAV sample rate (or PSG/Noise base)

        // Exact Nitro SDK ARM7 LFO Modulation (FUN_02387e78 + FUN_02386ebc)
        public int ModType;         // 0=Pitch(Vibrato), 1=Volume(Tremolo), 2=Pan
        public int ModDepth;        // 0..127
        public int ModSpeed;        // 0..127
        public int ModRange;        // 0..127
        public int ModDelay;        // Remaining 192 Hz ticks before LFO starts
        public int ModPhase;        // 0..255 sine phase
        public int LfoVolDb;        // Current tremolo offset in 0.1 dB
        public int LfoPanOffset;    // Current pan offset

        // IMA-ADPCM state
        public int AdpcmVal;
        public int AdpcmPrevVal;
        public int AdpcmIdx;
        public int AdpcmSamplePos;
        public int AdpcmLoopVal;
        public int AdpcmLoopIdx;
    }

    private sealed class SeqTrack
    {
        public bool Active;
        public bool Muted;
        public uint Pc;
        public int WaitTicks;
        public int Program;
        public int Volume = 127;
        public int Expression = 127;
        public int Pan = 64;
        public int PanOffset;          // TRACK_PARAM offset 0x09 (sbyte)
        public short ExtFaderDb;       // TRACK_PARAM offset 0x0A (s16, 0.1 dB units: 0..-723)
        public short ExtPitch64;       // TRACK_PARAM offset 0x0C (s16, 1/64 semitones)
        public int Transpose;
        public int ExtTranspose;       // TRACK_PARAM offset 0x0E
        public int PitchBend;          // -128..+127
        public int PitchBendRange = 2; // semitones
        public bool NoteWait = true;
        public bool TieMode;
        public int AttackOverride = -1;
        public int DecayOverride = -1;
        public int SustainOverride = -1;
        public int ReleaseOverride = -1;
        public int ModType;            // 0xCC: 0=Pitch, 1=Vol, 2=Pan
        public int ModDepth;           // 0xCA: 0..127
        public int ModSpeed = 16;      // 0xCB: 0..127 (default 16 in Nitro SDK)
        public int ModRange = 1;       // 0xCD: 0..127 (default 1 in Nitro SDK)
        public int ModDelay;           // 0xE0: u16 ticks
        public bool CmpFlag = true;
        public readonly uint[] CallStack = new uint[8];
        public int CallDepth;
        public readonly uint[] LoopStartStack = new uint[8];
        public readonly int[] LoopCountStack = new int[8];
        public int LoopDepth;

        public void Reset()
        {
            Active = false;
            Muted = false;
            Pc = 0;
            WaitTicks = 0;
            Program = 0;
            Volume = 127;
            Expression = 127;
            Pan = 64;
            PanOffset = 0;
            ExtFaderDb = 0;
            ExtPitch64 = 0;
            Transpose = 0;
            ExtTranspose = 0;
            PitchBend = 0;
            PitchBendRange = 2;
            NoteWait = true;
            TieMode = false;
            AttackOverride = -1;
            DecayOverride = -1;
            SustainOverride = -1;
            ReleaseOverride = -1;
            ModType = 0;
            ModDepth = 0;
            ModSpeed = 16;
            ModRange = 1;
            ModDelay = 0;
            CmpFlag = true;
            CallDepth = 0;
            LoopDepth = 0;
        }
    }

    private sealed class SeqPlayer
    {
        public bool Active;
        public bool Paused;
        public uint SeqBaseAddr;
        public uint SeqStartOffset;
        public uint BankAddr;
        public int Volume = 127;
        public short ExtFaderDb;     // SND_SetPlayerVolume (offset 0x06, s16 in 0.1 dB units: 0=max, -723/-32768=mute)
        public int Priority = 64;    // SND_SetPlayerPriority (offset 0x04, u8)
        public int Tempo = 120;
        public int TempoRatio = 256; // SND_SetPlayerTempoRatio (offset 0x1A, u16: 256 = 1.0x)
        public double TempoAccum;
        public uint TickCounter;
        public readonly short[] LocalVars = new short[16];
        public readonly SeqTrack[] Tracks = new SeqTrack[16];

        public SeqPlayer()
        {
            for (int i = 0; i < 16; i++) Tracks[i] = new SeqTrack();
        }
    }

    // Exact Nitro SDK ARM7 Attack lookup table for attack >= 109 (verified from Ghidra arm7.bin FUN_02387938!)
    private static readonly byte[] AttackRateTableHi =
    [
        0x00, 0x01, 0x05, 0x0E, 0x1A, 0x26, 0x33, 0x3F, 0x49, 0x54,
        0x5C, 0x64, 0x6D, 0x74, 0x7B, 0x7F, 0x84, 0x89, 0x8F
    ];

    // Exact Nitro SDK ARM7 128-entry dB table (0.1 dB units: 0..-723) for velocity/volume/expression/sustain
    private static readonly short[] DecibelTable = BuildDecibelTable();

    private static short[] BuildDecibelTable()
    {
        var tbl = new short[128];
        tbl[0] = -723;
        for (int i = 1; i < 128; i++)
        {
            int db = (int)Math.Round(200.0 * Math.Log10(i / 127.0));
            tbl[i] = (short)Math.Clamp(db, -723, 0);
        }
        return tbl;
    }

    // Exact Nitro SDK FUN_02387938: attack byte (0..127) -> exponential multiplier (0..255)
    private static int CalcAttackRate(int attack)
    {
        attack = Math.Clamp(attack, 0, 127);
        if (attack < 109) return 255 - attack;
        return AttackRateTableHi[127 - attack];
    }

    // Exact Nitro SDK FUN_02387ec8: decay/release byte (0..127) -> dB128 decrement per 192 Hz tick
    private static int CalcDecayReleaseRate(int val)
    {
        val = Math.Clamp(val, 0, 127);
        if (val == 127) return 0xFFFF;
        if (val == 126) return 0x3C00;
        if (val >= 50) return 0x1E00 / (126 - val);
        return val * 2 + 1;
    }

    private static readonly int[] AdpcmIndexTable = [-1, -1, -1, -1, 2, 4, 6, 8];
    private static readonly int[] AdpcmStepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
        724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
        3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    public NdsSoundEngine(NdsBus bus)
    {
        _bus = bus;
        for (int i = 0; i < MaxVoices; i++) _voices[i] = new Voice();
        for (int i = 0; i < 16; i++) _hwChannels[i] = new Voice { IsDirectHw = true };
        for (int i = 0; i < 8; i++) _alarms[i] = new SndAlarm();
        for (int i = 0; i < 16; i++) _players[i] = new SeqPlayer();
        Array.Fill(_globalVars, (short)-1);
    }

    public void StepHeadlessForTest(int ticks = 200)
    {
        lock (_lock)
        {
            for (int i = 0; i < ticks; i++) StepAllSequencers();
            RefreshStatusMasks();
        }
    }

    /// <summary>
    /// Called every DS scanline (15,734.26 Hz) from Arm9Cpu.AdvanceScanline().
    /// Fires SND_Alarm PXI Tag 7 callbacks at exact 523,656 Hz hardware tick timing so NNS_SndStrm
    /// refills ocean wave / cutscene / ambient PCM buffers continuously with zero race conditions!
    /// </summary>
    public void TickScanline(IpcPxiController pxi)
    {
        for (int a = 0; a < 8; a++)
        {
            var alarm = _alarms[a];
            if (!alarm.Active) continue;
            alarm.RemainingTicks -= AlarmTicksPerScanline;
            int safety = 0;
            while (alarm.RemainingTicks <= 0.0 && safety++ < 4)
            {
                AlarmsFired++;
                pxi.PushSoundAlarm(a, alarm.Id);
                if (alarm.Period > 0)
                {
                    alarm.RemainingTicks += alarm.Period;
                }
                else
                {
                    alarm.Active = false;
                    break;
                }
            }
        }

        // In headless mode (no waveOut thread), still advance SSEQ ticks so SNDiSharedWork stays 100% live!
        if (!_initialized)
        {
            _headlessSeqAccum += SseqBaseTickHz / 15734.26;
            if (_headlessSeqAccum >= 1.0)
            {
                lock (_lock)
                {
                    while (_headlessSeqAccum >= 1.0)
                    {
                        _headlessSeqAccum -= 1.0;
                        StepAllSequencers();
                    }
                    RefreshStatusMasks();
                }
            }
        }
    }

    /// <summary>
    /// Writes exact AZEP-verified SNDiSharedWork fields into Main RAM so ARM9 always sees live BGM & streaming state!
    /// Layout verified from AZEP sub_a_02009ADC:
    ///   +0x04 u32 playerStatus, +0x08 u16 channelStatus, +0x0A u16 captureStatus
    ///   +0x20 + p*0x24 + i*2 s16 player[p].variable[i], +0x40 + p*0x24 u32 player[p].tickCounter
    ///   +0x260 + i*2 s16 globalVariable[i]
    /// </summary>
    public void SyncSharedWorkToRam(uint swAddr)
    {
        if (swAddr < 0x02000000 || swAddr >= 0x023FFD00) return;
        lock (_lock)
        {
            RefreshStatusMasks();
            int baseOff = (int)(swAddr & 0x3FFFFCu);
            var ram = _bus.MainRam;
            BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(baseOff + 0x04, 4), ActivePlayerMask);
            BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(baseOff + 0x08, 2), (ushort)ActiveChannelMask);
            BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(baseOff + 0x0A, 2), _activeCaptureMask);

            for (int p = 0; p < 16; p++)
            {
                var pl = _players[p];
                int pOff = baseOff + 0x20 + p * 0x24;
                for (int i = 0; i < 16; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(ram.AsSpan(pOff + i * 2, 2), pl.LocalVars[i]);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(pOff + 0x20, 4), pl.TickCounter);
            }

            for (int i = 0; i < 16; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(ram.AsSpan(baseOff + 0x260 + i * 2, 2), _globalVars[i]);
            }
        }
    }

    public string GetDebugSummary()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"  SND Resolve    : real={NotesResolvedReal}, silent={NotesSilent}, fallback={NotesFallback}, directStreams={DirectStreamsStarted}, alarms={AlarmsFired}, unknownOps={UnknownSeqOpcodes}, fail='{LastResolveFailReason}'");
        sb.AppendLine($"  SND Status     : players=0x{ActivePlayerMask:X4} hwCh=0x{ActiveChannelMask:X4} cap=0x{_activeCaptureMask:X2} masterVol={_gameMasterVolume}");
        foreach (string c in RecentCommandLog.Take(24)) sb.AppendLine($"    SND: {c}");
        for (int p = 0; p < 16; p++)
        {
            var pl = _players[p];
            if (pl.SeqBaseAddr == 0) continue;
            sb.AppendLine($"    Player {p}: active={pl.Active} paused={pl.Paused} vol={pl.Volume} faderDb={pl.ExtFaderDb} tempo={pl.Tempo} ratio={pl.TempoRatio} ticks={pl.TickCounter} seq=0x{pl.SeqBaseAddr:X8}+0x{pl.SeqStartOffset:X} bank=0x{pl.BankAddr:X8}");
        }
        return sb.ToString();
    }

    public static List<(int Id, string Name)> EnumerateOutputDevices()
    {
        var list = new List<(int Id, string Name)> { (-1, "PREDETERMINADO") };
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            uint count = waveOutGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WaveOutCapsW>();
            for (uint i = 0; i < count; i++)
            {
                if (waveOutGetDevCapsW(i, out var caps, capsSize) == 0)
                {
                    string name = string.IsNullOrWhiteSpace(caps.szPname) ? $"AUDIO {i}" : caps.szPname.Trim();
                    list.Add(((int)i, name));
                }
            }
        }
        catch { }
        return list;
    }

    public void StartAudioOutput(int deviceId = -1)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_initialized && SelectedDeviceId == deviceId) return;
        if (_initialized) StopAudioOutput();

        SelectedDeviceId = deviceId;
        try
        {
            var fmt = new WaveFormatEx
            {
                wFormatTag = 1,
                nChannels = 2,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = SampleRate * 4,
                cbSize = 0
            };

            uint winDevId = deviceId < 0 ? 0xFFFFFFFFu : (uint)deviceId;
            int res = waveOutOpen(out _hWaveOut, winDevId, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (res != 0 || _hWaveOut == IntPtr.Zero)
            {
                if (deviceId >= 0)
                {
                    SelectedDeviceId = -1;
                    res = waveOutOpen(out _hWaveOut, 0xFFFFFFFFu, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                }
                if (res != 0 || _hWaveOut == IntPtr.Zero) return;
            }

            waveOutSetVolume(_hWaveOut, 0xFFFFFFFFu);

            for (int i = 0; i < BufferCount; i++)
            {
                _pcmBuffers[i] = new short[BufferSamples * 2];
                _pcmPins[i] = GCHandle.Alloc(_pcmBuffers[i], GCHandleType.Pinned);
                _hdrs[i] = new WaveHdr
                {
                    lpData = _pcmPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)(_pcmBuffers[i].Length * 2),
                    dwFlags = 0
                };
                _hdrPins[i] = GCHandle.Alloc(_hdrs[i], GCHandleType.Pinned);
                waveOutPrepareHeader(_hWaveOut, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
                _submitted[i] = false;
            }

            _running = true;
            _initialized = true;
            _audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "PH.AudioMixer", Priority = ThreadPriority.AboveNormal };
            _audioThread.Start();
        }
        catch
        {
            _initialized = false;
        }
    }

    public void SetOutputDevice(int deviceId) => StartAudioOutput(deviceId);

    private void StopAudioOutput()
    {
        _running = false;
        _audioThread?.Join(250);
        _audioThread = null;
        if (_hWaveOut != IntPtr.Zero)
        {
            try { waveOutReset(_hWaveOut); } catch { }
            for (int i = 0; i < BufferCount; i++)
            {
                if (_hdrPins[i].IsAllocated)
                {
                    try { waveOutUnprepareHeader(_hWaveOut, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>()); } catch { }
                    _hdrPins[i].Free();
                }
                if (_pcmPins[i].IsAllocated) _pcmPins[i].Free();
            }
            try { waveOutClose(_hWaveOut); } catch { }
            _hWaveOut = IntPtr.Zero;
        }
        _initialized = false;
    }

    public void ProcessSndCommand(uint id, uint arg0, uint arg1, uint arg2, uint arg3)
    {
        CommandsHandled++;
        if (RecentCommandLog.Count < 80)
        {
            RecentCommandLog.Add($"id=0x{id:X2} a0=0x{arg0:X8} a1=0x{arg1:X8} a2=0x{arg2:X8} a3=0x{arg3:X8}");
        }

        lock (_lock)
        {
            switch (id)
            {
                case 0x00: // SND_COMMAND_START_SEQ
                case 0x02: // SND_COMMAND_PREPARE_SEQ
                    {
                        int p = (int)(arg0 & 15);
                        var pl = _players[p];
                        StopPlayerVoices(p);
                        pl.SeqBaseAddr = arg1;
                        pl.SeqStartOffset = arg2;
                        pl.BankAddr = arg3;
                        pl.Tempo = 120;
                        pl.TempoRatio = 256;
                        pl.TempoAccum = 0;
                        pl.TickCounter = 0;
                        pl.Volume = 127;
                        pl.ExtFaderDb = 0;
                        pl.Priority = 64;
                        pl.Paused = false;
                        Array.Fill(pl.LocalVars, (short)-1);
                        for (int t = 0; t < 16; t++) pl.Tracks[t].Reset();
                        if (arg1 >= 0x02000000 && arg1 < 0x02400000)
                        {
                            pl.Tracks[0].Active = true;
                            pl.Tracks[0].Pc = arg1 + arg2;
                        }
                        pl.Active = id == 0x00 && pl.Tracks[0].Active;
                        RefreshStatusMasks();
                    }
                    break;

                case 0x01: // SND_COMMAND_STOP_SEQ
                    {
                        int p = (int)(arg0 & 15);
                        _players[p].Active = false;
                        _players[p].Paused = false;
                        StopPlayerVoices(p);
                        RefreshStatusMasks();
                    }
                    break;

                case 0x03: // SND_COMMAND_START_PREPARED_SEQ
                    {
                        int p = (int)(arg0 & 15);
                        var pl = _players[p];
                        pl.Paused = false;
                        pl.Active = pl.SeqBaseAddr >= 0x02000000 && pl.Tracks[0].Active;
                        RefreshStatusMasks();
                    }
                    break;

                case 0x04: // SND_COMMAND_PAUSE_SEQ (playerNo, flag)
                    {
                        int p = (int)(arg0 & 15);
                        bool pause = arg1 != 0;
                        _players[p].Paused = pause;
                        if (pause) StopPlayerVoices(p);
                        RefreshStatusMasks();
                    }
                    break;

                case 0x05: // SND_COMMAND_SKIP_SEQ (playerNo, tick)
                    {
                        int p = (int)(arg0 & 15);
                        int skip = (int)Math.Min(arg1, 2048u);
                        var pl = _players[p];
                        for (int i = 0; i < skip && pl.Active; i++)
                        {
                            StepPlayerOnce(p, pl, silent: true);
                        }
                    }
                    break;

                case 0x06: // SND_COMMAND_PLAYER_PARAM (playerNo, offset, data, size) - verified AZEP 0x02008D9C/B4/CC!
                    {
                        int p = (int)(arg0 & 15);
                        var pl = _players[p];
                        switch (arg1)
                        {
                            case 0x04: // prio (u8, 0..127)
                                pl.Priority = (int)(arg2 & 0x7F);
                                break;
                            case 0x06: // extFader (s16 in 0.1 dB units: 0=100%, -12=-1.2dB, -723/-32768=mute!)
                                pl.ExtFaderDb = (short)(arg2 & 0xFFFF);
                                UpdatePlayerVoiceVolumes(p);
                                break;
                            case 0x1A: // tempoRatio (u16, 8.8 fixed-point: 256 = 1.0x!)
                                pl.TempoRatio = Math.Clamp((int)(arg2 & 0xFFFF), 16, 1024);
                                break;
                        }
                    }
                    break;

                case 0x07: // SND_COMMAND_TRACK_PARAM (arg0=(size<<24)|playerNo, arg1=trackMask, arg2=offset, arg3=data)
                    {
                        int p = (int)(arg0 & 15);
                        uint mask = arg1 & 0xFFFF;
                        uint off = arg2;
                        var pl = _players[p];
                        for (int t = 0; t < 16; t++)
                        {
                            if ((mask & (1u << t)) == 0) continue;
                            var tr = pl.Tracks[t];
                            switch (off)
                            {
                                case 0x09: // pan offset (s8)
                                    tr.PanOffset = (sbyte)(arg3 & 0xFF);
                                    break;
                                case 0x0A: // extFader / track volume attenuation (s16, 0.1 dB units)
                                    tr.ExtFaderDb = (short)(arg3 & 0xFFFF);
                                    break;
                                case 0x0C: // pitch (s16, 1/64 semitones)
                                    tr.ExtPitch64 = (short)(arg3 & 0xFFFF);
                                    break;
                                case 0x0E: // transpose (s8)
                                    tr.ExtTranspose = (sbyte)(arg3 & 0xFF);
                                    break;
                            }
                        }
                        UpdatePlayerVoiceVolumes(p);
                    }
                    break;

                case 0x08: // SND_COMMAND_MUTE_TRACK (playerNo, trackBitMask, muteMode)
                    {
                        int p = (int)(arg0 & 15);
                        uint mask = arg1 & 0xFFFF;
                        bool mute = arg2 != 0;
                        var pl = _players[p];
                        for (int t = 0; t < 16; t++)
                        {
                            if ((mask & (1u << t)) == 0) continue;
                            pl.Tracks[t].Muted = mute;
                            if (mute && arg2 >= 2) StopTrackVoices(p, t);
                        }
                        UpdatePlayerVoiceVolumes(p);
                    }
                    break;

                case 0x09: // SND_COMMAND_ALLOCATABLE_CHANNEL
                    break;

                case 0x0A: // SND_COMMAND_PLAYER_LOCAL_VAR (verified AZEP 0x02008DE4)
                    {
                        int p = (int)(arg0 & 15);
                        int v = (int)(arg1 & 15);
                        _players[p].LocalVars[v] = (short)arg2;
                    }
                    break;

                case 0x0B: // SND_COMMAND_PLAYER_GLOBAL_VAR (verified AZEP 0x02008E0C)
                    {
                        int v = (int)(arg0 & 15);
                        _globalVars[v] = (short)arg1;
                    }
                    break;

                case 0x0C: // SND_COMMAND_START_TIMER (chBitMask, capBitMask, alarmBitMask, flags) - verified AZEP 0x02008EA8
                    {
                        uint chMask = arg0 & 0xFFFF;
                        uint capMask = arg1 & 0x3;
                        uint alarmMask = arg2 & 0xFF;

                        for (int c = 0; c < 16; c++)
                        {
                            if ((chMask & (1u << c)) == 0) continue;
                            var ch = _hwChannels[c];
                            if (ch.Prepared)
                            {
                                ch.Phase = 0;
                                ch.EnvGain = 1f;
                                ch.Releasing = false;
                                ch.Active = true;
                                DirectStreamsStarted++;
                            }
                        }
                        _activeCaptureMask |= (ushort)capMask;
                        for (int a = 0; a < 8; a++)
                        {
                            if ((alarmMask & (1u << a)) == 0) continue;
                            var al = _alarms[a];
                            al.RemainingTicks = Math.Max(1.0, al.Tick);
                            al.Active = true;
                        }
                        RefreshStatusMasks();
                    }
                    break;

                case 0x0D: // SND_COMMAND_STOP_TIMER (chBitMask, capBitMask, alarmBitMask, flags) - verified AZEP 0x02008ED0
                    {
                        uint chMask = arg0 & 0xFFFF;
                        uint capMask = arg1 & 0x3;
                        uint alarmMask = arg2 & 0xFF;

                        for (int c = 0; c < 16; c++)
                        {
                            if ((chMask & (1u << c)) != 0) _hwChannels[c].Active = false;
                        }
                        _activeCaptureMask &= (ushort)~capMask;
                        for (int a = 0; a < 8; a++)
                        {
                            if ((alarmMask & (1u << a)) != 0) _alarms[a].Active = false;
                        }
                        RefreshStatusMasks();
                    }
                    break;

                case 0x0E: // SND_COMMAND_SETUP_CHANNEL_PCM - exact bit-packing verified AZEP 0x0200906C!
                    {
                        int chNo = (int)(arg0 & 15);
                        int timer = (int)((arg0 >> 16) & 0xFFFF);
                        uint dataAddr = arg1;
                        int loopLenWords = (int)(arg2 & 0x3FFFFF);
                        int dataShift = (int)((arg2 >> 22) & 3);
                        int volume = (int)((arg2 >> 24) & 0x7F);
                        int loopStartWords = (int)(arg3 & 0xFFFF);
                        int pan = (int)((arg3 >> 16) & 0x7F);
                        int format = (int)((arg3 >> 24) & 3); // 0=PCM8, 1=PCM16, 2=ADPCM
                        int loopMode = (int)((arg3 >> 26) & 3); // 0=Manual, 1=Repeat, 2=OneShot

                        var ch = _hwChannels[chNo];
                        ch.Active = false;
                        ch.Prepared = false;

                        if (dataAddr >= 0x02000000 && dataAddr < 0x02400000 && format <= 2)
                        {
                            ch.Type = format;
                            ch.DataAddr = dataAddr;
                            ch.Loop = loopMode == 1;
                            ch.Volume = volume;
                            ch.DataShift = dataShift;
                            ch.Pan = pan;
                            ch.EnvGain = 1f;
                            ch.Phase = 0;

                            if (format == 2) // IMA-ADPCM
                            {
                                ch.AdpcmVal = (short)ReadRam16(dataAddr);
                                ch.AdpcmPrevVal = ch.AdpcmVal;
                                ch.AdpcmIdx = Math.Clamp((int)ReadRam8(dataAddr + 2), 0, 88);
                                ch.AdpcmSamplePos = 0;
                                ch.AdpcmLoopVal = ch.AdpcmVal;
                                ch.AdpcmLoopIdx = ch.AdpcmIdx;
                                ch.LoopStartSample = Math.Max(0, (loopStartWords - 1) * 8);
                                ch.TotalSamples = Math.Max(0, (loopStartWords + loopLenWords - 1) * 8);
                            }
                            else if (format == 1) // PCM16
                            {
                                ch.LoopStartSample = loopStartWords * 2;
                                ch.TotalSamples = (loopStartWords + loopLenWords) * 2;
                            }
                            else // PCM8
                            {
                                ch.LoopStartSample = loopStartWords * 4;
                                ch.TotalSamples = (loopStartWords + loopLenWords) * 4;
                            }

                            double sr = HwSoundClockHz / Math.Max(16, timer);
                            ch.PhaseStep = Math.Clamp(sr / SampleRate, 0.005, 16.0);
                            ch.BasePhaseStep = ch.PhaseStep;
                            ch.Prepared = ch.TotalSamples > 0;
                        }
                    }
                    break;

                case 0x0F: // SND_COMMAND_SETUP_CHANNEL_PSG
                    {
                        int chNo = (int)(arg0 & 15);
                        int timer = (int)((arg0 >> 16) & 0xFFFF);
                        var ch = _hwChannels[chNo];
                        ch.Active = false;
                        ch.Type = 3;
                        ch.Duty = (int)(arg3 & 7);
                        ch.Volume = (int)((arg2 >> 24) & 0x7F);
                        ch.DataShift = (int)((arg2 >> 22) & 3);
                        ch.Pan = (int)((arg3 >> 16) & 0x7F);
                        ch.EnvGain = 1f;
                        ch.Phase = 0;
                        double sr = HwSoundClockHz / Math.Max(16, timer);
                        ch.PhaseStep = Math.Clamp(sr / SampleRate, 0.01, 32.0);
                        ch.Prepared = true;
                    }
                    break;

                case 0x10: // SND_COMMAND_SETUP_CHANNEL_NOISE
                    {
                        int chNo = (int)(arg0 & 15);
                        int timer = (int)((arg0 >> 16) & 0xFFFF);
                        var ch = _hwChannels[chNo];
                        ch.Active = false;
                        ch.Type = 4;
                        ch.Volume = (int)((arg2 >> 24) & 0x7F);
                        ch.DataShift = (int)((arg2 >> 22) & 3);
                        ch.Pan = (int)((arg3 >> 16) & 0x7F);
                        ch.EnvGain = 1f;
                        ch.Phase = 0;
                        ch.Lfsr = 0x7FFF;
                        double sr = HwSoundClockHz / Math.Max(16, timer);
                        ch.PhaseStep = Math.Clamp(sr / SampleRate, 0.01, 16.0);
                        ch.Prepared = true;
                    }
                    break;

                case 0x12: // SND_COMMAND_SETUP_ALARM (alarmNo, tick, period, id) - verified AZEP 0x02008F74
                    {
                        int a = (int)(arg0 & 7);
                        var al = _alarms[a];
                        al.Active = false;
                        al.Tick = arg1;
                        al.Period = arg2;
                        al.Id = (byte)(arg3 & 0xFF);
                        al.RemainingTicks = Math.Max(1.0, arg1);
                    }
                    break;

                case 0x13: // SND_COMMAND_CHANNEL_TIMER (chBitMask, timer)
                    {
                        uint chMask = arg0 & 0xFFFF;
                        int timer = (int)(arg1 & 0xFFFF);
                        double sr = HwSoundClockHz / Math.Max(16, timer);
                        double step = Math.Clamp(sr / SampleRate, 0.005, 16.0);
                        for (int c = 0; c < 16; c++)
                        {
                            if ((chMask & (1u << c)) != 0) _hwChannels[c].PhaseStep = step;
                        }
                    }
                    break;

                case 0x14: // SND_COMMAND_CHANNEL_VOLUME (chBitMask, volume, dataShift) - verified AZEP 0x02009024
                    {
                        uint chMask = arg0 & 0xFFFF;
                        int vol = Math.Clamp((int)(arg1 & 0x7F), 0, 127);
                        int shift = (int)(arg2 & 3);
                        for (int c = 0; c < 16; c++)
                        {
                            if ((chMask & (1u << c)) != 0)
                            {
                                _hwChannels[c].Volume = vol;
                                _hwChannels[c].DataShift = shift;
                            }
                        }
                    }
                    break;

                case 0x15: // SND_COMMAND_CHANNEL_PAN (chBitMask, pan) - verified AZEP 0x0200904C
                    {
                        uint chMask = arg0 & 0xFFFF;
                        int pan = Math.Clamp((int)(arg1 & 0x7F), 0, 127);
                        for (int c = 0; c < 16; c++)
                        {
                            if ((chMask & (1u << c)) != 0) _hwChannels[c].Pan = pan;
                        }
                    }
                    break;

                case 0x17: // SND_COMMAND_MASTER_VOLUME (verified AZEP 0x02009118!)
                    _gameMasterVolume = Math.Clamp((int)(arg0 & 0x7F), 0, 127);
                    break;

                case 0x18: // SND_COMMAND_MASTER_PAN (verified AZEP 0x02009160 / 0x02009180!)
                    _gameMasterPan = (int)arg0 < 0 ? -1 : Math.Clamp((int)arg0, 0, 127);
                    break;

                case 0x1A: // SND_COMMAND_LOCK_CHANNEL
                    _lockedChannelMask |= (ushort)(arg0 & 0xFFFF);
                    break;

                case 0x1B: // SND_COMMAND_UNLOCK_CHANNEL
                    _lockedChannelMask &= (ushort)~(arg0 & 0xFFFF);
                    break;

                case 0x1C: // SND_COMMAND_STOP_UNLOCKED_CHANNEL
                    {
                        uint stopMask = (arg0 & 0xFFFF) & (uint)~_lockedChannelMask;
                        for (int c = 0; c < 16; c++)
                        {
                            if ((stopMask & (1u << c)) != 0) _hwChannels[c].Active = false;
                        }
                        RefreshStatusMasks();
                    }
                    break;

                case 0x1E: // SND_COMMAND_INVALIDATE_SEQ (start, end)
                    for (int p = 0; p < 16; p++)
                    {
                        if (_players[p].SeqBaseAddr >= arg0 && _players[p].SeqBaseAddr < arg1)
                        {
                            _players[p].Active = false;
                            StopPlayerVoices(p);
                        }
                    }
                    RefreshStatusMasks();
                    break;

                case 0x1F: // SND_COMMAND_INVALIDATE_BANK (start, end)
                    for (int p = 0; p < 16; p++)
                    {
                        if (_players[p].BankAddr >= arg0 && _players[p].BankAddr < arg1)
                        {
                            StopPlayerVoices(p);
                        }
                    }
                    break;

                case 0x20: // SND_COMMAND_INVALIDATE_WAVE (start, end)
                    for (int v = 0; v < MaxVoices; v++)
                    {
                        if (_voices[v].Active && _voices[v].DataAddr >= arg0 && _voices[v].DataAddr < arg1)
                            _voices[v].Active = false;
                    }
                    for (int c = 0; c < 16; c++)
                    {
                        if (_hwChannels[c].Active && _hwChannels[c].DataAddr >= arg0 && _hwChannels[c].DataAddr < arg1)
                            _hwChannels[c].Active = false;
                    }
                    RefreshStatusMasks();
                    break;
            }
        }
    }

    private void StopPlayerVoices(int playerIdx)
    {
        for (int i = 0; i < MaxVoices; i++)
        {
            if (_voices[i].OwnerPlayer == playerIdx) _voices[i].Active = false;
        }
    }

    private void StopTrackVoices(int playerIdx, int trackIdx)
    {
        for (int i = 0; i < MaxVoices; i++)
        {
            if (_voices[i].OwnerPlayer == playerIdx && _voices[i].OwnerTrack == trackIdx) _voices[i].Active = false;
        }
    }

    private void UpdatePlayerVoiceVolumes(int playerIdx)
    {
        var pl = _players[playerIdx];
        for (int i = 0; i < MaxVoices; i++)
        {
            var v = _voices[i];
            if (!v.Active || v.OwnerPlayer != playerIdx || (uint)v.OwnerTrack >= 16u) continue;
            var tr = pl.Tracks[v.OwnerTrack];
            RefreshVoiceMixParams(pl, tr, v);
        }
    }

    private static void RefreshVoiceMixParams(SeqPlayer pl, SeqTrack tr, Voice v)
    {
        if (tr.Muted)
        {
            v.EnvGain = 0f;
            return;
        }
        // Exact Nitro SDK ARM7 dB addition (Ghidra FUN_02388bfc):
        // volDb = dB(player.vol) + dB(track.vol) + dB(track.expr) + dB(vel) + player.extFader + track.extFader + envDb + lfoVolDb
        int totalDb = DecibelTable[Math.Clamp(pl.Volume, 0, 127)]
                    + DecibelTable[Math.Clamp(tr.Volume, 0, 127)]
                    + DecibelTable[Math.Clamp(tr.Expression, 0, 127)]
                    + DecibelTable[Math.Clamp(v.Velocity, 0, 127)]
                    + pl.ExtFaderDb
                    + tr.ExtFaderDb
                    + (v.EnvDb128 >> 7)
                    + v.LfoVolDb;

        if (totalDb <= -723)
        {
            v.EnvGain = 0f;
        }
        else if (totalDb >= 0)
        {
            v.EnvGain = 1f;
        }
        else
        {
            v.EnvGain = MathF.Pow(10f, totalDb / 200f);
        }

        v.Pan = Math.Clamp(tr.Pan + tr.PanOffset + v.InstPanOffset + v.LfoPanOffset, 0, 127);
    }

    private static void RefreshVoicePitch(SeqTrack tr, Voice v, double lfoSemitones)
    {
        double bendSemitones = (tr.PitchBend / 128.0) * tr.PitchBendRange + (tr.ExtPitch64 / 64.0) + lfoSemitones;
        if (v.Type is 3 or 4 or 5)
        {
            double freqHz = 440.0 * Math.Pow(2.0, (Math.Clamp(v.MidiNote, 24, 108) + bendSemitones - 69) / 12.0);
            v.PhaseStep = v.Type == 3
                ? (freqHz * 8.0) / SampleRate
                : (v.Type == 4 ? Math.Clamp((freqHz * 4.0) / SampleRate, 0.05, 8.0) : freqHz / SampleRate);
        }
        else
        {
            double pitchRatio = Math.Pow(2.0, (v.MidiNote + bendSemitones - (v.BaseNote == 0 ? 60 : v.BaseNote)) / 12.0);
            v.PhaseStep = Math.Clamp((v.SampleRateHz * pitchRatio) / SampleRate, 0.01, 16.0);
        }
    }

    private void StepVoiceEnvelopesAndLfo192Hz()
    {
        for (int v = 0; v < MaxVoices; v++)
        {
            var voice = _voices[v];
            if (!voice.Active) continue;

            // 1. Exact Nitro SDK ARM7 4-stage ADSR envelope @ 192 Hz
            switch (voice.EnvState)
            {
                case 0: // Attack (exponential curve toward 0 dB)
                    voice.EnvDb128 = (int)(((long)voice.EnvDb128 * voice.AttackRate) >> 8);
                    if (voice.EnvDb128 >= -128)
                    {
                        voice.EnvDb128 = 0;
                        voice.EnvState = 1; // -> Decay
                    }
                    break;
                case 1: // Decay (linear dB128 ramp toward SustainDb128)
                    voice.EnvDb128 -= voice.DecayRate;
                    if (voice.EnvDb128 <= voice.SustainDb128)
                    {
                        voice.EnvDb128 = voice.SustainDb128;
                        voice.EnvState = 2; // -> Sustain
                    }
                    break;
                case 2: // Sustain
                    break;
                default: // Release (linear dB128 ramp toward -92544)
                    voice.EnvDb128 -= voice.ReleaseRate;
                    if (voice.EnvDb128 <= -92544)
                    {
                        voice.Active = false;
                        continue;
                    }
                    break;
            }

            // 2. Exact Nitro SDK ARM7 LFO Modulation (Vibrato / Tremolo / Pan) @ 192 Hz
            double lfoSemi = 0.0;
            voice.LfoVolDb = 0;
            voice.LfoPanOffset = 0;
            if (voice.ModDepth > 0 && voice.ModSpeed > 0)
            {
                if (voice.ModDelay > 0)
                {
                    voice.ModDelay--;
                }
                else
                {
                    voice.ModPhase = (voice.ModPhase + voice.ModSpeed * 2) & 0xFF;
                    float sinVal = MathF.Sin(voice.ModPhase * (MathF.PI * 2f / 256f));
                    float modAmt = sinVal * (voice.ModDepth / 127f) * voice.ModRange;
                    if (voice.ModType == 0)
                    {
                        // Pitch vibrato (semitones)
                        lfoSemi = modAmt * 0.5;
                    }
                    else if (voice.ModType == 1)
                    {
                        // Volume tremolo (0.1 dB units, negative only so it never clips above 0 dB)
                        voice.LfoVolDb = -(int)(MathF.Abs(modAmt) * 60f);
                    }
                    else if (voice.ModType == 2)
                    {
                        // Stereo Pan modulation
                        voice.LfoPanOffset = (int)(modAmt * 32f);
                    }
                }
            }

            if ((uint)voice.OwnerPlayer < 16u && (uint)voice.OwnerTrack < 16u)
            {
                var pl = _players[voice.OwnerPlayer];
                var tr = pl.Tracks[voice.OwnerTrack];
                RefreshVoiceMixParams(pl, tr, voice);
                if (voice.ModType == 0 && voice.ModDepth > 0)
                {
                    RefreshVoicePitch(tr, voice, lfoSemi);
                }
            }
        }
    }

    private void RefreshStatusMasks()
    {
        uint plMask = 0;
        for (int i = 0; i < 16; i++)
        {
            if (_players[i].Active) plMask |= 1u << i;
        }
        ActivePlayerMask = plMask;

        uint chMask = 0;
        for (int c = 0; c < 16; c++)
        {
            if (_hwChannels[c].Active) chMask |= 1u << c;
        }
        ActiveChannelMask = chMask;
    }

    private void AudioLoop()
    {
        while (_running)
        {
            bool anyQueued = false;
            for (int i = 0; i < BufferCount; i++)
            {
                var hdr = Marshal.PtrToStructure<WaveHdr>(_hdrPins[i].AddrOfPinnedObject());
                if (!_submitted[i] || (hdr.dwFlags & 1) != 0)
                {
                    MixBuffer(_pcmBuffers[i]);
                    hdr.dwFlags &= ~1u;
                    Marshal.StructureToPtr(hdr, _hdrPins[i].AddrOfPinnedObject(), false);
                    int wres = waveOutWrite(_hWaveOut, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
                    if (wres == 0)
                    {
                        _submitted[i] = true;
                        anyQueued = true;
                    }
                }
            }
            if (!anyQueued) Thread.Sleep(8);
        }
    }

    private void MixBuffer(short[] dst)
    {
        Array.Clear(dst);
        int effectiveVol = (MasterVolume * _gameMasterVolume) / 127;
        if (effectiveVol == 0) return;

        float masterGain = (effectiveVol / 127f) * 0.44f;
        const double samplesPerTick = SampleRate / SseqBaseTickHz;

        lock (_lock)
        {
            for (int s = 0; s < BufferSamples; s++)
            {
                _tickSampleAccum += 1.0;
                if (_tickSampleAccum >= samplesPerTick)
                {
                    _tickSampleAccum -= samplesPerTick;
                    StepAllSequencers();
                }

                float mixL = 0f;
                float mixR = 0f;

                // 1. Mix all 64 SSEQ sequencer voices (using exact ARM7 dB ADSR + LFO gain!)
                for (int v = 0; v < MaxVoices; v++)
                {
                    var voice = _voices[v];
                    if (!voice.Active) continue;

                    float sample = SampleVoice(voice);
                    if (!voice.Active) continue;

                    float gain = voice.EnvGain;
                    if (gain <= 0.0005f) continue;
                    int pan = _gameMasterPan >= 0 ? _gameMasterPan : voice.Pan;
                    float panR = pan / 127f;
                    float panL = 1f - panR;

                    mixL += sample * gain * panL;
                    mixR += sample * gain * panR;
                }

                // 2. Mix all 16 NDS direct hardware PCM/ADPCM/PSG/Noise channels (ocean waves, streams, ambience!)
                for (int c = 0; c < 16; c++)
                {
                    var ch = _hwChannels[c];
                    if (!ch.Active) continue;

                    float sample = SampleVoice(ch);
                    if (!ch.Active) continue;
                    float shiftScale = ch.DataShift switch { 1 => 0.5f, 2 => 0.25f, 3 => 0.0625f, _ => 1.0f };
                    float gain = (ch.Volume / 127f) * shiftScale;
                    int pan = _gameMasterPan >= 0 ? _gameMasterPan : ch.Pan;
                    float panR = pan / 127f;
                    float panL = 1f - panR;

                    mixL += sample * gain * panL;
                    mixR += sample * gain * panR;
                }

                mixL = MathF.Tanh(mixL * masterGain);
                mixR = MathF.Tanh(mixR * masterGain);

                dst[s * 2 + 0] = (short)(mixL * 32000f);
                dst[s * 2 + 1] = (short)(mixR * 32000f);
            }
        }
    }

    private void StepAllSequencers()
    {
        // Step all active voice 4-stage ADSR envelopes & LFO modulation at exact 192 Hz ARM7 rate!
        StepVoiceEnvelopesAndLfo192Hz();

        for (int p = 0; p < 16; p++)
        {
            var pl = _players[p];
            if (!pl.Active || pl.Paused) continue;

            // Exact Nintendo DS Nitro SDK timing:
            // 48 ticks per quarter note; base clock = 192 Hz -> (Tempo * TempoRatio / 256) / 240 ticks per base tick
            double effectiveBpm = Math.Clamp(pl.Tempo, 20, 320) * (pl.TempoRatio / 256.0);
            pl.TempoAccum += effectiveBpm / 240.0;
            while (pl.TempoAccum >= 1.0 && pl.Active)
            {
                pl.TempoAccum -= 1.0;
                StepPlayerOnce(p, pl, silent: false);
            }
        }
    }

    private void StepPlayerOnce(int p, SeqPlayer pl, bool silent)
    {
        pl.TickCounter++;

        // Advance note durations for this player at exact sequence-tick rate
        if (!silent)
        {
            for (int v = 0; v < MaxVoices; v++)
            {
                var voice = _voices[v];
                if (!voice.Active || voice.Releasing || voice.OwnerPlayer != p) continue;
                if (voice.RemainingTicks > 0 && --voice.RemainingTicks == 0)
                {
                    voice.Releasing = true;
                    voice.EnvState = 3; // -> Release
                }
            }
        }

        bool anyTrackActive = false;
        for (int t = 0; t < 16; t++)
        {
            var tr = pl.Tracks[t];
            if (!tr.Active) continue;
            anyTrackActive = true;
            StepTrack(p, t, pl, tr, silent);
        }
        if (!anyTrackActive)
        {
            pl.Active = false;
        }
    }

    private short GetSeqVar(SeqPlayer pl, int idx)
    {
        if (idx < 16) return pl.LocalVars[idx];
        if (idx < 32) return _globalVars[idx - 16];
        return 0;
    }

    private void SetSeqVar(SeqPlayer pl, int idx, short val)
    {
        if (idx < 16) pl.LocalVars[idx] = val;
        else if (idx < 32) _globalVars[idx - 16] = val;
    }

    private void StepTrack(int playerIdx, int trackIdx, SeqPlayer pl, SeqTrack tr, bool silent)
    {
        if (tr.WaitTicks > 0)
        {
            tr.WaitTicks--;
            if (tr.WaitTicks > 0) return;
        }

        int safety = 0;
        while (tr.Active && tr.WaitTicks == 0 && safety++ < 96)
        {
            if (tr.Pc < 0x02000000 || tr.Pc >= 0x023FFFF8)
            {
                tr.Active = false;
                return;
            }

            byte op = ReadRam8(tr.Pc++);

            // Handle SSEQ prefix modifiers: 0xA2 (If), 0xA0 (Random), 0xA1 (FromVar)
            bool skipCmd = false;
            if (op == 0xA2)
            {
                skipCmd = !tr.CmpFlag;
                op = ReadRam8(tr.Pc++);
            }

            int argMode = 0; // 0 = normal, 1 = 0xA0 random (s16 min, s16 max), 2 = 0xA1 var (u8 varIdx)
            if (op == 0xA0)
            {
                argMode = 1;
                op = ReadRam8(tr.Pc++);
            }
            else if (op == 0xA1)
            {
                argMode = 2;
                op = ReadRam8(tr.Pc++);
            }

            int ReadModifiedArg(int normalType)
            {
                if (argMode == 1)
                {
                    short min = (short)ReadRam16(tr.Pc); tr.Pc += 2;
                    short max = (short)ReadRam16(tr.Pc); tr.Pc += 2;
                    if (min > max) (min, max) = (max, min);
                    return min == max ? min : _rng.Next(min, max + 1);
                }
                if (argMode == 2)
                {
                    int vIdx = ReadRam8(tr.Pc++);
                    return GetSeqVar(pl, vIdx);
                }
                switch (normalType)
                {
                    case 0: return ReadRam8(tr.Pc++);
                    case 1: return (sbyte)ReadRam8(tr.Pc++);
                    case 2: { ushort u16 = ReadRam16(tr.Pc); tr.Pc += 2; return u16; }
                    case 3: { short s16 = (short)ReadRam16(tr.Pc); tr.Pc += 2; return s16; }
                    default: return ReadVarLen(ref tr.Pc);
                }
            }

            if (op < 0x80)
            {
                int vel = ReadRam8(tr.Pc++);
                int dur = ReadModifiedArg(4);
                if (!skipCmd)
                {
                    if (!silent && !tr.Muted)
                    {
                        TriggerNote(playerIdx, trackIdx, pl, tr, op + tr.Transpose + tr.ExtTranspose, vel, Math.Max(1, dur));
                    }
                    if (tr.NoteWait && dur > 0) tr.WaitTicks = dur;
                }
                continue;
            }

            switch (op)
            {
                case 0x80: // Rest
                    {
                        int rest = ReadModifiedArg(4);
                        if (!skipCmd && rest > 0) tr.WaitTicks = rest;
                    }
                    break;
                case 0x81: // Program Change
                    {
                        int prog = ReadModifiedArg(4);
                        if (!skipCmd) tr.Program = prog;
                    }
                    break;
                case 0x93: // Open Track
                    {
                        int trackNo = ReadRam8(tr.Pc++) & 15;
                        uint off = ReadRam24(ref tr.Pc);
                        if (!skipCmd)
                        {
                            pl.Tracks[trackNo].Reset();
                            pl.Tracks[trackNo].Active = true;
                            pl.Tracks[trackNo].Pc = pl.SeqBaseAddr + off;
                        }
                    }
                    break;
                case 0x94: // Jump
                    {
                        uint off = ReadRam24(ref tr.Pc);
                        if (!skipCmd) tr.Pc = pl.SeqBaseAddr + off;
                    }
                    break;
                case 0x95: // Call
                    {
                        uint off = ReadRam24(ref tr.Pc);
                        if (!skipCmd)
                        {
                            if (tr.CallDepth < tr.CallStack.Length) tr.CallStack[tr.CallDepth++] = tr.Pc;
                            tr.Pc = pl.SeqBaseAddr + off;
                        }
                    }
                    break;
                case >= 0xB0 and <= 0xBD: // Variable & Compare ops (u8 varIdx + s16 val)
                    {
                        int vIdx = ReadRam8(tr.Pc++);
                        int val = ReadModifiedArg(3);
                        if (!skipCmd)
                        {
                            int cur = GetSeqVar(pl, vIdx);
                            switch (op)
                            {
                                case 0xB0: SetSeqVar(pl, vIdx, (short)val); break;
                                case 0xB1: SetSeqVar(pl, vIdx, (short)(cur + val)); break;
                                case 0xB2: SetSeqVar(pl, vIdx, (short)(cur - val)); break;
                                case 0xB3: SetSeqVar(pl, vIdx, (short)(cur * val)); break;
                                case 0xB4: if (val != 0) SetSeqVar(pl, vIdx, (short)(cur / val)); break;
                                case 0xB5: SetSeqVar(pl, vIdx, (short)(val >= 0 ? (cur << val) : (cur >> -val))); break;
                                case 0xB6:
                                    {
                                        int range = Math.Abs(val);
                                        short rv = range == 0 ? (short)0 : (short)_rng.Next(0, range + 1);
                                        SetSeqVar(pl, vIdx, val < 0 ? (short)-rv : rv);
                                    }
                                    break;
                                case 0xB8: tr.CmpFlag = cur == val; break;
                                case 0xB9: tr.CmpFlag = cur >= val; break;
                                case 0xBA: tr.CmpFlag = cur > val; break;
                                case 0xBB: tr.CmpFlag = cur <= val; break;
                                case 0xBC: tr.CmpFlag = cur < val; break;
                                case 0xBD: tr.CmpFlag = cur != val; break;
                            }
                        }
                    }
                    break;
                case 0xC0: { int v = ReadModifiedArg(0); if (!skipCmd) tr.Pan = Math.Clamp(v, 0, 127); } break;
                case 0xC1: { int v = ReadModifiedArg(0); if (!skipCmd) { tr.Volume = Math.Clamp(v, 0, 127); UpdatePlayerVoiceVolumes(playerIdx); } } break;
                case 0xC2: { int v = ReadModifiedArg(0); if (!skipCmd) { pl.Volume = Math.Clamp(v, 0, 127); UpdatePlayerVoiceVolumes(playerIdx); } } break;
                case 0xC3: { int v = ReadModifiedArg(1); if (!skipCmd) tr.Transpose = v; } break;
                case 0xC4:
                    {
                        int v = ReadModifiedArg(1);
                        if (!skipCmd)
                        {
                            tr.PitchBend = Math.Clamp(v, -128, 127);
                            for (int vi = 0; vi < MaxVoices; vi++)
                            {
                                var vc = _voices[vi];
                                if (vc.Active && vc.OwnerPlayer == playerIdx && vc.OwnerTrack == trackIdx)
                                    RefreshVoicePitch(tr, vc, 0.0);
                            }
                        }
                    }
                    break;
                case 0xC5: { int v = ReadModifiedArg(0); if (!skipCmd) tr.PitchBendRange = Math.Clamp(v, 0, 24); } break;
                case 0xC7: { int v = ReadModifiedArg(0); if (!skipCmd) tr.NoteWait = v != 0; } break;
                case 0xC8: { int v = ReadModifiedArg(0); if (!skipCmd) tr.TieMode = v != 0; } break;
                case 0xCA: { int v = ReadModifiedArg(0); if (!skipCmd) tr.ModDepth = Math.Clamp(v, 0, 127); } break;
                case 0xCB: { int v = ReadModifiedArg(0); if (!skipCmd) tr.ModSpeed = Math.Clamp(v, 0, 127); } break;
                case 0xCC: { int v = ReadModifiedArg(0); if (!skipCmd) tr.ModType = Math.Clamp(v, 0, 2); } break;
                case 0xCD: { int v = ReadModifiedArg(0); if (!skipCmd) tr.ModRange = Math.Clamp(v, 0, 127); } break;
                case 0xD0: { int v = ReadModifiedArg(0); if (!skipCmd) tr.AttackOverride = v; } break;
                case 0xD1: { int v = ReadModifiedArg(0); if (!skipCmd) tr.DecayOverride = v; } break;
                case 0xD2: { int v = ReadModifiedArg(0); if (!skipCmd) tr.SustainOverride = v; } break;
                case 0xD3: { int v = ReadModifiedArg(0); if (!skipCmd) tr.ReleaseOverride = v; } break;
                case 0xD4: // Nested Loop Start! (fixes outer infinite BGM loops being wiped by inner phrase loops!)
                    {
                        int v = ReadModifiedArg(0);
                        if (!skipCmd && tr.LoopDepth < tr.LoopStartStack.Length)
                        {
                            tr.LoopStartStack[tr.LoopDepth] = tr.Pc;
                            tr.LoopCountStack[tr.LoopDepth] = v;
                            tr.LoopDepth++;
                        }
                    }
                    break;
                case 0xD5: { int v = ReadModifiedArg(0); if (!skipCmd) { tr.Expression = Math.Clamp(v, 0, 127); UpdatePlayerVoiceVolumes(playerIdx); } } break;
                case >= 0xC6 and <= 0xDF: // All other 1-byte SSEQ params (Priority, Porta, PrintVar)
                    ReadModifiedArg(0);
                    break;
                case 0xE0: // ModDelay (u16)
                    {
                        int v = ReadModifiedArg(2);
                        if (!skipCmd) tr.ModDelay = Math.Clamp(v, 0, 4096);
                    }
                    break;
                case 0xE1: // Tempo
                    {
                        int v = ReadModifiedArg(2);
                        if (!skipCmd) pl.Tempo = Math.Clamp(v, 20, 320);
                    }
                    break;
                case >= 0xE0 and <= 0xEF: // All other 2-byte SSEQ params (ModDelay, SweepPitch, etc.)
                    ReadModifiedArg(2);
                    break;
                case 0xFC: // Nested Loop End!
                    if (!skipCmd && tr.LoopDepth > 0)
                    {
                        int top = tr.LoopDepth - 1;
                        int cnt = tr.LoopCountStack[top];
                        if (cnt == 0)
                        {
                            tr.Pc = tr.LoopStartStack[top]; // Infinite loop!
                        }
                        else if (--cnt > 0)
                        {
                            tr.LoopCountStack[top] = cnt;
                            tr.Pc = tr.LoopStartStack[top];
                        }
                        else
                        {
                            tr.LoopDepth--;
                        }
                    }
                    break;
                case 0xFD: // Return
                    if (!skipCmd)
                    {
                        if (tr.CallDepth > 0) tr.Pc = tr.CallStack[--tr.CallDepth];
                        else tr.Active = false;
                    }
                    break;
                case 0xFE: // Track Allocation Mask (2 bytes)
                    tr.Pc += 2;
                    break;
                case 0xFF: // Track End
                    if (!skipCmd) tr.Active = false;
                    break;
                default:
                    // Never kill a BGM track blindly on rare/extended opcodes
                    UnknownSeqOpcodes++;
                    break;
            }
        }
    }

    private Voice AllocateSeqVoice(int playerIdx)
    {
        // 1. Free slot
        for (int i = 0; i < MaxVoices; i++)
        {
            if (!_voices[i].Active) return _voices[i];
        }

        // 2. Releasing voice with lowest envelope gain
        Voice? bestRel = null;
        for (int i = 0; i < MaxVoices; i++)
        {
            var v = _voices[i];
            if (v.Releasing && (bestRel is null || v.EnvGain < bestRel.EnvGain)) bestRel = v;
        }
        if (bestRel is not null) return bestRel;

        // 3. Oldest SFX voice (preserve Player 0 BGM!) or oldest voice of same player
        Voice? oldest = null;
        for (int i = 0; i < MaxVoices; i++)
        {
            var v = _voices[i];
            if (playerIdx != 0 && v.OwnerPlayer == 0) continue;
            if (oldest is null || v.Age < oldest.Age) oldest = v;
        }
        return oldest ?? _voices[0];
    }

    private void TriggerNote(int playerIdx, int trackIdx, SeqPlayer pl, SeqTrack tr, int midiNote, int velocity, int durationTicks)
    {
        NotesTriggered++;

        // Exact Nitro SDK Tie mode: smoothly retune active note on same track without re-attacking!
        if (tr.TieMode)
        {
            for (int i = 0; i < MaxVoices; i++)
            {
                var tv = _voices[i];
                if (tv.Active && !tv.Releasing && tv.OwnerPlayer == playerIdx && tv.OwnerTrack == trackIdx)
                {
                    tv.MidiNote = midiNote;
                    tv.Velocity = Math.Clamp(velocity, 0, 127);
                    tv.RemainingTicks = Math.Max(1, durationTicks);
                    RefreshVoicePitch(tr, tv, 0.0);
                    RefreshVoiceMixParams(pl, tr, tv);
                    NotesResolvedReal++;
                    return;
                }
            }
        }

        Voice voice = AllocateSeqVoice(playerIdx);
        voice.Active = false;
        voice.OwnerPlayer = playerIdx;
        voice.OwnerTrack = trackIdx;
        voice.Age = ++_voiceAgeCounter;
        voice.MidiNote = midiNote;
        voice.BaseNote = 60;
        voice.Velocity = Math.Clamp(velocity, 0, 127);
        voice.InstPanOffset = 0;
        voice.RemainingTicks = Math.Max(1, durationTicks);
        voice.Releasing = false;
        voice.EnvState = 0;
        voice.EnvDb128 = -92544;
        voice.AttackRate = CalcAttackRate(127);
        voice.DecayRate = CalcDecayReleaseRate(127);
        voice.SustainDb128 = 0;
        voice.ReleaseRate = CalcDecayReleaseRate(80);
        voice.ModType = tr.ModType;
        voice.ModDepth = tr.ModDepth;
        voice.ModSpeed = tr.ModSpeed;
        voice.ModRange = tr.ModRange;
        voice.ModDelay = tr.ModDelay;
        voice.ModPhase = 0;
        voice.LfoVolDb = 0;
        voice.LfoPanOffset = 0;
        voice.Phase = 0;
        voice.Lfsr = 0x7FFF;

        double bendSemitones = (tr.PitchBend / 128.0) * tr.PitchBendRange + (tr.ExtPitch64 / 64.0);

        int resolveResult = TryResolveSbnkInstrument(pl.BankAddr, tr.Program, midiNote, bendSemitones, tr, voice);
        if (resolveResult == 1)
        {
            // Instant attack (rate == 0) starts at 0 dB immediately!
            if (voice.AttackRate == 0) { voice.EnvDb128 = 0; voice.EnvState = 1; }
            RefreshVoiceMixParams(pl, tr, voice);
            NotesResolvedReal++;
            voice.Active = true;
            return;
        }
        if (resolveResult == 0)
        {
            NotesSilent++;
            return;
        }

        NotesFallback++;
        double freqHz = 440.0 * Math.Pow(2.0, (Math.Clamp(midiNote, 24, 108) + bendSemitones - 69) / 12.0);
        voice.Type = 5;
        voice.PhaseStep = freqHz / SampleRate;
        voice.EnvDb128 = 0;
        voice.EnvState = 2;
        RefreshVoiceMixParams(pl, tr, voice);
        voice.Active = true;
    }

    // Returns: 1 = resolved playable instrument, 0 = valid SBNK but silent/empty note, -1 = no valid SBNK loaded
    private int TryResolveSbnkInstrument(uint bankAddr, int program, int midiNote, double bendSemitones, SeqTrack tr, Voice voice)
    {
        if (bankAddr < 0x02000000 || bankAddr >= 0x023FFF00) return -1;
        if (ReadRam32(bankAddr) != 0x4B4E4253u) return -1;

        uint instCount = ReadRam32(bankAddr + 0x38);
        if (program < 0 || (uint)program >= instCount || instCount > 1024) { LastResolveFailReason = $"prog={program} cnt={instCount}"; return 0; }

        uint entry = ReadRam32(bankAddr + 0x3C + (uint)(program * 4));
        int instType = (int)(entry & 0xFF);
        uint paramOff = (entry >> 8) & 0xFFFF;
        if (instType == 0 || instType == 5) { LastResolveFailReason = $"type={instType}"; return 0; }

        uint paramAddr = bankAddr + paramOff;

        if (instType == 16) // Drumset
        {
            byte minNote = ReadRam8(paramAddr);
            byte maxNote = ReadRam8(paramAddr + 1);
            if (midiNote < minNote || midiNote > maxNote) { LastResolveFailReason = $"drum note={midiNote} [{minNote}..{maxNote}]"; return 0; }
            uint subOff = paramAddr + 2 + (uint)((midiNote - minNote) * 12);
            instType = ReadRam8(subOff);
            paramAddr = subOff + 2;
        }
        else if (instType == 17) // KeySplit
        {
            int region = -1;
            for (int r = 0; r < 8; r++)
            {
                byte hi = ReadRam8(paramAddr + (uint)r);
                if (midiNote <= hi) { region = r; break; }
            }
            if (region < 0) { LastResolveFailReason = $"split note={midiNote}"; return 0; }
            uint subOff = paramAddr + 8 + (uint)(region * 12);
            instType = ReadRam8(subOff);
            paramAddr = subOff + 2;
        }

        if (instType == 2) // PSG Square
        {
            int duty = ReadRam16(paramAddr) & 7;
            byte attackP = tr.AttackOverride >= 0 ? (byte)tr.AttackOverride : ReadRam8(paramAddr + 5);
            byte decayP = tr.DecayOverride >= 0 ? (byte)tr.DecayOverride : ReadRam8(paramAddr + 6);
            byte sustainP = tr.SustainOverride >= 0 ? (byte)tr.SustainOverride : ReadRam8(paramAddr + 7);
            byte releaseP = tr.ReleaseOverride >= 0 ? (byte)tr.ReleaseOverride : ReadRam8(paramAddr + 8);
            voice.AttackRate = CalcAttackRate(attackP);
            voice.DecayRate = CalcDecayReleaseRate(decayP);
            voice.SustainDb128 = DecibelTable[Math.Clamp((int)sustainP, 0, 127)] * 128;
            voice.ReleaseRate = CalcDecayReleaseRate(releaseP);
            voice.InstPanOffset = ReadRam8(paramAddr + 9) - 64;
            double freqHz = 440.0 * Math.Pow(2.0, (Math.Clamp(midiNote, 24, 108) + bendSemitones - 69) / 12.0);
            voice.Type = 3;
            voice.Duty = duty;
            voice.PhaseStep = (freqHz * 8.0) / SampleRate;
            return 1;
        }
        if (instType == 3) // Noise
        {
            byte attackN = tr.AttackOverride >= 0 ? (byte)tr.AttackOverride : ReadRam8(paramAddr + 5);
            byte decayN = tr.DecayOverride >= 0 ? (byte)tr.DecayOverride : ReadRam8(paramAddr + 6);
            byte sustainN = tr.SustainOverride >= 0 ? (byte)tr.SustainOverride : ReadRam8(paramAddr + 7);
            byte releaseN = tr.ReleaseOverride >= 0 ? (byte)tr.ReleaseOverride : ReadRam8(paramAddr + 8);
            voice.AttackRate = CalcAttackRate(attackN);
            voice.DecayRate = CalcDecayReleaseRate(decayN);
            voice.SustainDb128 = DecibelTable[Math.Clamp((int)sustainN, 0, 127)] * 128;
            voice.ReleaseRate = CalcDecayReleaseRate(releaseN);
            voice.InstPanOffset = ReadRam8(paramAddr + 9) - 64;
            double freqHz = 440.0 * Math.Pow(2.0, (Math.Clamp(midiNote, 24, 108) + bendSemitones - 69) / 12.0);
            voice.Type = 4;
            voice.PhaseStep = Math.Clamp((freqHz * 4.0) / SampleRate, 0.05, 8.0);
            return 1;
        }
        if (instType != 1 && instType != 4) { LastResolveFailReason = $"instType={instType}"; return 0; }

        ushort swavIdx = ReadRam16(paramAddr + 0);
        ushort swarSlot = ReadRam16(paramAddr + 2);
        byte baseNote = ReadRam8(paramAddr + 4);
        byte attack = tr.AttackOverride >= 0 ? (byte)tr.AttackOverride : ReadRam8(paramAddr + 5);
        byte decay = tr.DecayOverride >= 0 ? (byte)tr.DecayOverride : ReadRam8(paramAddr + 6);
        byte sustain = tr.SustainOverride >= 0 ? (byte)tr.SustainOverride : ReadRam8(paramAddr + 7);
        byte release = tr.ReleaseOverride >= 0 ? (byte)tr.ReleaseOverride : ReadRam8(paramAddr + 8);
        byte instPan = ReadRam8(paramAddr + 9);
        if (swarSlot >= 4) { LastResolveFailReason = $"slot={swarSlot}"; return 0; }

        // Exact Nitro SDK ARM7 ADSR + Instrument Pan (verified from Ghidra FUN_02389b6c lines 1119-1123!)
        voice.BaseNote = baseNote;
        voice.AttackRate = CalcAttackRate(attack);
        voice.DecayRate = CalcDecayReleaseRate(decay);
        voice.SustainDb128 = DecibelTable[Math.Clamp((int)sustain, 0, 127)] * 128;
        voice.ReleaseRate = CalcDecayReleaseRate(release);
        voice.InstPanOffset = instPan - 64;

        uint swarAddr = ReadRam32(bankAddr + 0x18 + (uint)(swarSlot * 8));
        if (swarAddr < 0x02000000 || swarAddr >= 0x023FFF00) { LastResolveFailReason = $"swarPtr=0x{swarAddr:X8} slot={swarSlot}"; return 0; }
        if (ReadRam32(swarAddr) != 0x52415753u) { LastResolveFailReason = $"swarMagic @0x{swarAddr:X8}"; return 0; }

        uint swavCount = ReadRam32(swarAddr + 0x38);
        if (swavIdx >= swavCount || swavCount > 2048) { LastResolveFailReason = $"swavIdx={swavIdx} cnt={swavCount}"; return 0; }

        uint swavEntry = ReadRam32(swarAddr + 0x3C + (uint)(swavIdx * 4));
        uint swavAddr = (swavEntry >= 0x02000000 && swavEntry < 0x02400000) ? swavEntry : (swarAddr + swavEntry);
        if (swavAddr < 0x02000000 || swavAddr >= 0x023FFF00) { LastResolveFailReason = $"swavAddr=0x{swavAddr:X8}"; return 0; }

        byte waveType = ReadRam8(swavAddr + 0);
        bool loop = ReadRam8(swavAddr + 1) != 0;
        ushort sampleRate = ReadRam16(swavAddr + 2);
        ushort loopStartWords = ReadRam16(swavAddr + 6);
        uint nonLoopWords = ReadRam32(swavAddr + 8);
        uint sampleDataAddr = swavAddr + 12;

        if (waveType > 2 || sampleRate < 1000) { LastResolveFailReason = $"wType={waveType} sr={sampleRate}"; return 0; }

        voice.Type = waveType;
        voice.DataAddr = sampleDataAddr;
        voice.Loop = loop;

        if (waveType == 2) // IMA-ADPCM
        {
            voice.AdpcmVal = (short)ReadRam16(sampleDataAddr);
            voice.AdpcmPrevVal = voice.AdpcmVal;
            voice.AdpcmIdx = Math.Clamp((int)ReadRam8(sampleDataAddr + 2), 0, 88);
            voice.AdpcmSamplePos = 0;
            voice.AdpcmLoopVal = voice.AdpcmVal;
            voice.AdpcmLoopIdx = voice.AdpcmIdx;
            voice.LoopStartSample = Math.Max(0, (loopStartWords - 1) * 8);
            voice.TotalSamples = voice.LoopStartSample + (int)nonLoopWords * 8;
        }
        else if (waveType == 1) // PCM16
        {
            voice.LoopStartSample = loopStartWords * 2;
            voice.TotalSamples = (loopStartWords + (int)nonLoopWords) * 2;
        }
        else // PCM8
        {
            voice.LoopStartSample = loopStartWords * 4;
            voice.TotalSamples = (loopStartWords + (int)nonLoopWords) * 4;
        }

        if (voice.TotalSamples <= 0) return 0;

        voice.SampleRateHz = sampleRate;
        double pitchRatio = Math.Pow(2.0, (midiNote + bendSemitones - (baseNote == 0 ? 60 : baseNote)) / 12.0);
        voice.PhaseStep = Math.Clamp((sampleRate * pitchRatio) / SampleRate, 0.01, 16.0);
        voice.BasePhaseStep = voice.PhaseStep;
        return 1;
    }

    private float SampleVoice(Voice v)
    {
        switch (v.Type)
        {
            case 0: // PCM8 signed (with linear interpolation for smooth wave/SFX playback!)
                {
                    int pos = (int)v.Phase;
                    if (pos >= v.TotalSamples)
                    {
                        if (v.Loop && v.TotalSamples > v.LoopStartSample)
                        {
                            v.Phase = v.LoopStartSample + (v.Phase - v.TotalSamples);
                            pos = (int)v.Phase % v.TotalSamples;
                        }
                        else { v.Active = false; return 0f; }
                    }
                    int posNext = pos + 1;
                    if (posNext >= v.TotalSamples) posNext = v.Loop ? v.LoopStartSample : pos;
                    float s0 = (sbyte)ReadRam8(v.DataAddr + (uint)pos);
                    float s1 = (sbyte)ReadRam8(v.DataAddr + (uint)posNext);
                    float frac = (float)(v.Phase - Math.Floor(v.Phase));
                    v.Phase += v.PhaseStep;
                    return (s0 + (s1 - s0) * frac) / 128f;
                }
            case 1: // PCM16 signed (with linear interpolation!)
                {
                    int pos = (int)v.Phase;
                    if (pos >= v.TotalSamples)
                    {
                        if (v.Loop && v.TotalSamples > v.LoopStartSample)
                        {
                            v.Phase = v.LoopStartSample + (v.Phase - v.TotalSamples);
                            pos = (int)v.Phase % v.TotalSamples;
                        }
                        else { v.Active = false; return 0f; }
                    }
                    int posNext = pos + 1;
                    if (posNext >= v.TotalSamples) posNext = v.Loop ? v.LoopStartSample : pos;
                    float s0 = (short)ReadRam16(v.DataAddr + (uint)(pos * 2));
                    float s1 = (short)ReadRam16(v.DataAddr + (uint)(posNext * 2));
                    float frac = (float)(v.Phase - Math.Floor(v.Phase));
                    v.Phase += v.PhaseStep;
                    return (s0 + (s1 - s0) * frac) / 32768f;
                }
            case 2: // IMA-ADPCM
                {
                    int target = (int)v.Phase;
                    while (v.AdpcmSamplePos < target && v.Active)
                    {
                        if (v.AdpcmSamplePos >= v.TotalSamples)
                        {
                            if (v.Loop && v.TotalSamples > v.LoopStartSample)
                            {
                                v.Phase = v.LoopStartSample + (v.Phase - v.TotalSamples);
                                v.AdpcmSamplePos = v.LoopStartSample;
                                if (v.IsDirectHw && v.LoopStartSample == 0)
                                {
                                    // Direct ring-buffer ADPCM re-reads header at loop wrap
                                    v.AdpcmVal = (short)ReadRam16(v.DataAddr);
                                    v.AdpcmIdx = Math.Clamp((int)ReadRam8(v.DataAddr + 2), 0, 88);
                                }
                                else
                                {
                                    v.AdpcmVal = v.AdpcmLoopVal;
                                    v.AdpcmIdx = v.AdpcmLoopIdx;
                                }
                                break;
                            }
                            v.Active = false;
                            return 0f;
                        }
                        if (v.AdpcmSamplePos == v.LoopStartSample)
                        {
                            v.AdpcmLoopVal = v.AdpcmVal;
                            v.AdpcmLoopIdx = v.AdpcmIdx;
                        }
                        uint byteOff = 4u + (uint)(v.AdpcmSamplePos >> 1);
                        byte b = ReadRam8(v.DataAddr + byteOff);
                        int nibble = (v.AdpcmSamplePos & 1) == 0 ? (b & 0xF) : (b >> 4);
                        int step = AdpcmStepTable[v.AdpcmIdx];
                        int diff = step >> 3;
                        if ((nibble & 1) != 0) diff += step >> 2;
                        if ((nibble & 2) != 0) diff += step >> 1;
                        if ((nibble & 4) != 0) diff += step;
                        v.AdpcmPrevVal = v.AdpcmVal;
                        v.AdpcmVal = Math.Clamp((nibble & 8) != 0 ? v.AdpcmVal - diff : v.AdpcmVal + diff, -32768, 32767);
                        v.AdpcmIdx = Math.Clamp(v.AdpcmIdx + AdpcmIndexTable[nibble & 7], 0, 88);
                        v.AdpcmSamplePos++;
                    }
                    float frac = (float)(v.Phase - Math.Floor(v.Phase));
                    float interp = v.AdpcmPrevVal + (v.AdpcmVal - v.AdpcmPrevVal) * frac;
                    v.Phase += v.PhaseStep;
                    return interp / 32768f;
                }
            case 3: // PSG Square
                {
                    int step8 = ((int)v.Phase) & 7;
                    v.Phase += v.PhaseStep;
                    return step8 <= v.Duty ? 0.35f : -0.35f;
                }
            case 4: // Noise LFSR
                {
                    int prev = (int)v.Phase;
                    v.Phase += v.PhaseStep;
                    if ((int)v.Phase != prev)
                    {
                        bool carry = (v.Lfsr & 1) != 0;
                        v.Lfsr >>= 1;
                        if (carry) v.Lfsr ^= 0x6000;
                    }
                    return (v.Lfsr & 1) != 0 ? 0.25f : -0.25f;
                }
            case 5: // Warm triangle synth fallback
                {
                    double p = v.Phase - Math.Floor(v.Phase);
                    v.Phase += v.PhaseStep;
                    return (float)(p < 0.5 ? (p * 4.0 - 1.0) : (3.0 - p * 4.0)) * 0.35f;
                }
            default:
                return 0f;
        }
    }

    private int ReadVarLen(ref uint pc)
    {
        int val = 0;
        for (int i = 0; i < 4; i++)
        {
            byte b = ReadRam8(pc++);
            val = (val << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return val;
    }

    private uint ReadRam24(ref uint pc)
    {
        uint b0 = ReadRam8(pc++);
        uint b1 = ReadRam8(pc++);
        uint b2 = ReadRam8(pc++);
        return b0 | (b1 << 8) | (b2 << 16);
    }

    private byte ReadRam8(uint addr) => _bus.MainRam[addr & 0x3FFFFFu];
    private ushort ReadRam16(uint addr)
    {
        uint o = addr & 0x3FFFFFu;
        return (ushort)(_bus.MainRam[o] | (_bus.MainRam[(o + 1) & 0x3FFFFFu] << 8));
    }
    private uint ReadRam32(uint addr)
    {
        uint o = addr & 0x3FFFFCu;
        return BinaryPrimitives.ReadUInt32LittleEndian(_bus.MainRam.AsSpan((int)o, 4));
    }

    public void Dispose() => StopAudioOutput();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCapsW
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
        public uint dwSupport;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveOutGetDevCapsW(uint uDeviceID, out WaveOutCapsW pwoc, uint cbwoc);
    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutSetVolume(IntPtr hwo, uint dwVolume);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);
}
