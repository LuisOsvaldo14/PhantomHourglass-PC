using System.Runtime.InteropServices;
using System.Text;
using PH.RomTools.Nds;
using PH.Runtime.Video;

namespace PH.Runtime.Platform;

/// <summary>
/// Native Windows PC Launcher for Phantom Hourglass (Zero external dependencies).
/// Supports Drag & Drop of a .nds ROM or folder, remembers the ROM path in graphics.cfg,
/// lets the player pick any of the 5 European (AZEP) languages, configure graphics & Show FPS,
/// and click JUGAR to launch the game.
/// </summary>
public sealed class LauncherWindow
{
    private const int WinW = 780;
    private const int WinH = 570;

    private readonly GraphicsSettings _gfx;
    private readonly string _configPath;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private WndProcDelegate? _wndProc;

    private string _selectedRomPath = "";
    private string _romStatusText = "Arrastra tu carpeta o archivo .nds aqui (o usa los botones)";
    private bool _romValid;

    private int _mouseX = -1;
    private int _mouseY = -1;
    private bool _done;
    private bool _launchConfirmed;

    private readonly List<UiButton> _buttons = new();

    private readonly record struct UiButton(string Id, int X, int Y, int W, int H, string Label, string Value, uint AccentRgb, bool Enabled = true);

    public LauncherWindow(GraphicsSettings gfx, string configPath, string? initialRomPath)
    {
        _gfx = gfx;
        _configPath = configPath;
        if (!string.IsNullOrWhiteSpace(initialRomPath))
        {
            TryAssignRomOrFolder(initialRomPath);
        }
    }

    public bool ShowDialog(out string resolvedRomPath)
    {
        resolvedRomPath = "";
        if (!OperatingSystem.IsWindows())
        {
            resolvedRomPath = _selectedRomPath;
            return _romValid;
        }

        _wndProc = WndProc;
        string className = "PH_PC_Launcher_Wnd";
        _hIcon = LoadAppIcon();

        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            style = 0x0003,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            hIcon = _hIcon,
            hIconSm = _hIcon,
            hCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)),
            lpszClassName = className
        };
        RegisterClassEx(ref wc);

        var rect = new Rect { Left = 0, Top = 0, Right = WinW, Bottom = WinH };
        uint style = 0x10C80000u; // WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_VISIBLE
        AdjustWindowRect(ref rect, style, false);
        int outerW = rect.Right - rect.Left;
        int outerH = rect.Bottom - rect.Top;
        int screenW = GetSystemMetrics(0);
        int screenH = GetSystemMetrics(1);
        int posX = Math.Max(20, (screenW - outerW) / 2);
        int posY = Math.Max(20, (screenH - outerH) / 2);

        _hwnd = CreateWindowEx(
            0x00000010u, // WS_EX_ACCEPTFILES (Drag & Drop!)
            className,
            "The Legend of Zelda: Phantom Hourglass PC — Launcher",
            style,
            posX, posY, outerW, outerH,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero) return false;

        DragAcceptFiles(_hwnd, true);
        ShowWindow(_hwnd, 5);
        UpdateWindow(_hwnd);

        while (!_done && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_launchConfirmed && _romValid)
        {
            _gfx.RomPath = _selectedRomPath;
            _gfx.Save(_configPath);
            resolvedRomPath = _selectedRomPath;
            return true;
        }
        return false;
    }

    public static IntPtr LoadAppIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ph_icon.ico");
            if (!File.Exists(iconPath))
            {
                iconPath = Path.Combine(Directory.GetCurrentDirectory(), "src", "PH.Runtime", "Assets", "ph_icon.ico");
            }
            if (File.Exists(iconPath))
            {
                return LoadImageW(IntPtr.Zero, iconPath, 1 /* IMAGE_ICON */, 0, 0, 0x0010 /* LR_LOADFROMFILE */ | 0x0040 /* LR_DEFAULTSIZE */);
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    public static string? ResolveRomFromPathOrFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path) && path.EndsWith(".nds", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(path);
        }
        if (Directory.Exists(path))
        {
            // Prefer European AZEP ROM if multiple .nds exist
            var files = Directory.GetFiles(path, "*.nds", SearchOption.TopDirectoryOnly);
            if (files.Length == 0)
            {
                files = Directory.GetFiles(path, "*.nds", SearchOption.AllDirectories);
            }
            foreach (string f in files)
            {
                try
                {
                    var rom = NdsRom.Load(f);
                    if (rom.Header.GameCode == "AZEP") return Path.GetFullPath(f);
                }
                catch { }
            }
            if (files.Length > 0) return Path.GetFullPath(files[0]);
        }
        return null;
    }

    private bool TryAssignRomOrFolder(string path)
    {
        string? resolved = ResolveRomFromPathOrFolder(path);
        if (resolved is null)
        {
            _romValid = false;
            _selectedRomPath = "";
            _romStatusText = "No se encontro un archivo .nds valido en esa ruta.";
            return false;
        }

        try
        {
            var rom = NdsRom.Load(resolved);
            _selectedRomPath = resolved;
            _romValid = true;
            string code = rom.Header.GameCode;
            string title = rom.Header.GameTitle.Trim();
            _romStatusText = $"{code} ({title}) — {Path.GetFileName(resolved)}";
            _gfx.RomPath = resolved;
            _gfx.Save(_configPath);
            return true;
        }
        catch
        {
            _romValid = false;
            _selectedRomPath = "";
            _romStatusText = "El archivo .nds seleccionado no es valido o esta danado.";
            return false;
        }
    }

    private void RebuildLayout()
    {
        _buttons.Clear();

        // ROM action buttons
        _buttons.Add(new UiButton("pick_folder", 28, 134, 178, 30, "CARPETA ROM...", "", 0xD4AF37u));
        _buttons.Add(new UiButton("pick_file", 216, 134, 168, 30, "ARCHIVO .NDS...", "", 0x80E8FFu));

        // 5 European AZEP Languages
        (GameLanguage Lang, string Name)[] langs =
        [
            (GameLanguage.Spanish, "ESPANOL"),
            (GameLanguage.English, "ENGLISH"),
            (GameLanguage.French, "FRANCAIS"),
            (GameLanguage.German, "DEUTSCH"),
            (GameLanguage.Italian, "ITALIANO")
        ];
        int lx = 28;
        int lw = 138;
        for (int i = 0; i < langs.Length; i++)
        {
            bool active = _gfx.Language == langs[i].Lang;
            _buttons.Add(new UiButton($"lang_{langs[i].Lang}", lx + i * (lw + 8), 206, lw, 30, langs[i].Name, active ? "*" : "", active ? 0x80FF80u : 0x586880u));
        }

        // 2-column Graphics & Audio Options
        int col1X = 28, col2X = 400, colW = 352, rowH = 30, rowGap = 6, startY = 274;
        _buttons.Add(new UiButton("preset", col1X, startY + 0 * (rowH + rowGap), colW, rowH, "PRESET GRAFICO", _gfx.PresetDisplayName, 0x80FF80u));
        _buttons.Add(new UiButton("fullscreen", col1X, startY + 1 * (rowH + rowGap), colW, rowH, "PANTALLA", _gfx.Fullscreen ? "COMPLETA (F11)" : "VENTANA", 0x80E8FFu));
        _buttons.Add(new UiButton("win_res", col1X, startY + 2 * (rowH + rowGap), colW, rowH, "RESOLUCION", _gfx.OutputResolutionDisplayName, 0xFFE080u));
        _buttons.Add(new UiButton("res_3d", col1X, startY + 3 * (rowH + rowGap), colW, rowH, "ESCALA 3D", _gfx.ResolutionDisplayName, 0x80E8FFu));
        _buttons.Add(new UiButton("shadows", col1X, startY + 4 * (rowH + rowGap), colW, rowH, "SOMBRAS GPU", _gfx.ShadowsDisplayName, 0x80E8FFu));
        _buttons.Add(new UiButton("shader", col1X, startY + 5 * (rowH + rowGap), colW, rowH, "SHADER GPU", _gfx.ShaderDisplayName, 0xFFB0FFu));

        _buttons.Add(new UiButton("filter", col2X, startY + 0 * (rowH + rowGap), colW, rowH, "FILTRO 3D", _gfx.BilinearFilter ? "SUAVE HD" : "PIXEL NATIVO", 0x80E8FFu));
        _buttons.Add(new UiButton("lighting", col2X, startY + 1 * (rowH + rowGap), colW, rowH, "ILUMINACION HD", _gfx.EnhancedLighting ? "ON" : "OFF", _gfx.EnhancedLighting ? 0x80FF80u : 0x90A0B8u));
        _buttons.Add(new UiButton("bloom", col2X, startY + 2 * (rowH + rowGap), colW, rowH, "BLOOM", _gfx.Bloom ? "ON" : "OFF", _gfx.Bloom ? 0x80FF80u : 0x90A0B8u));
        _buttons.Add(new UiButton("cam_zoom", col2X, startY + 3 * (rowH + rowGap), colW, rowH, "CAMARA", _gfx.CameraZoomDisplayName, 0x80FF80u));
        _buttons.Add(new UiButton("show_fps", col2X, startY + 4 * (rowH + rowGap), colW, rowH, "MOSTRAR FPS", _gfx.ShowFps ? "ON" : "OFF", _gfx.ShowFps ? 0x80FF80u : 0x90A0B8u));
        _buttons.Add(new UiButton("volume", col2X, startY + 5 * (rowH + rowGap), colW, rowH, "VOLUMEN", _gfx.MasterVolumePercent == 0 ? "MUTE" : $"{_gfx.MasterVolumePercent}%", 0xFFE080u));

        // Bottom primary buttons
        _buttons.Add(new UiButton("play", 494, 506, 258, 42, "JUGAR", "", 0xD4AF37u, _romValid));
        _buttons.Add(new UiButton("exit", 28, 512, 130, 34, "SALIR", "", 0xFF7070u));
    }

    private void HandleButtonClick(string id)
    {
        switch (id)
        {
            case "pick_folder":
                {
                    string? folder = PickFolderDialog(_hwnd, "Selecciona la carpeta donde esta tu ROM .nds de Phantom Hourglass");
                    if (!string.IsNullOrWhiteSpace(folder)) TryAssignRomOrFolder(folder);
                    break;
                }
            case "pick_file":
                {
                    string? file = PickNdsFileDialog(_hwnd);
                    if (!string.IsNullOrWhiteSpace(file)) TryAssignRomOrFolder(file);
                    break;
                }
            case "lang_Spanish": _gfx.Language = GameLanguage.Spanish; _gfx.Save(_configPath); break;
            case "lang_English": _gfx.Language = GameLanguage.English; _gfx.Save(_configPath); break;
            case "lang_French": _gfx.Language = GameLanguage.French; _gfx.Save(_configPath); break;
            case "lang_German": _gfx.Language = GameLanguage.German; _gfx.Save(_configPath); break;
            case "lang_Italian": _gfx.Language = GameLanguage.Italian; _gfx.Save(_configPath); break;
            case "preset": _gfx.CyclePreset(1); _gfx.Save(_configPath); break;
            case "fullscreen": _gfx.ToggleFullscreen(); _gfx.Save(_configPath); break;
            case "win_res": _gfx.CycleOutputResolution(); _gfx.Save(_configPath); break;
            case "res_3d": _gfx.ToggleResolutionScale(); _gfx.Save(_configPath); break;
            case "shadows": _gfx.CycleShadows(1); _gfx.Save(_configPath); break;
            case "shader": _gfx.CycleShaderMode(1); _gfx.Save(_configPath); break;
            case "filter": _gfx.ToggleBilinearFilter(); _gfx.Save(_configPath); break;
            case "lighting": _gfx.ToggleEnhancedLighting(); _gfx.Save(_configPath); break;
            case "bloom": _gfx.ToggleBloom(); _gfx.Save(_configPath); break;
            case "cam_zoom": _gfx.CycleCameraZoom(1); _gfx.Save(_configPath); break;
            case "show_fps": _gfx.ToggleShowFps(); _gfx.Save(_configPath); break;
            case "volume": _gfx.CycleMasterVolume(); _gfx.Save(_configPath); break;
            case "play":
                if (_romValid)
                {
                    _launchConfirmed = true;
                    _done = true;
                }
                break;
            case "exit":
                _launchConfirmed = false;
                _done = true;
                break;
        }
        InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0002: // WM_DESTROY
                _done = true;
                return IntPtr.Zero;
            case 0x0010: // WM_CLOSE
                _launchConfirmed = false;
                _done = true;
                return IntPtr.Zero;
            case 0x0233: // WM_DROPFILES (Drag & Drop .nds file or folder!)
                {
                    var sb = new StringBuilder(1024);
                    uint count = DragQueryFileW(wParam, 0xFFFFFFFFu, null, 0);
                    for (uint i = 0; i < count; i++)
                    {
                        sb.Clear();
                        if (DragQueryFileW(wParam, i, sb, (uint)sb.Capacity) > 0)
                        {
                            if (TryAssignRomOrFolder(sb.ToString())) break;
                        }
                    }
                    DragFinish(wParam);
                    InvalidateRect(hwnd, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
            case 0x0200: // WM_MOUSEMOVE
                _mouseX = (short)(lParam.ToInt64() & 0xFFFF);
                _mouseY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                InvalidateRect(hwnd, IntPtr.Zero, false);
                return IntPtr.Zero;
            case 0x0201: // WM_LBUTTONDOWN
                {
                    int mx = (short)(lParam.ToInt64() & 0xFFFF);
                    int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    RebuildLayout();
                    foreach (var b in _buttons)
                    {
                        if (b.Enabled && mx >= b.X && mx < b.X + b.W && my >= b.Y && my < b.Y + b.H)
                        {
                            HandleButtonClick(b.Id);
                            break;
                        }
                    }
                    return IntPtr.Zero;
                }
            case 0x0100: // WM_KEYDOWN
                if ((int)wParam == 0x0D && _romValid) // Enter launches!
                {
                    _launchConfirmed = true;
                    _done = true;
                }
                else if ((int)wParam == 0x1B) // Esc closes launcher
                {
                    _launchConfirmed = false;
                    _done = true;
                }
                return IntPtr.Zero;
            case 0x0014: // WM_ERASEBKGND
                return new IntPtr(1);
            case 0x000F: // WM_PAINT
                PaintWindow(hwnd);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void PaintWindow(IntPtr hwnd)
    {
        RebuildLayout();
        IntPtr hdc = BeginPaint(hwnd, out var ps);
        IntPtr memDc = CreateCompatibleDC(hdc);
        IntPtr bmp = CreateCompatibleBitmap(hdc, WinW, WinH);
        IntPtr oldBmp = SelectObject(memDc, bmp);

        // Background
        FillSolid(memDc, 0, 0, WinW, WinH, Rgb(12, 18, 30));
        // Header banner
        FillSolid(memDc, 0, 0, WinW, 70, Rgb(18, 30, 52));
        FillSolid(memDc, 0, 68, WinW, 2, Rgb(212, 175, 55));

        IntPtr titleFont = CreateFontW(22, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        IntPtr subFont = CreateFontW(14, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        IntPtr bodyFont = CreateFontW(15, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        IntPtr smallFont = CreateFontW(13, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

        SetBkMode(memDc, 1); // TRANSPARENT

        // Draw app icon in header if loaded
        if (_hIcon != IntPtr.Zero)
        {
            DrawIconEx(memDc, 24, 15, _hIcon, 40, 40, 0, IntPtr.Zero, 3);
        }

        DrawTextLine(memDc, titleFont, "THE LEGEND OF ZELDA: PHANTOM HOURGLASS", 76, 14, 680, 28, Rgb(255, 226, 120), 0);
        DrawTextLine(memDc, subFont, "PORT NATIVO PC (AZEP)  •  CONTROLES NATIVOS WASD / MANDO XINPUT  •  GPU OPENGL", 76, 42, 680, 20, Rgb(150, 195, 235), 0);

        // ROM Drop Zone Box
        FillSolid(memDc, 28, 84, WinW - 56, 44, _romValid ? Rgb(18, 42, 34) : Rgb(26, 32, 48));
        DrawBoxBorder(memDc, 28, 84, WinW - 56, 44, _romValid ? Rgb(90, 220, 140) : Rgb(212, 175, 55));
        DrawTextLine(memDc, smallFont, "ROM DE NINTENDO DS (ARRASTRA UNA CARPETA O ARCHIVO .NDS AQUI):", 40, 89, WinW - 80, 16, Rgb(175, 192, 215), 0);
        DrawTextLine(memDc, bodyFont, _romStatusText, 40, 106, WinW - 80, 18, _romValid ? Rgb(140, 255, 170) : Rgb(255, 216, 110), 0);

        // Section headers
        DrawTextLine(memDc, subFont, "IDIOMA DEL JUEGO (VERSION EUROPEA AZEP)", 28, 184, 500, 18, Rgb(212, 175, 55), 0);
        DrawTextLine(memDc, subFont, "OPCIONES GRAFICAS Y HUD", 28, 252, 500, 18, Rgb(212, 175, 55), 0);

        // Render all interactive buttons
        foreach (var b in _buttons)
        {
            bool hovered = b.Enabled && _mouseX >= b.X && _mouseX < b.X + b.W && _mouseY >= b.Y && _mouseY < b.Y + b.H;
            bool isPlay = b.Id == "play";
            bool isLangActive = b.Id.StartsWith("lang_") && b.Value == "*";

            uint bg = isPlay
                ? (b.Enabled ? (hovered ? Rgb(232, 194, 68) : Rgb(202, 164, 46)) : Rgb(62, 66, 76))
                : isLangActive
                    ? Rgb(28, 66, 52)
                    : (hovered ? Rgb(36, 54, 84) : Rgb(22, 32, 50));

            uint border = isPlay
                ? (b.Enabled ? Rgb(255, 232, 140) : Rgb(95, 100, 110))
                : isLangActive
                    ? Rgb(110, 240, 150)
                    : (hovered ? Rgb(212, 175, 55) : Rgb(56, 74, 104));

            FillSolid(memDc, b.X, b.Y, b.W, b.H, bg);
            DrawBoxBorder(memDc, b.X, b.Y, b.W, b.H, border);

            if (string.IsNullOrEmpty(b.Value) || isLangActive)
            {
                uint txtCol = isPlay ? (b.Enabled ? Rgb(18, 20, 26) : Rgb(135, 140, 150)) : (isLangActive ? Rgb(140, 255, 170) : Rgb(235, 242, 252));
                DrawTextLine(memDc, isPlay ? titleFont : bodyFont, b.Label, b.X, b.Y + (isPlay ? 9 : 7), b.W, b.H - 6, txtCol, 1 /* DT_CENTER */);
            }
            else
            {
                DrawTextLine(memDc, bodyFont, b.Label, b.X + 12, b.Y + 7, 160, 18, Rgb(205, 218, 238), 0);
                DrawTextLine(memDc, bodyFont, b.Value, b.X + 160, b.Y + 7, b.W - 172, 18, SwizzleRgb(b.AccentRgb), 2 /* DT_RIGHT */);
            }
        }

        // Bottom native controls hint
        DrawTextLine(memDc, smallFont, "WASD / MANDO: Mover nativo  |  Shift: Caminar  |  Espacio / A: Rodar  |  F / B: Espada  |  R / X: Giro  |  Esc: Opciones",
            28, 488, WinW - 56, 16, Rgb(138, 158, 186), 0);

        BitBlt(hdc, 0, 0, WinW, WinH, memDc, 0, 0, 0x00CC0020u);

        DeleteObject(titleFont);
        DeleteObject(subFont);
        DeleteObject(bodyFont);
        DeleteObject(smallFont);
        SelectObject(memDc, oldBmp);
        DeleteObject(bmp);
        DeleteDC(memDc);
        EndPaint(hwnd, ref ps);
    }

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));
    private static uint SwizzleRgb(uint rgbHex) => Rgb((int)((rgbHex >> 16) & 0xFF), (int)((rgbHex >> 8) & 0xFF), (int)(rgbHex & 0xFF));

    private static void FillSolid(IntPtr hdc, int x, int y, int w, int h, uint colorRef)
    {
        IntPtr br = CreateSolidBrush(colorRef);
        var rc = new Rect { Left = x, Top = y, Right = x + w, Bottom = y + h };
        FillRect(hdc, ref rc, br);
        DeleteObject(br);
    }

    private static void DrawBoxBorder(IntPtr hdc, int x, int y, int w, int h, uint colorRef)
    {
        IntPtr br = CreateSolidBrush(colorRef);
        var rc = new Rect { Left = x, Top = y, Right = x + w, Bottom = y + h };
        FrameRect(hdc, ref rc, br);
        DeleteObject(br);
    }

    private static void DrawTextLine(IntPtr hdc, IntPtr font, string text, int x, int y, int w, int h, uint colorRef, uint align)
    {
        IntPtr old = SelectObject(hdc, font);
        SetTextColor(hdc, colorRef);
        var rc = new Rect { Left = x, Top = y, Right = x + w, Bottom = y + h };
        DrawTextW(hdc, text, text.Length, ref rc, align | 0x0020u /* DT_SINGLELINE */ | 0x8000u /* DT_END_ELLIPSIS */);
        SelectObject(hdc, old);
    }

    private static string? PickNdsFileDialog(IntPtr owner)
    {
        try
        {
            var ofn = new OpenFileNameW();
            ofn.lStructSize = Marshal.SizeOf<OpenFileNameW>();
            ofn.hwndOwner = owner;
            ofn.lpstrFilter = "Nintendo DS ROM (*.nds)\0*.nds\0Todos los archivos (*.*)\0*.*\0\0";
            ofn.lpstrFile = new string('\0', 1024);
            ofn.nMaxFile = 1024;
            ofn.lpstrTitle = "Seleccionar ROM de Phantom Hourglass (.nds)";
            ofn.Flags = 0x00080000 | 0x00001000 | 0x00000008; // OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_NOCHANGEDIR
            if (GetOpenFileNameW(ref ofn))
            {
                return ofn.lpstrFile.TrimEnd('\0');
            }
        }
        catch { }
        return null;
    }

    private static string? PickFolderDialog(IntPtr owner, string title)
    {
        try
        {
            var bi = new BrowseInfoW
            {
                hwndOwner = owner,
                lpszTitle = title,
                ulFlags = 0x0001 | 0x0040 // BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE
            };
            IntPtr pidl = SHBrowseForFolderW(ref bi);
            if (pidl != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                bool ok = SHGetPathFromIDListW(pidl, sb);
                CoTaskMemFree(pidl);
                if (ok) return sb.ToString();
            }
        }
        catch { }
        return null;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public Point pt; }
    [StructLayout(LayoutKind.Sequential)] private struct PaintStruct { public IntPtr hdc; public bool fErase; public Rect rcPaint; public bool fRestore, fIncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileNameW
    {
        public int lStructSize;
        public IntPtr hwndOwner, hInstance;
        public string? lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex;
        public string lpstrFile;
        public int nMaxFile;
        public string? lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir, lpstrTitle;
        public int Flags;
        public short nFileOffset, nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData, lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved, FlagsEx;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BrowseInfoW
    {
        public IntPtr hwndOwner, pidlRoot, pszDisplayName;
        public string? lpszTitle;
        public uint ulFlags;
        public IntPtr lpfn, lParam;
        public int iImage;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);
    [DllImport("user32.dll")] private static extern bool AdjustWindowRect(ref Rect lpRect, uint dwStyle, bool bMenu);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg lpMsg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hWnd, out PaintStruct lpPaint);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hWnd, ref PaintStruct lpPaint);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hDC, ref Rect lprc, IntPtr hbr);
    [DllImport("user32.dll")] private static extern int FrameRect(IntPtr hDC, ref Rect lprc, IntPtr hbr);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref Rect lprc, uint format);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("shell32.dll")] private static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);
    [DllImport("shell32.dll")] private static extern void DragFinish(IntPtr hDrop);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHBrowseForFolderW(ref BrowseInfoW lpbi);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);
    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)] private static extern bool GetOpenFileNameW(ref OpenFileNameW lpofn);
}
