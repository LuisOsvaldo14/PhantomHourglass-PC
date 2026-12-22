namespace PH.Runtime.Video;

public enum GraphicsPreset
{
    Low = 0,
    Native = 1,
    Medium = 2,
    High = 3,
    Ultra = 4,
    Custom = 5
}

public enum WindowResolution
{
    R720p = 0,  // 1280x720
    R768p = 1,  // 1366x768
    R900p = 2,  // 1600x900
    R1080p = 3, // 1920x1080
    R1440p = 4, // 2560x1440
    R1800p = 5  // 3200x1800
}

public enum GameLanguage
{
    English = 1,
    French = 2,
    German = 3,
    Italian = 4,
    Spanish = 5
}

public enum ShadowQuality
{
    Native = 0,   // Authentic DS shadows + hardware stencil shadow volumes
    Soft = 1,     // Smooth soft-filtered drop shadows + warm Wind Waker shadow tint
    Enhanced = 2  // Soft shadows + subtle GPU ambient occlusion & directional sun contrast
}

public enum GpuShaderMode
{
    Off = 0,          // Native faithful colors
    WindWakerHd = 1,  // Sunny bloom + vibrance + subtle CAS
    CelAnime = 2,     // Soft Sobel cel outlines + warm anime palette
    SharpHd = 3,      // Contrast Adaptive Sharpening (CAS)
    SunsetCinema = 4, // Warm golden filmic grade + soft bloom + subtle vignette
    RetroDs = 5       // Authentic DS Lite LCD grid
}

/// <summary>
/// Configurable graphics & audio settings for Phantom Hourglass PC.
/// Defaults to Native (1x DS resolution, 1280x720 windowed, nearest filter, faithful DS shadows & lighting).
/// </summary>
public sealed class GraphicsSettings
{
    public GraphicsPreset Preset { get; private set; } = GraphicsPreset.Native;

    /// <summary>Window / output resolution from 720p (1280x720) up to 1800p (3200x1800), including 1366x768.</summary>
    public WindowResolution OutputResolution { get; private set; } = WindowResolution.R720p;

    /// <summary>Borderless fullscreen mode (F11 / Alt+Enter / F2 menu).</summary>
    public bool Fullscreen { get; private set; }

    /// <summary>1 = 256x192 (Native), 2 = 512x384 (2x), 3 = 768x576 (3x), 4 = 1024x768 (4x)</summary>
    public int ResolutionScale { get; private set; } = 1;

    /// <summary>False = Crisp pixel scaling, True = Smooth hardware/bilinear upscale</summary>
    public bool BilinearFilter { get; private set; }

    /// <summary>Directional depth-normal sun/sky shading + richer cel contrast</summary>
    public bool EnhancedLighting { get; private set; }

    /// <summary>Soft additive bloom on bright highlights (sun, sea speculars, magic)</summary>
    public bool Bloom { get; private set; }

    /// <summary>Subtle Wind Waker-style cel-shaded silhouette outlines</summary>
    public bool CelOutline { get; private set; }

    /// <summary>GPU shadow rendering quality: Native DS, Soft filtered, or Enhanced AO/deep shadows.</summary>
    public ShadowQuality Shadows { get; private set; } = ShadowQuality.Native;

    /// <summary>Windows waveOut device index (-1 = System Default / WAVE_MAPPER).</summary>
    public int AudioOutputDeviceId { get; set; } = -1;

    /// <summary>Windows waveIn microphone device index (-1 = System Default / WAVE_MAPPER).</summary>
    public int MicInputDeviceId { get; set; } = -1;

    /// <summary>Master volume percentage (0, 25, 50, 75, 100).</summary>
    public int MasterVolumePercent { get; private set; } = 100;

    /// <summary>3D gameplay camera distance percentage (100 = Native, up to 125 max).</summary>
    public int CameraZoomPercent { get; private set; } = 100;

    /// <summary>Hardware OpenGL GLSL post-processing shader applied to 3D scenes.</summary>
    public GpuShaderMode ShaderMode { get; private set; } = GpuShaderMode.Off;

    /// <summary>Show on-screen FPS counter (configurable in Launcher & Esc menu; default OFF for clean HUD).</summary>
    public bool ShowFps { get; private set; } = false;

    /// <summary>European AZEP firmware language (1=EN, 2=FR, 3=DE, 4=IT, 5=ES).</summary>
    public GameLanguage Language { get; set; } = GameLanguage.Spanish;

    /// <summary>Remembered path to the user's .nds ROM file (or folder).</summary>
    public string RomPath { get; set; } = "";

    // Customizable PC Keybindings (Win32 Virtual-Key codes, saved to graphics.cfg)
    public int KeyMoveUp { get; set; } = 'W';
    public int KeyMoveDown { get; set; } = 'S';
    public int KeyMoveLeft { get; set; } = 'A';
    public int KeyMoveRight { get; set; } = 'D';
    public int KeyWalk { get; set; } = 0x10;      // Shift
    public int KeyRoll { get; set; } = 0x20;      // Space
    public int KeySlash { get; set; } = 'F';
    public int KeySpin { get; set; } = 'R';
    public int KeyBlow { get; set; } = 'V';
    public int KeyL { get; set; } = 'Q';
    public int KeyR { get; set; } = 'E';
    public int KeyMinimap { get; set; } = 'M';
    public int KeyStart { get; set; } = 0x0D;     // Enter

    public void ResetDefaultControls()
    {
        KeyMoveUp = 'W';
        KeyMoveDown = 'S';
        KeyMoveLeft = 'A';
        KeyMoveRight = 'D';
        KeyWalk = 0x10;
        KeyRoll = 0x20;
        KeySlash = 'F';
        KeySpin = 'R';
        KeyBlow = 'V';
        KeyL = 'Q';
        KeyR = 'E';
        KeyMinimap = 'M';
        KeyStart = 0x0D;
        Version++;
    }

    public static string FormatKeyName(int vk) => vk switch
    {
        0x08 => "BACKSPACE",
        0x09 => "TAB",
        0x0D => "ENTER",
        0x10 => "SHIFT",
        0x11 => "CTRL",
        0x12 => "ALT",
        0x20 => "ESPACIO",
        0x25 => "IZQ",
        0x26 => "ARR",
        0x27 => "DER",
        0x28 => "ABA",
        >= 'A' and <= 'Z' => ((char)vk).ToString(),
        >= '0' and <= '9' => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"NUM{vk - 0x60}",
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        _ => $"K{vk:X2}"
    };

    /// <summary>Bumped whenever any graphics setting changes so cached 3D buffers re-render immediately.</summary>
    public int Version { get; private set; } = 1;

    public (int Width, int Height) WindowDimensions => OutputResolution switch
    {
        WindowResolution.R768p => (1366, 768),
        WindowResolution.R900p => (1600, 900),
        WindowResolution.R1080p => (1920, 1080),
        WindowResolution.R1440p => (2560, 1440),
        WindowResolution.R1800p => (3200, 1800),
        _ => (1280, 720)
    };

    public GraphicsSettings()
    {
        ApplyPreset(GraphicsPreset.Native);
    }

    public void ApplyPreset(GraphicsPreset preset)
    {
        Preset = preset;
        switch (preset)
        {
            case GraphicsPreset.Low:
                ResolutionScale = 1;
                BilinearFilter = false;
                EnhancedLighting = false;
                Bloom = false;
                CelOutline = false;
                Shadows = ShadowQuality.Native;
                break;

            case GraphicsPreset.Native:
            default:
                Preset = GraphicsPreset.Native;
                ResolutionScale = 1;
                BilinearFilter = false;
                EnhancedLighting = false;
                Bloom = false;
                CelOutline = false;
                Shadows = ShadowQuality.Native;
                break;

            case GraphicsPreset.Medium:
                ResolutionScale = 2;
                BilinearFilter = true;
                EnhancedLighting = true;
                Bloom = false;
                CelOutline = false;
                Shadows = ShadowQuality.Soft;
                break;

            case GraphicsPreset.High:
                ResolutionScale = 3;
                BilinearFilter = true;
                EnhancedLighting = true;
                Bloom = true;
                CelOutline = false;
                Shadows = ShadowQuality.Enhanced;
                break;

            case GraphicsPreset.Ultra:
                ResolutionScale = 4;
                BilinearFilter = true;
                EnhancedLighting = true;
                Bloom = true;
                CelOutline = true;
                Shadows = ShadowQuality.Enhanced;
                break;
        }
        Version++;
    }

    public void CyclePreset(int delta = 1)
    {
        int cur = Preset == GraphicsPreset.Custom ? 1 : (int)Preset;
        int next = (cur + delta + 5) % 5;
        ApplyPreset((GraphicsPreset)next);
    }

    public void CycleOutputResolution()
    {
        OutputResolution = (WindowResolution)(((int)OutputResolution + 1) % 6);
        Version++;
    }

    public void ToggleFullscreen()
    {
        Fullscreen = !Fullscreen;
        Version++;
    }

    public void ToggleShowFps()
    {
        ShowFps = !ShowFps;
        Version++;
    }

    public void CycleLanguage(int delta = 1)
    {
        GameLanguage[] langs = [GameLanguage.Spanish, GameLanguage.English, GameLanguage.French, GameLanguage.German, GameLanguage.Italian];
        int idx = Array.IndexOf(langs, Language);
        if (idx < 0) idx = 0;
        Language = langs[(idx + delta + langs.Length) % langs.Length];
        Version++;
    }

    public string LanguageDisplayName => Language switch
    {
        GameLanguage.English => "ENGLISH",
        GameLanguage.French => "FRANCAIS",
        GameLanguage.German => "DEUTSCH",
        GameLanguage.Italian => "ITALIANO",
        _ => "ESPANOL"
    };

    public void ToggleResolutionScale()
    {
        ResolutionScale = (ResolutionScale % 4) + 1; // 1x -> 2x -> 3x -> 4x -> 1x
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public void ToggleBilinearFilter()
    {
        BilinearFilter = !BilinearFilter;
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public void ToggleEnhancedLighting()
    {
        EnhancedLighting = !EnhancedLighting;
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public void ToggleBloom()
    {
        Bloom = !Bloom;
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public void ToggleCelOutline()
    {
        CelOutline = !CelOutline;
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public void CycleShadows(int delta = 1)
    {
        Shadows = (ShadowQuality)(((int)Shadows + delta + 3) % 3);
        Preset = GraphicsPreset.Custom;
        Version++;
    }

    public string ShadowsDisplayName => Shadows switch
    {
        ShadowQuality.Soft => "SUAVE HD",
        ShadowQuality.Enhanced => "HD PROFUNDO",
        _ => "NATIVO"
    };

    public void CycleMasterVolume()
    {
        MasterVolumePercent = MasterVolumePercent switch
        {
            100 => 75,
            75 => 50,
            50 => 25,
            25 => 0,
            _ => 100
        };
    }

    public void CycleCameraZoom(int delta = 1)
    {
        int[] steps = [100, 110, 115, 120, 125];
        int idx = Array.IndexOf(steps, CameraZoomPercent);
        if (idx < 0) idx = 0;
        idx = (idx + delta + steps.Length) % steps.Length;
        CameraZoomPercent = steps[idx];
        Version++;
    }

    public void StepCameraZoom(int dir)
    {
        int[] steps = [100, 110, 115, 120, 125];
        int idx = Array.IndexOf(steps, CameraZoomPercent);
        if (idx < 0) idx = 0;
        idx = Math.Clamp(idx + dir, 0, steps.Length - 1);
        CameraZoomPercent = steps[idx];
        Version++;
    }

    public string CameraZoomDisplayName => CameraZoomPercent == 100 ? "100 NATIVO" : $"{CameraZoomPercent} ALEJADA";

    public void CycleShaderMode(int delta = 1)
    {
        ShaderMode = (GpuShaderMode)(((int)ShaderMode + delta + 6) % 6);
        Version++;
    }

    public string ShaderDisplayName => ShaderMode switch
    {
        GpuShaderMode.WindWakerHd => "WIND WAKER HD",
        GpuShaderMode.CelAnime => "CEL ANIME",
        GpuShaderMode.SharpHd => "NITIDEZ HD",
        GpuShaderMode.SunsetCinema => "CINEMA CALIDO",
        GpuShaderMode.RetroDs => "RETRO DS LCD",
        _ => "OFF (NATIVO)"
    };

    public string PresetDisplayName => Preset switch
    {
        GraphicsPreset.Low => "BAJO",
        GraphicsPreset.Native => "NATIVO",
        GraphicsPreset.Medium => "MEDIO",
        GraphicsPreset.High => "ALTO",
        GraphicsPreset.Ultra => "ULTRA",
        _ => "CUSTOM"
    };

    public string OutputResolutionDisplayName => OutputResolution switch
    {
        WindowResolution.R768p => "1366X768 (768P)",
        WindowResolution.R900p => "1600X900 (900P)",
        WindowResolution.R1080p => "1920X1080 (1080P)",
        WindowResolution.R1440p => "2560X1440 (1440P)",
        WindowResolution.R1800p => "3200X1800 (1800P)",
        _ => "1280X720 (720P)"
    };

    public string ResolutionDisplayName => ResolutionScale switch
    {
        2 => "2X (512X384)",
        3 => "3X (768X576)",
        4 => "4X (1024X768)",
        _ => "1X (256X192)"
    };

    public void Save(string path)
    {
        try
        {
            string[] lines =
            [
                $"preset={Preset}",
                $"win_res={OutputResolution}",
                $"fullscreen={(Fullscreen ? 1 : 0)}",
                $"res_scale={ResolutionScale}",
                $"bilinear={(BilinearFilter ? 1 : 0)}",
                $"lighting={(EnhancedLighting ? 1 : 0)}",
                $"bloom={(Bloom ? 1 : 0)}",
                $"outline={(CelOutline ? 1 : 0)}",
                $"shadows={Shadows}",
                $"audio_dev={AudioOutputDeviceId}",
                $"mic_dev={MicInputDeviceId}",
                $"volume={MasterVolumePercent}",
                $"cam_zoom={CameraZoomPercent}",
                $"shader={ShaderMode}",
                $"show_fps={(ShowFps ? 1 : 0)}",
                $"language={Language}",
                $"rom_path={RomPath}",
                $"key_up={KeyMoveUp}",
                $"key_down={KeyMoveDown}",
                $"key_left={KeyMoveLeft}",
                $"key_right={KeyMoveRight}",
                $"key_walk={KeyWalk}",
                $"key_roll={KeyRoll}",
                $"key_slash={KeySlash}",
                $"key_spin={KeySpin}",
                $"key_blow={KeyBlow}",
                $"key_l={KeyL}",
                $"key_r={KeyR}",
                $"key_map={KeyMinimap}",
                $"key_start={KeyStart}"
            ];
            File.WriteAllLines(path, lines);
        }
        catch
        {
            // Ignore config write failures
        }
    }

    public void Load(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0)
                {
                    map[raw[..eq].Trim()] = raw[(eq + 1)..].Trim();
                }
            }

            if (map.TryGetValue("win_res", out string? wr) && Enum.TryParse<WindowResolution>(wr, true, out var winRes))
                OutputResolution = winRes;
            if (map.TryGetValue("fullscreen", out string? fs))
                Fullscreen = fs == "1" || fs.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("audio_dev", out string? ad) && int.TryParse(ad, out int audioId))
                AudioOutputDeviceId = Math.Max(-1, audioId);
            if (map.TryGetValue("mic_dev", out string? md) && int.TryParse(md, out int micId))
                MicInputDeviceId = Math.Max(-1, micId);
            if (map.TryGetValue("volume", out string? vol) && int.TryParse(vol, out int v))
                MasterVolumePercent = Math.Clamp(v, 0, 100);
            if (map.TryGetValue("cam_zoom", out string? cz) && int.TryParse(cz, out int z))
                CameraZoomPercent = Math.Clamp(z, 100, 125);
            if (map.TryGetValue("shader", out string? sh) && Enum.TryParse<GpuShaderMode>(sh, true, out var sMode))
                ShaderMode = sMode;
            if (map.TryGetValue("show_fps", out string? sf))
                ShowFps = sf == "1" || sf.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("language", out string? lg) && Enum.TryParse<GameLanguage>(lg, true, out var parsedLang))
                Language = parsedLang;
            if (map.TryGetValue("rom_path", out string? rp))
                RomPath = rp;
            if (map.TryGetValue("key_up", out string? ku) && int.TryParse(ku, out int vku) && vku > 0) KeyMoveUp = vku;
            if (map.TryGetValue("key_down", out string? kd) && int.TryParse(kd, out int vkd) && vkd > 0) KeyMoveDown = vkd;
            if (map.TryGetValue("key_left", out string? kl) && int.TryParse(kl, out int vkl) && vkl > 0) KeyMoveLeft = vkl;
            if (map.TryGetValue("key_right", out string? kr) && int.TryParse(kr, out int vkr) && vkr > 0) KeyMoveRight = vkr;
            if (map.TryGetValue("key_walk", out string? kw) && int.TryParse(kw, out int vkw) && vkw > 0) KeyWalk = vkw;
            if (map.TryGetValue("key_roll", out string? kro) && int.TryParse(kro, out int vkro) && vkro > 0) KeyRoll = vkro;
            if (map.TryGetValue("key_slash", out string? ks) && int.TryParse(ks, out int vks) && vks > 0) KeySlash = vks;
            if (map.TryGetValue("key_spin", out string? ksp) && int.TryParse(ksp, out int vksp) && vksp > 0) KeySpin = vksp;
            if (map.TryGetValue("key_blow", out string? kb) && int.TryParse(kb, out int vkb) && vkb > 0) KeyBlow = vkb;
            if (map.TryGetValue("key_l", out string? klb) && int.TryParse(klb, out int vklb) && vklb > 0) KeyL = vklb;
            if (map.TryGetValue("key_r", out string? krb) && int.TryParse(krb, out int vkrb) && vkrb > 0) KeyR = vkrb;
            if (map.TryGetValue("key_map", out string? km) && int.TryParse(km, out int vkm) && vkm > 0) KeyMinimap = vkm;
            if (map.TryGetValue("key_start", out string? kst) && int.TryParse(kst, out int vkst) && vkst > 0) KeyStart = vkst;

            if (map.TryGetValue("preset", out string? pStr) && Enum.TryParse<GraphicsPreset>(pStr, true, out var preset) && preset != GraphicsPreset.Custom)
            {
                ApplyPreset(preset);
                return;
            }

            if (map.TryGetValue("res_scale", out string? rs) && int.TryParse(rs, out int scale))
                ResolutionScale = Math.Clamp(scale, 1, 4);
            if (map.TryGetValue("bilinear", out string? bl))
                BilinearFilter = bl == "1" || bl.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("lighting", out string? lt))
                EnhancedLighting = lt == "1" || lt.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("bloom", out string? bm))
                Bloom = bm == "1" || bm.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("outline", out string? ol))
                CelOutline = ol == "1" || ol.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (map.TryGetValue("shadows", out string? sq) && Enum.TryParse<ShadowQuality>(sq, true, out var shQual))
                Shadows = shQual;

            Preset = GraphicsPreset.Custom;
            Version++;
        }
        catch
        {
            ApplyPreset(GraphicsPreset.Native);
        }
    }
}
