using System.Runtime.InteropServices;
using PH.Runtime.Memory;

namespace PH.Runtime.Input;

/// <summary>
/// Native PC Input Controller tailored for Phantom Hourglass:
/// - LoL/Albion Online mouse movement (Right-Click hold steers Link smoothly relative to screen center)
/// - Direct stylus tap/swipe/menus (Left-Click)
/// - Real PC Microphone blow capture via Windows WinMM (waveIn) + V key fallback
/// - DS Lid Close mechanic on F9 (for the Sea Chart stamping puzzle!)
/// - Layout toggles: Tab (Widescreen+Minimap vs Dual-Screen), M (Expand Minimap)
/// </summary>
public sealed class PcInputController : IDisposable
{
    public bool LeftMouseDown { get; set; }
    public bool RightMouseDown { get; set; }
    public int MouseX { get; set; }
    public int MouseY { get; set; }

    public bool LidClosed { get; private set; }
    public bool BlowKeyHeld { get; set; }
    public float LiveMicLevel { get; private set; } // 0.0 .. 1.0 from real PC microphone
    public bool IsBlowing => BlowKeyHeld || LiveMicLevel > 0.12f;

    public bool ExpandMinimap { get; set; }
    public bool DualScreenMode { get; set; }
    public bool ActiveSideBySide { get; set; }
    public float ActiveCameraZoom { get; set; } = 1.0f;

    // Virtual DS Touch Panel coordinates (0..255, 0..191)
    public bool TouchActive { get; private set; }
    public int TouchX { get; private set; } = 128;
    public int TouchY { get; private set; } = 96;

    // Native PC WASD + Arrow steering & action state
    public bool KeyW, KeyA, KeyS, KeyD;
    public bool KeyShift;
    public bool KeyStart, KeySelect, KeyL, KeyR;
    public bool MenuOpen { get; set; }

    // XInput Gamepad state (previous button mask for edge-triggered actions)
    private ushort _prevPadButtons;
    public bool GamepadConnected { get; private set; }

    // Last facing direction for Roll (Space / Pad A) / Sword Slash (F/J / Pad B) / Spin Attack (R / Pad X)
    private float _lastDirX = 0f;
    private float _lastDirY = 1f;

    // Short multi-frame gesture sequencer for native PC Roll / Slash / Spin Attack
    private int _gestureKind; // 0=none, 1=roll, 2=slash, 3=spin
    private int _gestureFrame;
    private float _gestureDirX;
    private float _gestureDirY;

    public void TriggerRoll()
    {
        if (MenuOpen) return;
        float vx = (KeyD ? 1f : 0f) - (KeyA ? 1f : 0f);
        float vy = (KeyS ? 1f : 0f) - (KeyW ? 1f : 0f);
        float len = MathF.Sqrt(vx * vx + vy * vy);
        if (len > 0.01f) { _lastDirX = vx / len; _lastDirY = vy / len; }
        _gestureKind = 1;
        _gestureFrame = 0;
        _gestureDirX = _lastDirX;
        _gestureDirY = _lastDirY;
    }

    public void TriggerSlash()
    {
        if (MenuOpen) return;
        float vx = (KeyD ? 1f : 0f) - (KeyA ? 1f : 0f);
        float vy = (KeyS ? 1f : 0f) - (KeyW ? 1f : 0f);
        float len = MathF.Sqrt(vx * vx + vy * vy);
        if (len > 0.01f) { _lastDirX = vx / len; _lastDirY = vy / len; }
        _gestureKind = 2;
        _gestureFrame = 0;
        _gestureDirX = _lastDirX;
        _gestureDirY = _lastDirY;
    }

    public void TriggerSpinAttack()
    {
        if (MenuOpen) return;
        _gestureKind = 3;
        _gestureFrame = 0;
        _gestureDirX = _lastDirX;
        _gestureDirY = _lastDirY;
    }

    // WinMM real microphone capture state
    public int SelectedMicDeviceId { get; private set; } = -1;
    private IntPtr _hWaveIn;
    private bool _micInitialized;
    private readonly byte[][] _micBuffers = new byte[2][];
    private readonly GCHandle[] _micPins = new GCHandle[2];
    private readonly WaveHdr[] _waveHdrs = new WaveHdr[2];
    private readonly GCHandle[] _hdrPins = new GCHandle[2];

    public PcInputController(int micDeviceId = -1)
    {
        TryInitRealMicrophone(micDeviceId);
    }

    public static List<(int Id, string Name)> EnumerateMicrophones()
    {
        var list = new List<(int Id, string Name)> { (-1, "PREDETERMINADO") };
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            uint count = waveInGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WaveInCapsW>();
            for (uint i = 0; i < count; i++)
            {
                if (waveInGetDevCapsW(i, out var caps, capsSize) == 0)
                {
                    string name = string.IsNullOrWhiteSpace(caps.szPname) ? $"MIC {i}" : caps.szPname.Trim();
                    list.Add(((int)i, name));
                }
            }
        }
        catch { }
        return list;
    }

    public void SetMicrophoneDevice(int deviceId)
    {
        if (SelectedMicDeviceId == deviceId && _micInitialized) return;
        Dispose();
        TryInitRealMicrophone(deviceId);
    }

    public void ToggleLid()
    {
        LidClosed = !LidClosed;
    }

    public void UpdateBusInputs(NdsBus bus, int windowWidth, int windowHeight)
    {
        // 0. Poll native Windows XInput Gamepad (Xbox / PC controller, Player 0)
        float padStickX = 0f, padStickY = 0f, padMag = 0f;
        bool padStart = false, padSelect = false, padL = false, padR = false;
        if (OperatingSystem.IsWindows() && TryPollXInput(out var xpad))
        {
            GamepadConnected = true;
            ushort btns = xpad.wButtons;
            ushort newlyPressed = (ushort)(btns & ~_prevPadButtons);
            _prevPadButtons = btns;

            padStart = (btns & 0x0010) != 0;  // Start
            padSelect = (btns & 0x0020) != 0; // Back
            padL = (btns & 0x0100) != 0;      // LB
            padR = (btns & 0x0200) != 0;      // RB

            if (!MenuOpen)
            {
                if ((newlyPressed & 0x1000) != 0) TriggerRoll();       // A = Roll
                if ((newlyPressed & 0x2000) != 0) TriggerSlash();      // B = Sword Slash
                if ((newlyPressed & 0x4000) != 0) TriggerSpinAttack(); // X = Spin Attack
            }

            // Left Analog Stick with 18% radial deadzone (note: XInput +Y is UP, NDS World +Z is DOWN -> invert Y!)
            float lx = xpad.sThumbLX / 32767f;
            float ly = -xpad.sThumbLY / 32767f;
            float lLen = MathF.Sqrt(lx * lx + ly * ly);
            if (lLen > 0.18f)
            {
                float norm = Math.Clamp((lLen - 0.18f) / 0.82f, 0f, 1f);
                padStickX = (lx / lLen) * norm;
                padStickY = (ly / lLen) * norm;
                padMag = norm;
            }
            else
            {
                // Controller D-Pad also feeds native 360-degree movement vector!
                float dx = ((btns & 0x0008) != 0 ? 1f : 0f) - ((btns & 0x0004) != 0 ? 1f : 0f);
                float dy = ((btns & 0x0002) != 0 ? 1f : 0f) - ((btns & 0x0001) != 0 ? 1f : 0f);
                float dLen = MathF.Sqrt(dx * dx + dy * dy);
                if (dLen > 0.01f)
                {
                    padStickX = dx / dLen;
                    padStickY = dy / dLen;
                    padMag = 1.0f;
                }
            }
        }
        else
        {
            GamepadConnected = false;
            _prevPadButtons = 0;
        }

        // 1. Standard DS KEYINPUT (active-low bits: 0=A, 1=B, 2=Sel, 3=Start, 4=Right, 5=Left, 6=Up, 7=Down, 8=R, 9=L)
        ushort keys = 0x03FF;
        if (KeySelect || padSelect) keys &= unchecked((ushort)~(1 << 2));
        if (KeyStart || padStart) keys &= unchecked((ushort)~(1 << 3));
        if (KeyR || padR) keys &= unchecked((ushort)~(1 << 8));
        if (KeyL || padL) keys &= unchecked((ushort)~(1 << 9));
        bus.KeyInput = keys;

        // 2. 100% Native Analog Movement Vector (WASD / Arrows / XInput Gamepad) -> AZEP PlayerControl hooks (ZERO touch simulation!)
        if (MenuOpen)
        {
            bus.NativeMoveX = 0f;
            bus.NativeMoveY = 0f;
            bus.NativeMoveSpeed = 0f;
        }
        else if (padMag > 0.01f)
        {
            bus.NativeMoveX = padStickX;
            bus.NativeMoveY = padStickY;
            bus.NativeMoveSpeed = padMag;
            _lastDirX = padStickX / padMag;
            _lastDirY = padStickY / padMag;
        }
        else if (KeyW || KeyA || KeyS || KeyD)
        {
            float vx = (KeyD ? 1f : 0f) - (KeyA ? 1f : 0f);
            float vy = (KeyS ? 1f : 0f) - (KeyW ? 1f : 0f);
            float len = MathF.Sqrt(vx * vx + vy * vy);
            if (len > 0.01f)
            {
                vx /= len;
                vy /= len;
                _lastDirX = vx;
                _lastDirY = vy;
                bus.NativeMoveX = vx;
                bus.NativeMoveY = vy;
                bus.NativeMoveSpeed = KeyShift ? 0.42f : 1.0f; // Smooth analog walk (Shift) vs full run!
            }
            else
            {
                bus.NativeMoveX = 0f;
                bus.NativeMoveY = 0f;
                bus.NativeMoveSpeed = 0f;
            }
        }
        else
        {
            bus.NativeMoveX = 0f;
            bus.NativeMoveY = 0f;
            bus.NativeMoveSpeed = 0f;
        }

        // 3. Touch mapping (Mouse Left/Right-Click & action gestures ONLY — WASD/Gamepad movement NEVER touches the screen!)
        TouchActive = false;

        if (MenuOpen)
        {
            _gestureKind = 0;
        }
        else if (_gestureKind != 0)
        {
            StepActionGesture();
        }
        else if (RightMouseDown && windowWidth > 0 && windowHeight > 0)
        {
            float cx = windowWidth * 0.5f;
            float cy = windowHeight * 0.5f;
            float dx = (MouseX - cx) / (windowHeight * 0.45f);
            float dy = (MouseY - cy) / (windowHeight * 0.45f);
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len > 1f) { dx /= len; dy /= len; }
            if (len > 0.05f) { _lastDirX = dx / MathF.Max(len, 0.01f); _lastDirY = dy / MathF.Max(len, 0.01f); }

            TouchX = Math.Clamp((int)(128 + dx * 92), 4, 251);
            TouchY = Math.Clamp((int)(96 + dy * 78), 4, 187);
            TouchActive = true;
        }
        else if (LeftMouseDown && windowWidth > 0 && windowHeight > 0)
        {
            if (ActiveSideBySide)
            {
                // Right-hand bottom screen box in Side-by-Side mode (proportional to any window resolution!)
                float rx = windowWidth * (324f / 640f);
                float ry = windowHeight * (60f / 360f);
                float rw = windowWidth * (304f / 640f);
                float rh = windowHeight * (228f / 360f);
                TouchX = Math.Clamp((int)((MouseX - rx) / rw * 256f), 0, 255);
                TouchY = Math.Clamp((int)((MouseY - ry) / rh * 192f), 0, 191);
            }
            else
            {
                // Pure 16:9 full-screen touch mapping (compensated for zoomed-out 3D gameplay camera!)
                float tx = (float)MouseX / windowWidth * 256f;
                float ty = (float)MouseY / windowHeight * 192f;
                if (ActiveCameraZoom > 1.001f)
                {
                    tx = 128f + (tx - 128f) * ActiveCameraZoom;
                    ty = 96f + (ty - 96f) * ActiveCameraZoom;
                }
                TouchX = Math.Clamp((int)tx, 0, 255);
                TouchY = Math.Clamp((int)ty, 0, 191);
            }
            TouchActive = true;
        }

        // 3. Poll real Windows microphone buffers and feed directly into DS MIC ring buffer!
        PollMicrophone();
        bus.Pxi.FeedMicrophoneFrame(IsBlowing, LiveMicLevel);

        // 4. Write Nitro SDK HW_BUTTON_XY_BUF (0x027FFFA8):
        //    bit 10=X, bit 11=Y, bit 13=Debug (active-low: 1=released), bit 15=LidClosed (active-high: 1=closed!)
        ushort ext = 0x2C00;
        if (LidClosed) ext |= 0x8000;
        bus.ExtKeyIn = ext;
        bus.Write16(0x027FFFA8, ext);

        // 5. Write packed Nitro SDK TPData to 0x027FFFAA..0x027FFFAD (verified at AZEP 0x0200A04C..0x0200A238)
        bus.Pxi.NotifyTouchSample(TouchActive, TouchX, TouchY);
    }

    private void StepActionGesture()
    {
        if (_gestureKind == 1) // Roll: tight fast circular arc at edge of Link's movement direction (8 frames)
        {
            if (_gestureFrame >= 8) { _gestureKind = 0; TouchActive = false; return; }
            float baseX = 128f + _gestureDirX * 72f;
            float baseY = 96f + _gestureDirY * 62f;
            float ang = (_gestureFrame / 7f) * (MathF.PI * 2f);
            TouchX = Math.Clamp((int)MathF.Round(baseX + MathF.Cos(ang) * 18f), 10, 245);
            TouchY = Math.Clamp((int)MathF.Round(baseY + MathF.Sin(ang) * 18f), 12, 179);
            TouchActive = true;
            _gestureFrame++;
        }
        else if (_gestureKind == 2) // Sword Slash: fast 4-frame swipe perpendicular to facing direction + 1 release frame
        {
            if (_gestureFrame >= 5) { _gestureKind = 0; TouchActive = false; return; }
            if (_gestureFrame == 4) { TouchActive = false; _gestureFrame++; return; }
            float perpX = -_gestureDirY;
            float perpY = _gestureDirX;
            float t = (_gestureFrame / 3f) * 2f - 1f; // -1 .. +1
            float cx = 128f + _gestureDirX * 28f;
            float cy = 96f + _gestureDirY * 26f;
            TouchX = Math.Clamp((int)MathF.Round(cx + perpX * t * 42f), 10, 245);
            TouchY = Math.Clamp((int)MathF.Round(cy + perpY * t * 42f), 12, 179);
            TouchActive = true;
            _gestureFrame++;
        }
        else if (_gestureKind == 3) // Spin Attack: crisp 11-frame 360-degree circle around Link + 1 release frame
        {
            if (_gestureFrame >= 12) { _gestureKind = 0; TouchActive = false; return; }
            if (_gestureFrame == 11) { TouchActive = false; _gestureFrame++; return; }
            float ang = (_gestureFrame / 10f) * (MathF.PI * 2.15f);
            TouchX = Math.Clamp((int)MathF.Round(128f + MathF.Cos(ang) * 44f), 10, 245);
            TouchY = Math.Clamp((int)MathF.Round(96f + MathF.Sin(ang) * 42f), 12, 179);
            TouchActive = true;
            _gestureFrame++;
        }
        else
        {
            _gestureKind = 0;
        }
    }

    private void TryInitRealMicrophone(int deviceId = -1)
    {
        if (!OperatingSystem.IsWindows()) return;
        SelectedMicDeviceId = deviceId;
        try
        {
            var fmt = new WaveFormatEx
            {
                wFormatTag = 1, // PCM
                nChannels = 1,
                nSamplesPerSec = 8000,
                wBitsPerSample = 8,
                nBlockAlign = 1,
                nAvgBytesPerSec = 8000,
                cbSize = 0
            };

            uint winDevId = deviceId < 0 ? 0xFFFFFFFFu : (uint)deviceId;
            int res = waveInOpen(out _hWaveIn, winDevId, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if ((res != 0 || _hWaveIn == IntPtr.Zero) && deviceId >= 0)
            {
                SelectedMicDeviceId = -1;
                res = waveInOpen(out _hWaveIn, 0xFFFFFFFFu, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            }
            if (res != 0 || _hWaveIn == IntPtr.Zero) return;

            for (int i = 0; i < 2; i++)
            {
                _micBuffers[i] = new byte[512];
                _micPins[i] = GCHandle.Alloc(_micBuffers[i], GCHandleType.Pinned);
                _waveHdrs[i] = new WaveHdr
                {
                    lpData = _micPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)_micBuffers[i].Length
                };
                _hdrPins[i] = GCHandle.Alloc(_waveHdrs[i], GCHandleType.Pinned);
                waveInPrepareHeader(_hWaveIn, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
                waveInAddBuffer(_hWaveIn, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
            }

            waveInStart(_hWaveIn);
            _micInitialized = true;
        }
        catch
        {
            _micInitialized = false;
        }
    }

    private void PollMicrophone()
    {
        if (!_micInitialized) return;
        for (int i = 0; i < 2; i++)
        {
            var hdr = Marshal.PtrToStructure<WaveHdr>(_hdrPins[i].AddrOfPinnedObject());
            if ((hdr.dwFlags & 1) != 0) // WHDR_DONE
            {
                double sum = 0;
                byte[] buf = _micBuffers[i];
                for (int s = 0; s < buf.Length; s++)
                {
                    double centered = (buf[s] - 128) / 128.0;
                    sum += centered * centered;
                }
                LiveMicLevel = (float)Math.Sqrt(sum / buf.Length);
                waveInAddBuffer(_hWaveIn, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
            }
        }
    }

    public void Dispose()
    {
        if (!_micInitialized) return;
        try
        {
            waveInReset(_hWaveIn);
            for (int i = 0; i < 2; i++)
            {
                if (_hdrPins[i].IsAllocated)
                {
                    waveInUnprepareHeader(_hWaveIn, _hdrPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WaveHdr>());
                    _hdrPins[i].Free();
                }
                if (_micPins[i].IsAllocated) _micPins[i].Free();
            }
            waveInClose(_hWaveIn);
        }
        catch { }
        _micInitialized = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCapsW
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
    }

    private static bool _xinput14Failed;

    private static bool TryPollXInput(out XInputGamepad pad)
    {
        pad = default;
        try
        {
            uint res = _xinput14Failed
                ? XInputGetState910(0, out var st9)
                : XInputGetState14(0, out st9);
            if (res == 0)
            {
                pad = st9.Gamepad;
                return true;
            }
        }
        catch (DllNotFoundException)
        {
            if (!_xinput14Failed)
            {
                _xinput14Failed = true;
                try
                {
                    if (XInputGetState910(0, out var st9) == 0)
                    {
                        pad = st9.Gamepad;
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")] private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);
    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")] private static extern uint XInputGetState910(uint dwUserIndex, out XInputState pState);

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveInGetDevCapsW(uint uDeviceID, out WaveInCapsW pwic, uint cbwic);
    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr hWaveIn, uint deviceId, ref WaveFormatEx lpFormat, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hWaveIn);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hWaveIn);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hWaveIn);
}
