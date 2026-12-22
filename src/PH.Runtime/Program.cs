using PH.RomTools.Nds;
using PH.Runtime.Cpu;
using PH.Runtime.Input;
using PH.Runtime.Memory;
using PH.Runtime.Platform;
using PH.Runtime.Video;

namespace PH.Runtime;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex}");
            try
            {
                Directory.CreateDirectory("out");
                File.WriteAllText(Path.Combine("out", "last_crash.log"), $"{DateTime.Now:O}\n{ex}\n");
            }
            catch { }
            if (!args.Contains("--headless") && !Console.IsInputRedirected)
            {
                Console.WriteLine("\nCrash guardado en out/last_crash.log. Presiona Enter para cerrar...");
                Console.ReadLine();
            }
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        string? romPath = DiscoverDefaultRom();
        long maxSteps = 15_000_000;
        int maxFrames = 0;
        var taps = new List<(int Frame, int X, int Y)>();
        bool useRecomp = true;
        bool headless = false;
        string? screenshotPath = null;
        string? shotsDir = null;
        int shotEvery = 0;
        bool profile = false;
        string? cliGfxPreset = null;
        var keyPresses = new List<(int Frame, ushort Mask)>();

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--rom" && i + 1 < args.Length) romPath = args[++i];
            else if (args[i] == "--shots-dir" && i + 1 < args.Length) { shotsDir = args[++i]; headless = true; }
            else if (args[i] == "--shot-every" && i + 1 < args.Length && int.TryParse(args[++i], out int se)) { shotEvery = se; headless = true; }
            else if (args[i] == "--profile") { profile = true; headless = true; }
            else if (args[i] == "--key" && i + 1 < args.Length)
            {
                // --key frame:A|B|START|SELECT|UP|DOWN|LEFT|RIGHT|L|R
                string[] parts = args[++i].Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out int kf))
                {
                    int bit = parts[1].ToUpperInvariant() switch
                    {
                        "A" => 0, "B" => 1, "SELECT" => 2, "START" => 3, "RIGHT" => 4, "LEFT" => 5,
                        "UP" => 6, "DOWN" => 7, "R" => 8, "L" => 9, _ => -1
                    };
                    if (bit >= 0) keyPresses.Add((kf, (ushort)(1 << bit)));
                }
                headless = true;
            }
            else if (args[i] == "--steps" && i + 1 < args.Length && long.TryParse(args[++i], out long s)) { maxSteps = s; headless = true; }
            else if (args[i] == "--frames" && i + 1 < args.Length && int.TryParse(args[++i], out int f)) { maxFrames = f; headless = true; }
            else if (args[i] == "--tap" && i + 1 < args.Length)
            {
                string[] parts = args[++i].Split(':');
                if (parts.Length == 3 && int.TryParse(parts[0], out int tf) && int.TryParse(parts[1], out int tx) && int.TryParse(parts[2], out int ty))
                    taps.Add((tf, tx, ty));
                headless = true;
            }
            else if (args[i] == "--no-recomp") useRecomp = false;
            else if (args[i] == "--headless") headless = true;
            else if (args[i] == "--gfx" && i + 1 < args.Length) cliGfxPreset = args[++i];
            else if (args[i] == "--screenshot" && i + 1 < args.Length) { screenshotPath = args[++i]; headless = true; }
        }

        string gfxConfigPath = Path.Combine(AppContext.BaseDirectory, "graphics.cfg");
        var gfxSettings = new GraphicsSettings(); // Default: Native
        gfxSettings.Load(gfxConfigPath);
        if (!string.IsNullOrEmpty(cliGfxPreset) && Enum.TryParse<GraphicsPreset>(cliGfxPreset, true, out var parsedPreset))
        {
            gfxSettings.ApplyPreset(parsedPreset);
        }

        // Remembered ROM path from graphics.cfg takes precedence if --rom wasn't passed explicitly
        if (string.IsNullOrWhiteSpace(romPath) || !File.Exists(romPath))
        {
            string? remembered = LauncherWindow.ResolveRomFromPathOrFolder(gfxSettings.RomPath);
            if (!string.IsNullOrWhiteSpace(remembered)) romPath = remembered;
        }
        else if (string.IsNullOrWhiteSpace(gfxSettings.RomPath))
        {
            // Keep default discovered ROM ready in Launcher so the user can just click JUGAR or drop another folder
            gfxSettings.RomPath = romPath;
        }

        // Interactive Desktop Mode: ALWAYS open the Native PC Launcher first (ROM drag-drop, Language, Graphics, FPS)!
        if (!headless && OperatingSystem.IsWindows())
        {
            string? initialRom = !string.IsNullOrWhiteSpace(gfxSettings.RomPath) ? gfxSettings.RomPath : romPath;
            var launcher = new LauncherWindow(gfxSettings, gfxConfigPath, initialRom);
            if (!launcher.ShowDialog(out string chosenRom))
            {
                return 0; // User closed launcher cleanly
            }
            romPath = chosenRom;
        }

        if (romPath is null || !File.Exists(romPath))
        {
            Console.Error.WriteLine("No se encontro ninguna ROM .nds. Usa el Launcher o pasa --rom <ruta.nds>");
            return 1;
        }

        Console.WriteLine("======================================================================");
        Console.WriteLine("  PH.Runtime - Native PC Port of Phantom Hourglass (AZEP)");
        Console.WriteLine("======================================================================");

        NdsRom rom = NdsRom.Load(romPath);
        var bus = new NdsBus(rom, (int)gfxSettings.Language);
        var cpu = new Arm9Cpu(bus);

        var ppu = new Ppu2dEngine(gfxSettings);
        cpu.OnVBlankCapture = () => ppu.ExecuteDisplayCaptureIfEnabled(bus);
        using var input = new PcInputController(gfxSettings.MicInputDeviceId);
        bus.Sound.MasterVolume = gfxSettings.MasterVolumePercent * 127 / 100;

        if (useRecomp)
        {
            TryLoadGeneratedCode(cpu);
        }

        var window = new Win32GameWindow(cpu, ppu, input, gfxConfigPath);

        if (!headless)
        {
            bus.Sound.StartAudioOutput(gfxSettings.AudioOutputDeviceId);
            Console.WriteLine("Launching Widescreen PC Window...");
            Console.WriteLine("Controls:");
            Console.WriteLine("  Right-Click Hold : Move Link toward cursor (LoL / Albion style)");
            Console.WriteLine("  Left-Click       : Stylus tap / sword slash / menu interaction");
            Console.WriteLine("  WASD             : Alternate directional steering");
            Console.WriteLine("  Tab / M          : Toggle Dual-Screen / Expand Minimap Overlay");
            Console.WriteLine("  Real Mic or [V]  : Blow into DS microphone");
            Console.WriteLine("  [F9]             : Close / Open DS Lid");
            try
            {
                window.RunLoop();
            }
            finally
            {
                bus.Sound.Dispose();
            }
            return 0;
        }

        Console.WriteLine($"Entry PC        : 0x{cpu.Pc:X8}");
        Console.WriteLine($"Static Funcs    : {cpu.RecompiledFunctions.Count:N0} registered");
        Console.WriteLine(maxFrames > 0 ? $"Running         : {maxFrames:N0} frames (headless)..." : $"Running         : {maxSteps:N0} steps (headless)...");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (profile) cpu.FallbackProfile = new Dictionary<uint, long>();
        long compositeTicks = 0;
        int composites = 0;
        if (shotsDir is not null) Directory.CreateDirectory(shotsDir);
        if (maxFrames > 0)
        {
            for (int f = 0; f < maxFrames; f++)
            {
                var tap = taps.FirstOrDefault(t => f >= t.Frame && f < t.Frame + 6);
                bool down = tap != default;
                bus.ExtKeyIn = 0x2C00;
                bus.Write16(0x027FFFA8, bus.ExtKeyIn);
                ushort keys = 0x03FF;
                foreach (var kp in keyPresses)
                {
                    if (f >= kp.Frame && f < kp.Frame + 6) keys &= (ushort)~kp.Mask;
                }
                bus.KeyInput = keys;
                bus.Pxi.NotifyTouchSample(down, tap.X, tap.Y);
                cpu.RunOneFrame();

                if (shotEvery > 0 && shotsDir is not null && (f + 1) % shotEvery == 0)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    uint[] shot = window.CompositeFrame();
                    compositeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    composites++;
                    PngWriter.Save(Path.Combine(shotsDir, $"f{f + 1:D5}.png"), shot, window.ActivePresentWidth, window.ActivePresentHeight);
                }
            }
        }
        else
        {
            cpu.RunSteps(maxSteps);
        }
        sw.Stop();

        uint[] frame = window.CompositeFrame();
        int nonUniformPixels = CountNonUniformPixels(ppu.FramebufferA) + CountNonUniformPixels(ppu.FramebufferB);

        if (!string.IsNullOrWhiteSpace(screenshotPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(screenshotPath));
            if (dir is not null) Directory.CreateDirectory(dir);
            if (screenshotPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                PngWriter.Save(screenshotPath, frame, window.ActivePresentWidth, window.ActivePresentHeight);
            else
                Win32GameWindow.SaveBmp(screenshotPath, frame, window.ActivePresentWidth, window.ActivePresentHeight);
            Console.WriteLine($"Saved rendered frame to: {Path.GetFullPath(screenshotPath)}");
        }

        Console.WriteLine();
        Console.WriteLine("--- Execution Report ---");
        Console.WriteLine($"  Elapsed        : {sw.ElapsedMilliseconds:N0} ms");
        Console.WriteLine($"  Instructions   : {cpu.InstructionsExecuted:N0} ({cpu.StaticRecompHits:N0} static recomp hits, {cpu.FallbackSteps:N0} fallback steps)");
        Console.WriteLine($"  Current PC     : 0x{cpu.Pc:X8} (Thumb={cpu.IsThumb}, Mode=0x{cpu.Cpsr & 0x1F:X2}, Halted={cpu.Halted})");
        Console.WriteLine($"  IRQ State      : IME={bus.Ime}, IE=0x{bus.Ie:X8}, IF=0x{bus.If:X8}, VCOUNT={bus.VCount}, Frames={cpu.FrameCount}");
        Console.WriteLine($"  Cart Reads     : {bus.Cartridge.TotalRomReads:N0} commands, {bus.Cartridge.TotalRomBytesRead:N0} bytes read");
        Console.WriteLine($"  PXI / Audio    : {bus.Pxi.SentPxiLog.Count} PXI logged | {bus.Sound.CommandsHandled:N0} SND cmds | {bus.Sound.NotesTriggered:N0} SSEQ notes | {bus.Sound.DirectStreamsStarted:N0} streams | {bus.Sound.AlarmsFired:N0} alarms");
        Console.Write(bus.Sound.GetDebugSummary());
        Console.WriteLine($"  3D GX Engine   : {bus.Gx.TotalCommandWrites:N0} writes, {bus.Gx.SwapBuffersCount:N0} SwapBuffers, {bus.Gx.LastFramePolygonCount} polys, DISP3DCNT=0x{bus.Gx.Disp3dCnt:X4}, Fog={bus.Gx.FogEnabled}(ofs=0x{bus.Gx.FogOffset:X4},sh={bus.Gx.FogShift},col=0x{bus.Gx.FogColor:X8},W={bus.Gx.UseWBuffer})");
        Console.WriteLine($"  2D Display     : DISPCNT_A=0x{bus.Read32(0x04000000):X8} | DISPCNT_B=0x{bus.Read32(0x04001000):X8} | POWCNT1=0x{bus.Read16(0x04000304):X4} | Captures={ppu.DisplayCaptureCount}");
        Console.WriteLine($"  Rendered Pixels: {nonUniformPixels:N0} non-backdrop pixels across Engine A + Engine B");
        if (composites > 0)
        {
            Console.WriteLine($"  Composite cost : {compositeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / composites:F2} ms/frame avg over {composites} frames");
        }
        if (cpu.FallbackProfile is not null)
        {
            Console.WriteLine("  Fallback hot spots (256-byte blocks):");
            foreach (var kv in cpu.FallbackProfile.OrderByDescending(k => k.Value).Take(30))
            {
                Console.WriteLine($"    0x{kv.Key & ~1u:X8}{((kv.Key & 1) != 0 ? " T" : " A")} : {kv.Value,12:N0}");
            }
        }
        if (cpu.Logs.Count > 0)
        {
            Console.WriteLine($"  Runtime Logs ({cpu.Logs.Count}):");
            foreach (var line in cpu.Logs.Take(32)) Console.WriteLine($"    {line}");
        }
        return 0;
    }

    private static int CountNonUniformPixels(uint[] fb)
    {
        if (fb.Length == 0) return 0;
        uint first = fb[0];
        int diff = 0;
        for (int i = 1; i < fb.Length; i++)
        {
            if (fb[i] != first) diff++;
        }
        return diff;
    }

    private static void TryLoadGeneratedCode(Arm9Cpu cpu)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "PH.Generated.dll")
        };

        foreach (string root in EnumerateSearchRoots())
        {
            candidates.Add(Path.Combine(root, "src", "PH.Generated", "bin", "Release", "net10.0", "PH.Generated.dll"));
            candidates.Add(Path.Combine(root, "src", "PH.Generated", "bin", "Debug", "net10.0", "PH.Generated.dll"));
        }

        foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            try
            {
                var asm = System.Reflection.Assembly.LoadFrom(Path.GetFullPath(path));
                var type = asm.GetType("PH.Generated.GeneratedFunctionTable");
                var method = type?.GetMethod("RegisterAll");
                method?.Invoke(null, [cpu]);
                Console.WriteLine($"Loaded Static Recompilation: {Path.GetFullPath(path)}");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WARN] Could not load {path}: {ex.Message}");
            }
        }
    }

    private static string? DiscoverDefaultRom()
    {
        foreach (string root in EnumerateSearchRoots())
        {
            foreach (string sub in new[] { "rom", "Rom" })
            {
                string dir = Path.Combine(root, sub);
                if (!Directory.Exists(dir)) continue;
                string? nds = Directory.EnumerateFiles(dir, "*.nds").FirstOrDefault();
                if (nds is not null) return Path.GetFullPath(nds);
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateSearchRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? cur = new DirectoryInfo(start);
            for (int depth = 0; depth < 8 && cur is not null; depth++)
            {
                if (seen.Add(cur.FullName))
                {
                    yield return cur.FullName;
                }
                cur = cur.Parent;
            }
        }
    }
}
