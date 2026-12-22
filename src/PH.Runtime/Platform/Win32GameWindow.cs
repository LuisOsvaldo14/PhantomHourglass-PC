using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PH.Runtime.Cpu;
using PH.Runtime.Input;
using PH.Runtime.Video;

namespace PH.Runtime.Platform;

/// <summary>
/// Single-Screen Widescreen PC Compositor & Native Win32 Window (1280x720, zero external dependencies).
/// - Primary screen (3D + 2D HUD) rendered in full 16:9 widescreen
/// - Secondary screen (Top Screen Map) rendered as a scalable minimap overlay in the top-right corner
/// - Captures LoL/Albion mouse controls, real microphone blow status, and F9 DS lid close!
/// </summary>
public sealed class Win32GameWindow
{
    public const int WindowWidth = 1280;
    public const int WindowHeight = 720;
    // Composite internally at crisp 640x360 (exact 16:9, 2.5x DS width) and let Windows StretchDIBits
    // hardware-upscale 2x2 to 1280x720 -> cuts CPU pixel & memory bandwidth by 4x (keeps PC cool & quiet!).
    public const int PresentWidth = 640;
    public const int PresentHeight = 360;
    private const double TargetDsRefreshHz = 59.8261; // Exact Nintendo DS hardware VBlank rate (30 FPS 3D / 60 FPS 2D)
    private const double TargetFrameMs = 1000.0 / TargetDsRefreshHz;

    private readonly Arm9Cpu _cpu;
    private readonly Ppu2dEngine _ppu;
    private readonly PcInputController _input;
    private readonly string? _gfxConfigPath;
    private readonly GlGpuRenderer _gpu = new();
    private readonly uint[] _hudOverlay = new uint[PresentWidth * PresentHeight];
    private uint[] _presentBuffer = new uint[PresentWidth * PresentHeight];
    public int ActivePresentWidth { get; private set; } = PresentWidth;
    public int ActivePresentHeight { get; private set; } = PresentHeight;
    private int _clientWidth = WindowWidth;
    private int _clientHeight = WindowHeight;

    // Track dual-screen 3D swapLcd alternation so HD mode never flickers
    private bool _prevSwapLcd;
    private int _recentSwapLcdFrames;

    // Interactive in-game Categorized Options Menu overlay (Esc or F2)
    private enum OptionsMenuPage { Main, Graphics, Controls, Audio }
    private bool _gfxMenuOpen;
    private OptionsMenuPage _menuPage = OptionsMenuPage.Main;
    private int _rebindingControlIndex = -1;
    private int _minimapMode; // 0 = Normal, 1 = Expanded, 2 = Hidden (cycle with M)
    private bool _isFullscreenApplied;
    private Rect _savedWindowedRect = new() { Left = 60, Top = 40, Right = 1340, Bottom = 760 };
    private List<(int Id, string Name)> _audioDevices = new();
    private List<(int Id, string Name)> _micDevices = new();
    private const int MenuX = 16;
    private const int MenuY = 22;
    private const int MenuW = 280;
    private const int MenuHeaderH = 18;
    private const int MenuRowH = 15;
    private int CurrentMenuRowCount => _menuPage switch
    {
        OptionsMenuPage.Graphics => 12,
        OptionsMenuPage.Controls => 15,
        OptionsMenuPage.Audio => 4,
        _ => 5
    };
    private int CurrentMenuH => MenuHeaderH + CurrentMenuRowCount * MenuRowH + 16;

    // Live FPS tracking (VBlank Hz & 3D SwapBuffers FPS)
    private double _displayFps = 60.0;
    private double _display3dFps = 30.0;
    private int _fpsFrameAccum;
    private long _fpsLastSwapCount;
    private long _fpsLastTimestamp;
    private IntPtr _hwnd;

    private bool _running = true;
    private WndProcDelegate? _wndProcDelegate;

    public Win32GameWindow(Arm9Cpu cpu, Ppu2dEngine ppu, PcInputController input, string? gfxConfigPath = null)
    {
        _cpu = cpu;
        _ppu = ppu;
        _input = input;
        _gfxConfigPath = gfxConfigPath;
    }

    public uint[] CompositeFrame()
    {
        // Always composite through the authentic 2D+3D PPU (respecting DISPCNT, priorities & DISPCAPCNT)
        // so there is ZERO flickering between dual-screen 3D frames and ZERO bleed-through of old 3D behind 2D cutscenes!
        bool swapLcd = (_cpu.Bus.Read16(0x04000304) & 0x8000) != 0;
        if (swapLcd != _prevSwapLcd)
        {
            _prevSwapLcd = swapLcd;
            _recentSwapLcdFrames = 12;
        }
        else if (_recentSwapLcdFrames > 0)
        {
            _recentSwapLcdFrames--;
        }

        bool useSideBySide = _input.DualScreenMode;
        _input.ActiveSideBySide = useSideBySide;
        GraphicsSettings gfx = _ppu.Graphics;

        // Check whether Engine A is stably on the bottom screen with BG0 3D enabled (safe for direct 2x HD 512x384!)
        uint dispCntA = _cpu.Bus.Read32(0x04000000);
        bool dispAHas3d = ((dispCntA >> 16) & 3) == 1 && (dispCntA & 0x0108) == 0x0108;
        bool isGameplay3d = !useSideBySide && !swapLcd && _recentSwapLcdFrames == 0 && dispAHas3d;
        float activeZoom = isGameplay3d ? (gfx.CameraZoomPercent / 100f) : 1.0f;
        _cpu.Bus.Gx.CameraZoom = activeZoom;
        _input.ActiveCameraZoom = activeZoom;
        uint[]? gx3dHd = (isGameplay3d && gfx.ResolutionScale >= 2)
            ? _ppu.GetOrRasterize3dHd(_cpu.Bus)
            : null;

        if (gx3dHd is not null)
        {
            // Render Engine A 2D HUD transparently over crisp 512x384 HD 3D (only when BG0 3D is truly active!)
            _ppu.RenderBothScreens(_cpu.Bus, null, transparent3dBackdropOnA: true);
        }
        else
        {
            uint[]? gx3d = _ppu.GetOrRasterize3d(_cpu.Bus);
            _ppu.RenderBothScreens(_cpu.Bus, gx3d, transparent3dBackdropOnA: false);
        }

        uint[] topScreen = swapLcd ? _ppu.FramebufferA : _ppu.FramebufferB;
        uint[] bottomScreen = swapLcd ? _ppu.FramebufferB : _ppu.FramebufferA;

        // Pick internal present resolution:
        // - 1x Native/Low: ultra-light 640x360 (GPU-scaled by StretchDIBits to 720p..1800p / Fullscreen!)
        // - 2x..4x: crisp 1280x720 (fast CPU composite + hardware HALFTONE/COLORONCOLOR scale to 1366x768..1800p / Fullscreen)
        int uiScale = gfx.ResolutionScale >= 2 ? 2 : 1;
        int pw = PresentWidth * uiScale;
        int ph = PresentHeight * uiScale;
        if (_presentBuffer.Length < pw * ph)
        {
            _presentBuffer = new uint[pw * ph];
        }
        uint[] outBuf = _presentBuffer;
        ActivePresentWidth = pw;
        ActivePresentHeight = ph;

        if (useSideBySide)
        {
            Array.Fill(outBuf, 0xFF10141Cu);
            DrawRectBorder(outBuf, pw, ph, 11 * uiScale, 59 * uiScale, 306 * uiScale, 230 * uiScale, 0xFF3A4458u);
            DrawRectBorder(outBuf, pw, ph, 323 * uiScale, 59 * uiScale, 306 * uiScale, 230 * uiScale, 0xFFD4AF37u);
            BlitFrame(topScreen, 256, 192, outBuf, pw, ph, 12 * uiScale, 60 * uiScale, 304 * uiScale, 228 * uiScale, gfx.BilinearFilter);
            BlitFrame(bottomScreen, 256, 192, outBuf, pw, ph, 324 * uiScale, 60 * uiScale, 304 * uiScale, 228 * uiScale, gfx.BilinearFilter);
        }
        else
        {
            // Pure 16:9 Widescreen Mode: always stretch the bottom screen cleanly to full 16:9
            if (gx3dHd is not null)
            {
                BlitFrame(gx3dHd, _ppu.HdBufferWidth, _ppu.HdBufferHeight, outBuf, pw, ph, 0, 0, pw, ph, gfx.BilinearFilter);
                BlitScaledAlphaOverlay(bottomScreen, 256, 192, outBuf, pw, ph, 0, 0, pw, ph);
                Ppu2dEngine.ApplyMasterBright(_cpu.Bus, 0x04000000u, outBuf);
            }
            else
            {
                BlitFrame(bottomScreen, 256, 192, outBuf, pw, ph, 0, 0, pw, ph, gfx.BilinearFilter);
            }

            // Secondary screen (Top Screen Map!) drawn in bottom-right corner only during active 3D gameplay
            bool showMinimap = ShouldShowMinimap(isGameplay3d: gx3dHd is not null, bottomScreen2dOverlay: gx3dHd is not null ? bottomScreen : null, topScreen: topScreen);
            if (showMinimap)
            {
                int mapW = (_minimapMode == 1 ? 224 : 144) * uiScale;
                int mapH = (_minimapMode == 1 ? 168 : 108) * uiScale;
                int mapX = pw - mapW - 8 * uiScale;
                int mapY = ph - mapH - 8 * uiScale;

                DrawRectBorder(outBuf, pw, ph, mapX - 2, mapY - 2, mapW + 4, mapH + 4, 0xFFD4AF37u);
                BlitFrame(topScreen, 256, 192, outBuf, pw, ph, mapX, mapY, mapW, mapH, gfx.BilinearFilter);
            }
        }

        // Visual indicators when Lid Closed or Blowing into Mic
        if (_input.LidClosed)
        {
            DrawFilledRect(outBuf, pw, ph, 8 * uiScale, 24 * uiScale, 110 * uiScale, 14 * uiScale, 0xFFB02020u);
        }
        else if (_input.IsBlowing)
        {
            DrawFilledRect(outBuf, pw, ph, 8 * uiScale, 24 * uiScale, 90 * uiScale, 12 * uiScale, 0xFF20A0E0u);
        }

        // Optional on-screen FPS counter (top-left, toggled via Esc Options menu)
        if (_hwnd != IntPtr.Zero)
        {
            if (gfx.ShowFps)
            {
                string fpsLabel = $"FPS {(int)Math.Round(_displayFps)} 3D {(int)Math.Round(_display3dFps)}";
                int boxW = fpsLabel.Length * 6 + 10;
                DrawFilledRect(outBuf, pw, ph, 6 * uiScale, 6 * uiScale, boxW * uiScale, 13 * uiScale, 0xFF10141Cu);
                DrawRectBorder(outBuf, pw, ph, 6 * uiScale, 6 * uiScale, boxW * uiScale, 13 * uiScale, 0xFFD4AF37u);
                DrawBitmapText(outBuf, pw, ph, 11 * uiScale, 9 * uiScale, fpsLabel, 0xFF80FF80u, uiScale);
            }

            if (_gfxMenuOpen)
            {
                DrawGraphicsMenu(outBuf, pw, ph, uiScale, gfx);
            }
        }

        return outBuf;
    }

    public void RunLoop()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Win32GameWindow requires Windows.");
        }

        _wndProcDelegate = WndProc;
        string className = "PH_Native_Port_Wnd";

        IntPtr appIcon = LauncherWindow.LoadAppIcon();
        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            style = 0x0003,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandle(null),
            hIcon = appIcon,
            hIconSm = appIcon,
            hCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)), // IDC_ARROW
            hbrBackground = new IntPtr(6), // COLOR_WINDOW + 1
            lpszClassName = className
        };

        ushort atom = RegisterClassEx(ref wc);
        if (atom == 0)
        {
            throw new InvalidOperationException($"RegisterClassEx failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        var (initW, initH) = _ppu.Graphics.WindowDimensions;
        _clientWidth = initW;
        _clientHeight = initH;
        var winRect = new Rect { Left = 0, Top = 0, Right = initW, Bottom = initH };
        const uint WindowStyle = 0x10CF0000; // WS_OVERLAPPEDWINDOW | WS_VISIBLE
        AdjustWindowRect(ref winRect, WindowStyle, false);

        IntPtr hwnd = CreateWindowEx(
            0, className,
            "Phantom Hourglass PC (AZEP) | RMB: Move (LoL/Albion) | LMB: Touch/Slash | F2: GFX | Tab: Layout | M: Map",
            WindowStyle,
            60, 40, winRect.Right - winRect.Left, winRect.Bottom - winRect.Top,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"CreateWindowEx failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        _hwnd = hwnd;
        _audioDevices = PH.Runtime.Audio.NdsSoundEngine.EnumerateOutputDevices();
        _micDevices = PcInputController.EnumerateMicrophones();
        if (_ppu.Graphics.Fullscreen)
        {
            ApplyFullscreenState();
        }
        ShowWindow(hwnd, 5); // SW_SHOW
        UpdateWindow(hwnd);

        IntPtr hdc = GetDC(hwnd);

        // Initialize native OpenGL hardware GPU renderer (uses NVIDIA / AMD / Intel GPU directly!)
        bool useGpu = _gpu.TryInitialize(hdc) && _gpu.IsHardwareAccelerated;
        if (!useGpu && _gpu.IsInitialized)
        {
            _gpu.Dispose();
        }
        _ppu.UseGpuAcceleration = useGpu;
        Console.WriteLine(useGpu
            ? $"[GPU] Hardware OpenGL active: {_gpu.GpuName} (GLSL Shaders: {(_gpu.ShadersAvailable ? "READY" : "OFF")})"
            : "[GPU] Hardware OpenGL unavailable -> using optimized CPU/GDI renderer");

        var bmi = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = PresentWidth,
            biHeight = -PresentHeight,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };

        // Request 1ms Windows timer precision so frame pacing locks cleanly to Nintendo DS's exact 59.826 Hz!
        timeBeginPeriod(1);
        _fpsLastTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _fpsLastSwapCount = _cpu.Bus.Gx.SwapBuffersCount;
        long nextFrameDeadline = System.Diagnostics.Stopwatch.GetTimestamp();
        long ticksPerFrame = (long)(System.Diagnostics.Stopwatch.Frequency * TargetFrameMs / 1000.0);

        try
        {
            while (_running)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    if (msg.message == 0x0012) // WM_QUIT
                    {
                        _running = false;
                        break;
                    }
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (!_running) break;

                _input.MenuOpen = _gfxMenuOpen;
                _input.UpdateBusInputs(_cpu.Bus, _clientWidth, _clientHeight);

                // Execute exactly one DS VBlank frame (59.826 Hz native lockstep)
                _cpu.RunOneFrame();

                if (useGpu)
                {
                    RenderFrameGpu();
                }
                else
                {
                    uint[] fb = CompositeFrame();
                    bmi.biWidth = ActivePresentWidth;
                    bmi.biHeight = -ActivePresentHeight;
                    // Let Windows GDI hardware-scale smoothly (HALFTONE) when BilinearFilter is ON, or crisp pixel (COLORONCOLOR) when OFF!
                    SetStretchBltMode(hdc, _ppu.Graphics.BilinearFilter ? 4 : 3);
                    if (_ppu.Graphics.BilinearFilter) SetBrushOrgEx(hdc, 0, 0, IntPtr.Zero);
                    GCHandle pin = GCHandle.Alloc(fb, GCHandleType.Pinned);
                    try
                    {
                        StretchDIBits(hdc, 0, 0, _clientWidth, _clientHeight, 0, 0, ActivePresentWidth, ActivePresentHeight,
                            pin.AddrOfPinnedObject(), ref bmi, 0, 0x00CC0020u);
                    }
                    finally
                    {
                        pin.Free();
                    }
                }

                // Update live FPS readout every 0.5 seconds
                _fpsFrameAccum++;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                double fpsElapsed = (now - _fpsLastTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                if (fpsElapsed >= 0.5)
                {
                    _displayFps = _fpsFrameAccum / fpsElapsed;
                    long curSwaps = _cpu.Bus.Gx.SwapBuffersCount;
                    _display3dFps = (curSwaps - _fpsLastSwapCount) / fpsElapsed;
                    _fpsFrameAccum = 0;
                    _fpsLastSwapCount = curSwaps;
                    _fpsLastTimestamp = now;
                    string gpuTag = useGpu ? $"GPU: {_gpu.GpuName}" : "CPU";
                    SetWindowText(hwnd, $"Phantom Hourglass PC | {_displayFps:F1} Hz ({_display3dFps:F1} 3D) | {gpuTag} | GFX: {_ppu.Graphics.PresetDisplayName} (ESC: Opciones | F11: Pantalla)");
                }

                // Low-power 59.826 Hz DS frame pacing (pure OS Sleep with 1ms timer, ZERO busy SpinWait -> keeps PC cool!)
                nextFrameDeadline += ticksPerFrame;
                long remaining = nextFrameDeadline - System.Diagnostics.Stopwatch.GetTimestamp();
                if (remaining > 0)
                {
                    int remMs = (int)(remaining * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                    if (remMs >= 1) Thread.Sleep(remMs);
                }
                else if (remaining < -ticksPerFrame * 3)
                {
                    nextFrameDeadline = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            _gpu.Dispose();
            timeEndPeriod(1);
            ReleaseDC(hwnd, hdc);
        }
    }

    private void RenderFrameGpu()
    {
        bool swapLcd = (_cpu.Bus.Read16(0x04000304) & 0x8000) != 0;
        if (swapLcd != _prevSwapLcd)
        {
            _prevSwapLcd = swapLcd;
            _recentSwapLcdFrames = 12;
        }
        else if (_recentSwapLcdFrames > 0)
        {
            _recentSwapLcdFrames--;
        }

        bool useSideBySide = _input.DualScreenMode;
        _input.ActiveSideBySide = useSideBySide;
        GraphicsSettings gfx = _ppu.Graphics;

        uint dispCntA = _cpu.Bus.Read32(0x04000000);
        bool dispAHas3d = ((dispCntA >> 16) & 3) == 1 && (dispCntA & 0x0108) == 0x0108;
        bool has3d = _cpu.Bus.Gx.LastFramePolygonCount > 0;
        bool useDirectGpu3d = !useSideBySide && !swapLcd && _recentSwapLcdFrames == 0 && dispAHas3d && has3d;
        float activeZoom = useDirectGpu3d ? (gfx.CameraZoomPercent / 100f) : 1.0f;
        _cpu.Bus.Gx.CameraZoom = activeZoom;
        _input.ActiveCameraZoom = activeZoom;

        if (useDirectGpu3d)
        {
            // GPU renders 3D at full window resolution (720p..1800p / Fullscreen); CPU only renders 2D HUD!
            _ppu.RenderBothScreens(_cpu.Bus, null, transparent3dBackdropOnA: true);
        }
        else
        {
            uint[]? gx3d = _ppu.GetOrRasterize3d(_cpu.Bus);
            _ppu.RenderBothScreens(_cpu.Bus, gx3d, transparent3dBackdropOnA: false);
        }

        uint[] topScreen = swapLcd ? _ppu.FramebufferA : _ppu.FramebufferB;
        uint[] bottomScreen = swapLcd ? _ppu.FramebufferB : _ppu.FramebufferA;

        // Build crisp transparent HUD overlay (optional FPS + Esc Options menu)
        Array.Clear(_hudOverlay);
        if (_input.LidClosed)
            DrawFilledRect(_hudOverlay, PresentWidth, PresentHeight, 8, 24, 110, 14, 0xFFB02020u);
        else if (_input.IsBlowing)
            DrawFilledRect(_hudOverlay, PresentWidth, PresentHeight, 8, 24, 90, 12, 0xFF20A0E0u);

        if (gfx.ShowFps)
        {
            string fpsLabel = $"FPS {(int)Math.Round(_displayFps)} 3D {(int)Math.Round(_display3dFps)}";
            int boxW = fpsLabel.Length * 6 + 10;
            DrawFilledRect(_hudOverlay, PresentWidth, PresentHeight, 6, 6, boxW, 13, 0xFF10141Cu);
            DrawRectBorder(_hudOverlay, PresentWidth, PresentHeight, 6, 6, boxW, 13, 0xFFD4AF37u);
            DrawBitmapText(_hudOverlay, PresentWidth, PresentHeight, 11, 9, fpsLabel, 0xFF80FF80u, 1);
        }

        if (_gfxMenuOpen)
        {
            DrawGraphicsMenu(_hudOverlay, PresentWidth, PresentHeight, 1, gfx);
        }

        uint[]? bottomBack = (useDirectGpu3d && _ppu.HasEngineABackLayers) ? _ppu.FramebufferABack : null;
        bool showMinimap = ShouldShowMinimap(isGameplay3d: useDirectGpu3d, bottomScreen2dOverlay: useDirectGpu3d ? bottomScreen : null, topScreen: topScreen);
        _gpu.RenderFrame(_clientWidth, _clientHeight, _cpu.Bus, bottomScreen, bottomBack, topScreen, _hudOverlay,
            useDirectGpu3d, useSideBySide, showMinimap, _minimapMode == 1, gfx);
    }

    private bool ShouldShowMinimap(bool isGameplay3d, uint[]? bottomScreen2dOverlay, uint[]? topScreen)
    {
        // Hide on logos, 3D title screen, file select, cutscenes, 2D menus, F2 PC menu, or manual hide (M)
        if (!isGameplay3d || _gfxMenuOpen || _minimapMode == 2) return false;

        // Hide automatically when Top Screen is completely blank/uniform (e.g., black screen during ship dialogs/cutscenes!)
        if (topScreen is not null && topScreen.Length > 0)
        {
            uint firstPx = topScreen[0];
            int diffPx = 0;
            for (int i = 1; i < topScreen.Length; i += 8)
            {
                if (topScreen[i] != firstPx && ++diffPx >= 12) break;
            }
            if (diffPx < 12) return false;
        }

        // Hide automatically when hovering mouse over the bottom-right area (so the in-game Menu button is always visible/clickable!)
        int mx = _input.MouseX * PresentWidth / Math.Max(1, _clientWidth);
        int my = _input.MouseY * PresentHeight / Math.Max(1, _clientHeight);
        int mapW = _minimapMode == 1 ? 224 : 144;
        int mapH = _minimapMode == 1 ? 168 : 108;
        if (mx >= PresentWidth - mapW - 16 && my >= PresentHeight - mapH - 16) return false;

        // Hide automatically when an in-game 2D menu/inventory panel covers a large portion (>28%) of the bottom screen
        if (bottomScreen2dOverlay is not null)
        {
            int opaque = 0;
            int total = 0;
            for (int i = 0; i < bottomScreen2dOverlay.Length; i += 16)
            {
                total++;
                if ((bottomScreen2dOverlay[i] >> 24) >= 128) opaque++;
            }
            if (opaque * 100 >= total * 28) return false;
        }

        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0002: // WM_DESTROY
                _running = false;
                PostQuitMessage(0);
                return IntPtr.Zero;
            case 0x0005: // WM_SIZE
                {
                    int cw = (int)(lParam.ToInt64() & 0xFFFF);
                    int ch = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (cw > 0 && ch > 0)
                    {
                        _clientWidth = cw;
                        _clientHeight = ch;
                    }
                    break;
                }
            case 0x0200: // WM_MOUSEMOVE
                _input.MouseX = (short)(lParam.ToInt64() & 0xFFFF);
                _input.MouseY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                break;
            case 0x0201:
                {
                    int mx = (short)(lParam.ToInt64() & 0xFFFF);
                    int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    _input.MouseX = mx;
                    _input.MouseY = my;
                    if (!HandleGraphicsUiClick(mx, my))
                    {
                        _input.LeftMouseDown = true;
                    }
                    break;
                }
            case 0x0202: _input.LeftMouseDown = false; break;
            case 0x0204: _input.RightMouseDown = true; break;
            case 0x0205: _input.RightMouseDown = false; break;
            case 0x0100: // WM_KEYDOWN
                HandleKey((int)wParam, down: true);
                break;
            case 0x0104: // WM_SYSKEYDOWN (Alt+Enter fullscreen toggle)
                if ((int)wParam == 0x0D)
                {
                    _ppu.Graphics.ToggleFullscreen();
                    ApplyFullscreenState();
                    SaveGraphicsConfig();
                    return IntPtr.Zero;
                }
                break;
            case 0x0101: // WM_KEYUP
                HandleKey((int)wParam, down: false);
                break;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ToggleOptionsMenu()
    {
        if (_gfxMenuOpen)
        {
            if (_rebindingControlIndex >= 0)
            {
                _rebindingControlIndex = -1;
                return;
            }
            if (_menuPage != OptionsMenuPage.Main)
            {
                _menuPage = OptionsMenuPage.Main;
                return;
            }
            _gfxMenuOpen = false;
            _input.MenuOpen = false;
        }
        else
        {
            _gfxMenuOpen = true;
            _menuPage = OptionsMenuPage.Main;
            _rebindingControlIndex = -1;
            _input.MenuOpen = true;
            _audioDevices = PH.Runtime.Audio.NdsSoundEngine.EnumerateOutputDevices();
            _micDevices = PcInputController.EnumerateMicrophones();
        }
    }

    private void ApplyRebindKey(int controlIdx, int vk)
    {
        var g = _ppu.Graphics;
        switch (controlIdx)
        {
            case 0: g.KeyMoveUp = vk; break;
            case 1: g.KeyMoveDown = vk; break;
            case 2: g.KeyMoveLeft = vk; break;
            case 3: g.KeyMoveRight = vk; break;
            case 4: g.KeyWalk = vk; break;
            case 5: g.KeyRoll = vk; break;
            case 6: g.KeySlash = vk; break;
            case 7: g.KeySpin = vk; break;
            case 8: g.KeyBlow = vk; break;
            case 9: g.KeyL = vk; break;
            case 10: g.KeyR = vk; break;
            case 11: g.KeyMinimap = vk; break;
            case 12: g.KeyStart = vk; break;
        }
        _rebindingControlIndex = -1;
        SaveGraphicsConfig();
    }

    private void HandleKey(int vk, bool down)
    {
        // Interactive key-rebinding mode inside Controls submenu
        if (_gfxMenuOpen && _menuPage == OptionsMenuPage.Controls && _rebindingControlIndex >= 0)
        {
            if (down)
            {
                if (vk == 0x1B) _rebindingControlIndex = -1; // Esc cancels rebinding
                else ApplyRebindKey(_rebindingControlIndex, vk);
            }
            return;
        }

        // Esc / F2 always navigates/toggles the Options Menu
        if (down && (vk == 0x1B || vk == 0x71))
        {
            ToggleOptionsMenu();
            return;
        }

        var g = _ppu.Graphics;

        // Customizable native PC gameplay controls (plus Arrow keys always supported for movement)
        if (vk == g.KeyMoveUp || vk == 0x26) _input.KeyW = down;
        if (vk == g.KeyMoveLeft || vk == 0x25) _input.KeyA = down;
        if (vk == g.KeyMoveDown || vk == 0x28) _input.KeyS = down;
        if (vk == g.KeyMoveRight || vk == 0x27) _input.KeyD = down;
        if (vk == g.KeyWalk) _input.KeyShift = down;
        if (vk == g.KeyBlow) _input.BlowKeyHeld = down;
        if (vk == g.KeyL) _input.KeyL = down;
        if (vk == g.KeyR) _input.KeyR = down;
        if (vk == g.KeyStart) _input.KeyStart = down;

        if (down)
        {
            if (vk == g.KeyRoll) _input.TriggerRoll();
            else if (vk == g.KeySlash) _input.TriggerSlash();
            else if (vk == g.KeySpin) _input.TriggerSpinAttack();
            else if (vk == g.KeyMinimap)
            {
                _minimapMode = (_minimapMode + 1) % 3;
                _input.ExpandMinimap = _minimapMode == 1;
            }
        }

        switch (vk)
        {
            case 0x08: _input.KeySelect = down; break;  // Backspace
            case 0x09 when down: _input.DualScreenMode = !_input.DualScreenMode; break; // Tab
            case 0x72 when down: // F3: Quick-cycle Graphics Preset
                _ppu.Graphics.CyclePreset(1);
                SaveGraphicsConfig();
                break;
            case 0x73 when down: // F4: Quick-cycle GPU GLSL Shader
                _ppu.Graphics.CycleShaderMode(1);
                SaveGraphicsConfig();
                break;
            case 0xBB when down:
            case 0x6B when down:
                _ppu.Graphics.StepCameraZoom(1);
                SaveGraphicsConfig();
                break;
            case 0xBD when down:
            case 0x6D when down:
                _ppu.Graphics.StepCameraZoom(-1);
                SaveGraphicsConfig();
                break;
            case 0x78 when down: _input.ToggleLid(); break; // F9
            case 0x7A when down: // F11: Toggle Borderless Fullscreen
                _ppu.Graphics.ToggleFullscreen();
                ApplyFullscreenState();
                SaveGraphicsConfig();
                break;
        }
    }

    public static void SaveBmp(string path, uint[] argb, int width, int height)
    {
        int rowStride = width * 4;
        int imgSize = rowStride * height;
        byte[] bmp = new byte[54 + imgSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), -height); // Top-down
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 32);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), imgSize);

        Buffer.BlockCopy(argb, 0, bmp, 54, imgSize);
        File.WriteAllBytes(path, bmp);
    }

    private static void Blit2x(uint[] src, int sw, int sh, uint[] dst, int dw, int dh)
    {
        for (int y = 0; y < sh; y++)
        {
            int sRow = y * sw;
            int dRow0 = (y * 2) * dw;
            int dRow1 = dRow0 + dw;
            for (int x = 0; x < sw; x++)
            {
                uint p = src[sRow + x];
                int dx = x * 2;
                dst[dRow0 + dx] = p;
                dst[dRow0 + dx + 1] = p;
                dst[dRow1 + dx] = p;
                dst[dRow1 + dx + 1] = p;
            }
        }
    }

    private static void BlitScaled(uint[] src, int sw, int sh, uint[] dst, int dw, int dh, int dx, int dy, int rw, int rh)
    {
        for (int y = 0; y < rh; y++)
        {
            int ty = dy + y;
            if ((uint)ty >= (uint)dh) continue;
            int sy = y * sh / rh;
            int sRow = sy * sw;
            int dRow = ty * dw;
            for (int x = 0; x < rw; x++)
            {
                int tx = dx + x;
                if ((uint)tx >= (uint)dw) continue;
                dst[dRow + tx] = src[sRow + (x * sw / rw)];
            }
        }
    }

    private static void BlitScaledAlphaOverlay(uint[] src, int sw, int sh, uint[] dst, int dw, int dh, int dx, int dy, int rw, int rh)
    {
        for (int y = 0; y < rh; y++)
        {
            int ty = dy + y;
            if ((uint)ty >= (uint)dh) continue;
            int sy = y * sh / rh;
            int sRow = sy * sw;
            int dRow = ty * dw;
            for (int x = 0; x < rw; x++)
            {
                int tx = dx + x;
                if ((uint)tx >= (uint)dw) continue;
                uint px = src[sRow + (x * sw / rw)];
                int a = (int)(px >> 24);
                if (a == 0) continue;
                if (a >= 250)
                {
                    dst[dRow + tx] = px;
                }
                else
                {
                    uint bg = dst[dRow + tx];
                    int invA = 255 - a;
                    int r = (((int)((px >> 16) & 0xFF) * a) + ((int)((bg >> 16) & 0xFF) * invA)) >> 8;
                    int g = (((int)((px >> 8) & 0xFF) * a) + ((int)((bg >> 8) & 0xFF) * invA)) >> 8;
                    int b = (((int)(px & 0xFF) * a) + ((int)(bg & 0xFF) * invA)) >> 8;
                    dst[dRow + tx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                }
            }
        }
    }

    private static void DrawRectBorder(uint[] fb, int w, int h, int x, int y, int rw, int rh, uint color)
    {
        for (int i = 0; i < rw; i++)
        {
            Plot(fb, w, h, x + i, y, color);
            Plot(fb, w, h, x + i, y + rh - 1, color);
        }
        for (int j = 0; j < rh; j++)
        {
            Plot(fb, w, h, x, y + j, color);
            Plot(fb, w, h, x + rw - 1, y + j, color);
        }
    }

    private bool HandleGraphicsUiClick(int winX, int winY)
    {
        // Convert current client window coords to 640x360 logical HUD coords
        int px = winX * PresentWidth / Math.Max(1, _clientWidth);
        int py = winY * PresentHeight / Math.Max(1, _clientHeight);

        if (!_gfxMenuOpen) return false;

        int menuH = CurrentMenuH;
        // Click outside menu closes it (or cancels rebinding) and consumes the click
        if (px < MenuX || px >= MenuX + MenuW || py < MenuY || py >= MenuY + menuH)
        {
            _rebindingControlIndex = -1;
            _gfxMenuOpen = false;
            _input.MenuOpen = false;
            return true;
        }

        int relY = py - (MenuY + MenuHeaderH);
        if (relY >= 0)
        {
            int row = relY / MenuRowH;
            switch (_menuPage)
            {
                case OptionsMenuPage.Main:
                    switch (row)
                    {
                        case 0: _gfxMenuOpen = false; _input.MenuOpen = false; break;
                        case 1: _menuPage = OptionsMenuPage.Graphics; break;
                        case 2: _menuPage = OptionsMenuPage.Controls; _rebindingControlIndex = -1; break;
                        case 3:
                            _audioDevices = PH.Runtime.Audio.NdsSoundEngine.EnumerateOutputDevices();
                            _micDevices = PcInputController.EnumerateMicrophones();
                            _menuPage = OptionsMenuPage.Audio;
                            break;
                        case 4: _running = false; break;
                    }
                    break;

                case OptionsMenuPage.Graphics:
                    switch (row)
                    {
                        case 0: _ppu.Graphics.CyclePreset(1); SaveGraphicsConfig(); break;
                        case 1: _ppu.Graphics.ToggleFullscreen(); ApplyFullscreenState(); SaveGraphicsConfig(); break;
                        case 2:
                            _ppu.Graphics.CycleOutputResolution();
                            if (!_ppu.Graphics.Fullscreen) ApplyWindowResolution();
                            SaveGraphicsConfig();
                            break;
                        case 3: _ppu.Graphics.ToggleResolutionScale(); SaveGraphicsConfig(); break;
                        case 4: _ppu.Graphics.CycleCameraZoom(1); SaveGraphicsConfig(); break;
                        case 5: _ppu.Graphics.CycleShaderMode(1); SaveGraphicsConfig(); break;
                        case 6: _ppu.Graphics.CycleShadows(1); SaveGraphicsConfig(); break;
                        case 7: _ppu.Graphics.ToggleBilinearFilter(); SaveGraphicsConfig(); break;
                        case 8: _ppu.Graphics.ToggleEnhancedLighting(); SaveGraphicsConfig(); break;
                        case 9: _ppu.Graphics.ToggleBloom(); SaveGraphicsConfig(); break;
                        case 10: _ppu.Graphics.ToggleShowFps(); SaveGraphicsConfig(); break;
                        case 11: _menuPage = OptionsMenuPage.Main; break;
                    }
                    break;

                case OptionsMenuPage.Controls:
                    if (row is >= 0 and <= 12)
                    {
                        _rebindingControlIndex = (_rebindingControlIndex == row) ? -1 : row;
                    }
                    else if (row == 13)
                    {
                        _rebindingControlIndex = -1;
                        _ppu.Graphics.ResetDefaultControls();
                        SaveGraphicsConfig();
                    }
                    else if (row == 14)
                    {
                        _rebindingControlIndex = -1;
                        _menuPage = OptionsMenuPage.Main;
                    }
                    break;

                case OptionsMenuPage.Audio:
                    switch (row)
                    {
                        case 0:
                            _ppu.Graphics.CycleMasterVolume();
                            _cpu.Bus.Sound.MasterVolume = _ppu.Graphics.MasterVolumePercent * 127 / 100;
                            SaveGraphicsConfig();
                            break;
                        case 1:
                            CycleAudioOutputDevice();
                            SaveGraphicsConfig();
                            break;
                        case 2:
                            CycleMicrophoneDevice();
                            SaveGraphicsConfig();
                            break;
                        case 3:
                            _menuPage = OptionsMenuPage.Main;
                            break;
                    }
                    break;
            }
        }
        return true;
    }

    private void CycleAudioOutputDevice()
    {
        if (_audioDevices.Count == 0) _audioDevices = PH.Runtime.Audio.NdsSoundEngine.EnumerateOutputDevices();
        int idx = _audioDevices.FindIndex(d => d.Id == _ppu.Graphics.AudioOutputDeviceId);
        int next = (idx + 1) % _audioDevices.Count;
        int devId = _audioDevices[next].Id;
        _ppu.Graphics.AudioOutputDeviceId = devId;
        _cpu.Bus.Sound.SetOutputDevice(devId);
    }

    private void CycleMicrophoneDevice()
    {
        if (_micDevices.Count == 0) _micDevices = PcInputController.EnumerateMicrophones();
        int idx = _micDevices.FindIndex(d => d.Id == _ppu.Graphics.MicInputDeviceId);
        int next = (idx + 1) % _micDevices.Count;
        int devId = _micDevices[next].Id;
        _ppu.Graphics.MicInputDeviceId = devId;
        _input.SetMicrophoneDevice(devId);
    }

    private string GetSelectedDeviceName(List<(int Id, string Name)> list, int id)
    {
        foreach (var d in list)
        {
            if (d.Id == id) return TruncateLabel(d.Name, 24);
        }
        return "PREDETERMINADO";
    }

    private static string TruncateLabel(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return "PREDETERMINADO";
        return text.Length <= maxLen ? text : text[..(maxLen - 2)] + "..";
    }

    private void ApplyFullscreenState()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool wantFs = _ppu.Graphics.Fullscreen;
        if (wantFs == _isFullscreenApplied) return;

        if (wantFs)
        {
            GetWindowRect(_hwnd, out _savedWindowedRect);
            SetWindowLongPtr(_hwnd, -16 /* GWL_STYLE */, new IntPtr(unchecked((int)0x90000000u))); // WS_POPUP | WS_VISIBLE
            IntPtr hMon = MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                int mw = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int mh = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                SetWindowPos(_hwnd, IntPtr.Zero, mi.rcMonitor.Left, mi.rcMonitor.Top, mw, mh, 0x0020 | 0x0040); // SWP_FRAMECHANGED | SWP_SHOWWINDOW
                _clientWidth = mw;
                _clientHeight = mh;
            }
            _isFullscreenApplied = true;
        }
        else
        {
            SetWindowLongPtr(_hwnd, -16 /* GWL_STYLE */, new IntPtr(0x10CF0000)); // WS_OVERLAPPEDWINDOW | WS_VISIBLE
            _isFullscreenApplied = false;
            var (w, h) = _ppu.Graphics.WindowDimensions;
            var rect = new Rect { Left = 0, Top = 0, Right = w, Bottom = h };
            AdjustWindowRect(ref rect, 0x10CF0000, false);
            int outerW = rect.Right - rect.Left;
            int outerH = rect.Bottom - rect.Top;
            SetWindowPos(_hwnd, IntPtr.Zero, _savedWindowedRect.Left, _savedWindowedRect.Top, outerW, outerH, 0x0020 | 0x0040);
            _clientWidth = w;
            _clientHeight = h;
        }
    }

    private void ApplyWindowResolution()
    {
        if (_hwnd == IntPtr.Zero || _isFullscreenApplied) return;
        var (w, h) = _ppu.Graphics.WindowDimensions;
        var rect = new Rect { Left = 0, Top = 0, Right = w, Bottom = h };
        AdjustWindowRect(ref rect, 0x10CF0000, false);
        int outerW = rect.Right - rect.Left;
        int outerH = rect.Bottom - rect.Top;
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, outerW, outerH, 0x0002 | 0x0004 | 0x0010); // SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
        _clientWidth = w;
        _clientHeight = h;
    }

    private void SaveGraphicsConfig()
    {
        if (!string.IsNullOrEmpty(_gfxConfigPath))
        {
            _ppu.Graphics.Save(_gfxConfigPath);
        }
    }

    private void DrawGraphicsMenu(uint[] fb, int pw, int ph, int s, GraphicsSettings gfx)
    {
        int menuH = CurrentMenuH;
        string headerTitle = _menuPage switch
        {
            OptionsMenuPage.Graphics => "OPCIONES > GRAFICOS Y VIDEO",
            OptionsMenuPage.Controls => "OPCIONES > CONTROLES PC",
            OptionsMenuPage.Audio => "OPCIONES > AUDIO Y MIC",
            _ => "MENU DE OPCIONES (ESC)"
        };

        // Translucent dark navy panel with Zelda gold border
        DrawTranslucentRect(fb, pw, ph, MenuX * s, MenuY * s, MenuW * s, menuH * s, 0xFF0E1422u, 232);
        DrawRectBorder(fb, pw, ph, MenuX * s, MenuY * s, MenuW * s, menuH * s, 0xFFD4AF37u);
        DrawFilledRect(fb, pw, ph, (MenuX + 1) * s, (MenuY + 1) * s, (MenuW - 2) * s, (MenuHeaderH - 1) * s, 0xFF1D2940u);
        DrawBitmapText(fb, pw, ph, (MenuX + 8) * s, (MenuY + 5) * s, headerTitle, 0xFFFFE080u, s);

        int hoverPx = _input.MouseX * PresentWidth / Math.Max(1, _clientWidth);
        int hoverPy = _input.MouseY * PresentHeight / Math.Max(1, _clientHeight);

        (string Label, string Value, uint ValColor)[] rows;
        string footerHint;
        int dangerRow = -1;

        switch (_menuPage)
        {
            case OptionsMenuPage.Graphics:
                rows =
                [
                    ("PRESET", $"< {gfx.PresetDisplayName} >", 0xFF80FF80u),
                    ("PANTALLA", gfx.Fullscreen ? "COMPLETA (F11)" : "VENTANA", gfx.Fullscreen ? 0xFF80E8FFu : 0xFFE0E0E0u),
                    ("VENTANA", gfx.OutputResolutionDisplayName, 0xFFFFE080u),
                    ("RES 3D", gfx.ResolutionDisplayName, gfx.ResolutionScale >= 2 ? 0xFF80E8FFu : 0xFFE0E0E0u),
                    ("CAMARA", gfx.CameraZoomDisplayName, gfx.CameraZoomPercent > 100 ? 0xFF80FF80u : 0xFFE0E0E0u),
                    ("SHADER", gfx.ShaderDisplayName, gfx.ShaderMode != GpuShaderMode.Off ? 0xFFFFB0FFu : 0xFFE0E0E0u),
                    ("SOMBRAS", gfx.ShadowsDisplayName, gfx.Shadows != ShadowQuality.Native ? 0xFF80E8FFu : 0xFFE0E0E0u),
                    ("FILTRO", gfx.BilinearFilter ? "SUAVE HD" : "PIXEL NATIVO", gfx.BilinearFilter ? 0xFF80E8FFu : 0xFFE0E0E0u),
                    ("LUZ HD", gfx.EnhancedLighting ? "ON" : "OFF", gfx.EnhancedLighting ? 0xFF80FF80u : 0xFFA0A8B8u),
                    ("BLOOM", gfx.Bloom ? "ON" : "OFF", gfx.Bloom ? 0xFF80FF80u : 0xFFA0A8B8u),
                    ("VER FPS", gfx.ShowFps ? "ON" : "OFF", gfx.ShowFps ? 0xFF80FF80u : 0xFFA0A8B8u),
                    ("< VOLVER", "MENU PRINCIPAL", 0xFFFFE080u)
                ];
                footerHint = "CLICK: CAMBIAR  ESC: VOLVER";
                break;

            case OptionsMenuPage.Controls:
                string KeyLabel(int idx, int vk) => _rebindingControlIndex == idx ? "[PULSA TECLA...]" : GraphicsSettings.FormatKeyName(vk);
                uint KeyCol(int idx) => _rebindingControlIndex == idx ? 0xFFFFE060u : 0xFF80E8FFu;
                rows =
                [
                    ("ARRIBA", KeyLabel(0, gfx.KeyMoveUp), KeyCol(0)),
                    ("ABAJO", KeyLabel(1, gfx.KeyMoveDown), KeyCol(1)),
                    ("IZQUIERDA", KeyLabel(2, gfx.KeyMoveLeft), KeyCol(2)),
                    ("DERECHA", KeyLabel(3, gfx.KeyMoveRight), KeyCol(3)),
                    ("CAMINAR", KeyLabel(4, gfx.KeyWalk), KeyCol(4)),
                    ("RODAR", KeyLabel(5, gfx.KeyRoll), KeyCol(5)),
                    ("ESPADA", KeyLabel(6, gfx.KeySlash), KeyCol(6)),
                    ("GIRO", KeyLabel(7, gfx.KeySpin), KeyCol(7)),
                    ("SOPLAR", KeyLabel(8, gfx.KeyBlow), KeyCol(8)),
                    ("BOTON L", KeyLabel(9, gfx.KeyL), KeyCol(9)),
                    ("BOTON R", KeyLabel(10, gfx.KeyR), KeyCol(10)),
                    ("MINIMAPA", KeyLabel(11, gfx.KeyMinimap), KeyCol(11)),
                    ("START", KeyLabel(12, gfx.KeyStart), KeyCol(12)),
                    ("RESTAURAR", "POR DEFECTO", 0xFFFFB080u),
                    ("< VOLVER", "MENU PRINCIPAL", 0xFFFFE080u)
                ];
                footerHint = _rebindingControlIndex >= 0 ? "PULSA UNA TECLA (ESC: CANCELAR)" : "CLICK EN TECLA PARA CAMBIAR  ESC: VOLVER";
                break;

            case OptionsMenuPage.Audio:
                string audioName = GetSelectedDeviceName(_audioDevices, gfx.AudioOutputDeviceId);
                string micName = GetSelectedDeviceName(_micDevices, gfx.MicInputDeviceId);
                rows =
                [
                    ("VOLUMEN", gfx.MasterVolumePercent == 0 ? "MUTE" : $"{gfx.MasterVolumePercent}", gfx.MasterVolumePercent > 0 ? 0xFF80FF80u : 0xFFFF8080u),
                    ("AUDIO", audioName, 0xFFFFE080u),
                    ("MIC", micName, 0xFF80E8FFu),
                    ("< VOLVER", "MENU PRINCIPAL", 0xFFFFE080u)
                ];
                footerHint = "CLICK: CAMBIAR  ESC: VOLVER";
                break;

            default:
                rows =
                [
                    ("REANUDAR", "VOLVER AL JUEGO", 0xFF80FF80u),
                    ("GRAFICOS", $"VIDEO Y FPS ({gfx.PresetDisplayName}) >", 0xFF80E8FFu),
                    ("CONTROLES", "TECLAS WASD / ACCIONES >", 0xFFFFE080u),
                    ("AUDIO", "VOLUMEN Y MICROFONO >", 0xFFFFB0FFu),
                    ("SALIR", "CERRAR JUEGO", 0xFFFF8080u)
                ];
                dangerRow = 4;
                footerHint = "ESC: CERRAR  F3: PRESET  F11: PANTALLA";
                break;
        }

        for (int i = 0; i < rows.Length; i++)
        {
            int ry = MenuY + MenuHeaderH + i * MenuRowH;
            bool hovered = hoverPx >= MenuX + 2 && hoverPx < MenuX + MenuW - 2 && hoverPy >= ry && hoverPy < ry + MenuRowH;
            bool isRebindingThis = _menuPage == OptionsMenuPage.Controls && _rebindingControlIndex == i;
            if (hovered || isRebindingThis)
            {
                uint hl = i == dangerRow ? 0xFF5A2028u : (isRebindingThis ? 0xFF4A3D18u : 0xFF283A5Cu);
                DrawFilledRect(fb, pw, ph, (MenuX + 2) * s, (ry + 1) * s, (MenuW - 4) * s, (MenuRowH - 2) * s, hl);
            }
            DrawBitmapText(fb, pw, ph, (MenuX + 8) * s, (ry + 4) * s, rows[i].Label, 0xFFD8E0F0u, s);
            DrawBitmapText(fb, pw, ph, (MenuX + 76) * s, (ry + 4) * s, rows[i].Value, rows[i].ValColor, s);
        }

        int footY = MenuY + MenuHeaderH + rows.Length * MenuRowH + 4;
        DrawBitmapText(fb, pw, ph, (MenuX + 8) * s, footY * s, footerHint, 0xFF98A8C0u, s);
    }

    private static void BlitFrame(uint[] src, int sw, int sh, uint[] dst, int dw, int dh, int dx, int dy, int rw, int rh, bool bilinear)
    {
        if (bilinear)
        {
            BlitScaledBilinear(src, sw, sh, dst, dw, dh, dx, dy, rw, rh);
        }
        else
        {
            BlitScaled(src, sw, sh, dst, dw, dh, dx, dy, rw, rh);
        }
    }

    private static void BlitScaledBilinear(uint[] src, int sw, int sh, uint[] dst, int dw, int dh, int dx, int dy, int rw, int rh)
    {
        int maxSx = sw - 1;
        int maxSy = sh - 1;
        int stepX = ((sw - 1) << 16) / Math.Max(1, rw - 1);
        int stepY = ((sh - 1) << 16) / Math.Max(1, rh - 1);

        for (int y = 0; y < rh; y++)
        {
            int ty = dy + y;
            if ((uint)ty >= (uint)dh) continue;

            int fy = y * stepY;
            int sy0 = fy >> 16;
            int sy1 = sy0 < maxSy ? sy0 + 1 : maxSy;
            int wy = (fy >> 8) & 0xFF;
            int iwy = 256 - wy;

            int sRow0 = sy0 * sw;
            int sRow1 = sy1 * sw;
            int dRow = ty * dw;
            int fx = 0;

            for (int x = 0; x < rw; x++, fx += stepX)
            {
                int tx = dx + x;
                if ((uint)tx >= (uint)dw) continue;

                int sx0 = fx >> 16;
                int sx1 = sx0 < maxSx ? sx0 + 1 : maxSx;
                int wx = (fx >> 8) & 0xFF;
                int iwx = 256 - wx;

                uint c00 = src[sRow0 + sx0];
                uint c10 = src[sRow0 + sx1];
                uint c01 = src[sRow1 + sx0];
                uint c11 = src[sRow1 + sx1];

                int r0 = (((int)((c00 >> 16) & 0xFF) * iwx) + ((int)((c10 >> 16) & 0xFF) * wx)) >> 8;
                int g0 = (((int)((c00 >> 8) & 0xFF) * iwx) + ((int)((c10 >> 8) & 0xFF) * wx)) >> 8;
                int b0 = (((int)(c00 & 0xFF) * iwx) + ((int)(c10 & 0xFF) * wx)) >> 8;

                int r1 = (((int)((c01 >> 16) & 0xFF) * iwx) + ((int)((c11 >> 16) & 0xFF) * wx)) >> 8;
                int g1 = (((int)((c01 >> 8) & 0xFF) * iwx) + ((int)((c11 >> 8) & 0xFF) * wx)) >> 8;
                int b1 = (((int)(c01 & 0xFF) * iwx) + ((int)(c11 & 0xFF) * wx)) >> 8;

                int r = (r0 * iwy + r1 * wy) >> 8;
                int g = (g0 * iwy + g1 * wy) >> 8;
                int b = (b0 * iwy + b1 * wy) >> 8;

                dst[dRow + tx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }
    }

    private static void DrawTranslucentRect(uint[] fb, int w, int h, int x, int y, int rw, int rh, uint color, int alpha)
    {
        int sr = (int)((color >> 16) & 0xFF);
        int sg = (int)((color >> 8) & 0xFF);
        int sb = (int)(color & 0xFF);
        int invA = 255 - alpha;
        for (int j = 0; j < rh; j++)
        {
            int py = y + j;
            if ((uint)py >= (uint)h) continue;
            int row = py * w;
            for (int i = 0; i < rw; i++)
            {
                int px = x + i;
                if ((uint)px >= (uint)w) continue;
                uint bg = fb[row + px];
                int r = (sr * alpha + ((int)((bg >> 16) & 0xFF) * invA)) >> 8;
                int g = (sg * alpha + ((int)((bg >> 8) & 0xFF) * invA)) >> 8;
                int b = (sb * alpha + ((int)(bg & 0xFF) * invA)) >> 8;
                fb[row + px] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }
    }

    private static void DrawFilledRect(uint[] fb, int w, int h, int x, int y, int rw, int rh, uint color)
    {
        for (int j = 0; j < rh; j++)
            for (int i = 0; i < rw; i++)
                Plot(fb, w, h, x + i, y + j, color);
    }

    private static void DrawBitmapText(uint[] fb, int w, int h, int x, int y, string text, uint color, int scale = 1)
    {
        foreach (char rawCh in text)
        {
            char ch = char.ToUpperInvariant(rawCh);
            byte[] rows = ch switch
            {
                '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
                '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
                '2' => [0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F],
                '3' => [0x0E, 0x11, 0x01, 0x06, 0x01, 0x11, 0x0E],
                '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
                '5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
                '6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
                '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
                '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
                '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
                'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
                'B' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
                'C' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
                'D' => [0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E],
                'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
                'F' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
                'G' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
                'H' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
                'I' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
                'J' => [0x01, 0x01, 0x01, 0x01, 0x11, 0x11, 0x0E],
                'K' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
                'L' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
                'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
                'N' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
                'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
                'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
                'Q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
                'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
                'S' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
                'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
                'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
                'V' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
                'W' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
                'X' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
                'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
                'Z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
                ':' => [0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00],
                '/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
                '(' => [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
                ')' => [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
                '<' => [0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02],
                '>' => [0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08],
                '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
                '.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
                _ => [0, 0, 0, 0, 0, 0, 0]
            };
            for (int ry = 0; ry < 7; ry++)
            {
                byte bits = rows[ry];
                for (int rx = 0; rx < 5; rx++)
                {
                    if ((bits & (1 << (4 - rx))) != 0)
                    {
                        if (scale == 1)
                        {
                            Plot(fb, w, h, x + rx, y + ry, color);
                        }
                        else
                        {
                            for (int sy = 0; sy < scale; sy++)
                                for (int sx = 0; sx < scale; sx++)
                                    Plot(fb, w, h, x + rx * scale + sx, y + ry * scale + sy, color);
                        }
                    }
                }
            }
            x += 6 * scale;
        }
    }

    private static void Plot(uint[] fb, int w, int h, int x, int y, uint c)
    {
        if ((uint)x < (uint)w && (uint)y < (uint)h) fb[y * w + x] = c;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int ptX, ptY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize; public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool AdjustWindowRect(ref Rect lpRect, uint dwStyle, bool bMenu);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PeekMessage(out Msg msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr hwnd, string lpString);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
    [DllImport("gdi32.dll")] private static extern int StretchDIBits(IntPtr hdc, int xD, int yD, int wD, int hD, int xS, int yS, int wS, int hS, IntPtr bits, ref BitmapInfoHeader bmi, uint usage, uint rop);
}
