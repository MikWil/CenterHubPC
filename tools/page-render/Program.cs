using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CenterHubNew.MVVM.Models;
using CenterHubNew.MVVM.Services;
using CenterHubNew.MVVM.View;
using CenterHubNew.MVVM.ViewModel;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Color = Avalonia.Media.Color;

// Headless checks for the Metronome page. Nothing here opens a window, and the audio
// checks run at master volume 0, so it is safe while CenterHub is open and the PC is in use.
//
//   dotnet run --project tools/page-render -- <outDir>             render the page to PNGs
//   dotnet run --project tools/page-render -- <outDir> audio       real device, volume 0: beat timing (exit 0 = pass)
//   dotnet run --project tools/page-render -- <outDir> audio-diag  compare output configurations on the default device
//   dotnet run --project tools/page-render -- <outDir> twitch      render the Twitch Drops page (stopped / sign-in / watching) at 480/900/1300 px
//   dotnet run --project tools/page-render -- <outDir> twitch-swap  REAL WebView2 run: the service swaps between three live streams (30 s each)
//   dotnet run --project tools/page-render -- <outDir> twitch-probe REAL WebView2 run (needs internet): finds a live Black Desert drops stream,
//                                                                  plays it muted in the background for a minute; exit 0 = position advanced >= 50 s.
//                                                                  Temp profile (signed out), no window ever shown, cleans up after itself.
//
// NOT silent — restarts Voicemeeter Banana several times (audio drops for a few seconds each):
//   dotnet run --project tools/page-render -- <outDir> voicemeeter  exercise start / restart / recovery on the real Banana,
//                                                                   then leave it running with the active preset applied

/// <summary>The app's theme without the app: no DI host, tray icon, hotkeys or audio services.</summary>
internal sealed class RenderApp : Avalonia.Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#FF4CC2FF") };
        Styles.Add(fluent);
        Styles.Add(new StyleInclude(new Uri("avares://CenterHubNew/"))
        {
            Source = new Uri("avares://CenterHubNew/Resources/Styles/Theme.axaml"),
        });
        Styles.Add(new StyleInclude(new Uri("avares://CenterHubNew/"))
        {
            Source = new Uri("avares://CenterHubNew/Resources/Styles/Controls.axaml"),
        });
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        string outDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "centerhub-render");
        string mode = args.Length > 1 ? args[1] : "render";
        Directory.CreateDirectory(outDir);

        // Before Avalonia is set up: its synchronization context would capture the awaits and,
        // with nothing pumping the dispatcher, deadlock them.
        if (mode == "voicemeeter")
        {
            bool quick = args.Length > 2 && args[2] == "quick";
            return Task.Run(() => VoicemeeterChecks.RunAsync(quick)).GetAwaiter().GetResult();
        }
        if (mode == "com-probe")
            return Task.Run(ComProbe).GetAwaiter().GetResult();
        if (mode == "render-demo")
            return RenderDemos(outDir);
        if (mode == "build-drumkit")
            return DrumKitBuilder.Build(args[2], args.Length > 3 ? args[3] : Path.Combine("Assets", "Drums", "acoustic.chdk"));
        if (mode == "perapp-probe")
            return Task.Run(PerAppProbe).GetAwaiter().GetResult();
        if (mode == "default-guard")
            return Task.Run(DefaultGuardCheck).GetAwaiter().GetResult();
        if (mode == "twitch-probe")
            return TwitchChecks.Probe();   // own STA thread + WinForms message loop; never an Avalonia sync context
        if (mode == "twitch-swap")
            return TwitchChecks.Probe(swap: true);

        AppBuilder.Configure<RenderApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        switch (mode)
        {
            case "audio": return SilentDeviceCheck();
            case "audio-diag": DeviceRateDiag(); return 0;
            case "widths": RenderWidths(outDir); return 0;
            case "palette": RenderPalette(outDir); return 0;
            case "twitch": return TwitchChecks.Render(outDir);
            case "looper-probe": return LooperProbe(outDir);
            case "looper-free": return LooperFreeProbe(outDir);
            default: RenderMetronome(outDir); return 0;
        }
    }

    /// <summary>
    /// Renders a few styles offline with a given kit to WAV files you can listen to — the same
    /// engine and settings the app uses (humanize 0.08), with a fill and a part change in each.
    /// </summary>
    private static int RenderDemos(string outDir)
    {
        var demos = new (string Id, DrumKitKind Kit, int Bars)[]
        {
            ("rock-8ths", DrumKitKind.Acoustic, 10),
            ("funk-16ths", DrumKitKind.Acoustic, 8),
            ("blues-shuffle", DrumKitKind.Acoustic, 8),
            ("jazz-swing", DrumKitKind.Acoustic, 8),
            ("rock-8ths", DrumKitKind.Rock, 10),   // the old synthesized kit, for comparison
        };

        foreach (var (id, kitKind, bars) in demos)
        {
            var style = DrumStyleLibrary.Find(id)!;
            var engine = new DrumMachineEngine(new DrumKit(kitKind))
            {
                Bpm = style.DefaultBpm, MasterVolume = 0.8f, Humanize = 0.08f,
                ClickEnabled = false, IntroEnabled = true, AutoFillEveryBars = 4,
            };
            engine.SetStyle(style);
            engine.Start();

            int framesPerBar = (int)(44100 * 60.0 / style.DefaultBpm * style.Beats);
            string file = Path.Combine(outDir, $"demo-{id}-{kitKind.ToString().ToLowerInvariant()}.wav");
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 2)))
            {
                var buffer = new float[1024];
                long total = (long)framesPerBar * bars, done = 0;
                bool partRequested = false, outroRequested = false;
                while (engine.IsPlaying || !engine.IsIdle)
                {
                    if (!partRequested && done > framesPerBar * (bars / 2.0 - 0.5)) { engine.RequestNextPart(); partRequested = true; }
                    if (!outroRequested && done > total - framesPerBar * 2.5) { engine.RequestOutro(); outroRequested = true; }
                    engine.Read(buffer, 0, buffer.Length);
                    writer.WriteSamples(buffer, 0, buffer.Length);
                    while (engine.TryDequeueEvent(out _)) { }
                    done += buffer.Length / 2;
                    if (done > total + 44100 * 4) break;   // ring-out limit
                }
            }
            Console.WriteLine($"{file}  ({new FileInfo(file).Length / 1048576.0:F1} MB)");
        }
        return 0;
    }

    /// <summary>
    /// Does the in-app "send an app to a slot" call do what it says on this Windows build — or does
    /// it move Windows' MAIN output? Assigns this probe's own (silent) process, then puts things back.
    /// </summary>
    private static async Task<int> PerAppProbe()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var audio = new AudioDeviceService();
        using var perApp = new PerAppAudioService();
        var before = audio.GetDefaultPlayback();
        var commsBefore = audio.GetDefaultCommunicationsPlayback();
        Console.WriteLine($"Windows build {Environment.OSVersion.Version.Build}");
        Console.WriteLine($"main output before: {before?.Name}; communications: {commsBefore?.Name}");

        // A target that is NOT the current main output, so a change is unmistakable.
        var target = audio.GetPlaybackDevices().FirstOrDefault(d =>
            d.Name.StartsWith("Voicemeeter VAIO3 Input", StringComparison.OrdinalIgnoreCase) && d.Id != before?.Id);
        if (target is null) { Console.WriteLine("no spare device to test with"); return 1; }

        bool reported = perApp.SetAppRenderDevice(Environment.ProcessId, target.Id);
        await Task.Delay(1200);
        var after = audio.GetDefaultPlayback();
        var commsAfter = audio.GetDefaultCommunicationsPlayback();
        Console.WriteLine($"assign this process -> \"{target.Name}\": call reported {(reported ? "success" : "failure")}");
        Console.WriteLine($"main output after:  {after?.Name}; communications: {commsAfter?.Name}");

        bool movedMain = after?.Id != before?.Id || commsAfter?.Id != commsBefore?.Id;
        Console.WriteLine(movedMain
            ? "RESULT: the call MOVED WINDOWS' MAIN OUTPUT — it is not a per-app assignment on this build"
            : "RESULT: the main output did not move");

        perApp.ClearApp(Environment.ProcessId);
        if (movedMain)
        {
            if (before is not null) await audio.SetDefaultPlaybackAsync(before, communicationsToo: false);
            Console.WriteLine($"restored main output: {audio.GetDefaultPlayback()?.Name}");
        }
        return 0;
    }

    /// <summary>
    /// The real guard on the real machine: if Windows' main output sits on an app slot it is moved
    /// to "Voicemeeter Input"; then the main output is deliberately put on the AUX slot to see the
    /// guard move it back by itself. Ends with the main output on "Voicemeeter Input".
    /// </summary>
    private static async Task<int> DefaultGuardCheck()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string temp = Path.Combine(Path.GetTempPath(), "CenterHubGuard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        using var vm = new VoicemeeterService();
        var audio = new AudioDeviceService();
        var routing = new AudioRoutingService(vm, audio, new VoicemeeterSettingsService(null, temp), new PerAppAudioService());
        var restored = new List<string>();
        routing.DesktopOutputRestored += slot => { lock (restored) restored.Add(slot); };

        Console.WriteLine($"Banana running: {routing.RefreshStatus()}");
        Console.WriteLine($"main output now: {audio.GetDefaultPlayback()?.Name}");
        bool moved = await routing.KeepDesktopOutputAsync();
        Console.WriteLine($"guard moved it: {moved} -> {audio.GetDefaultPlayback()?.Name}");

        Console.WriteLine("putting the main output on the AUX slot (what happened to you)...");
        await audio.SetDefaultPlaybackByNameAsync("Voicemeeter AUX Input", communicationsToo: false);
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 6000 && AudioRoutingService.IsSlotInput(audio.GetDefaultPlayback()?.Name))
            await Task.Delay(100);
        string? final = audio.GetDefaultPlayback()?.Name;
        Console.WriteLine($"after {clock.ElapsedMilliseconds} ms: {final} (guard fired {restored.Count} time(s) in total)");

        try { Directory.Delete(temp, true); } catch { }
        bool ok = final?.StartsWith("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) == true;
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>Does device enumeration keep working after the default device has been switched? (changes nothing)</summary>
    private static async Task<int> ComProbe()
    {
        var audio = new AudioDeviceService();
        int Count() => audio.GetPlaybackDevices().Count;
        string Thread() => $"thread {Environment.CurrentManagedThreadId} {System.Threading.Thread.CurrentThread.GetApartmentState()}";

        // Which playback devices does some app (Voicemeeter, usually) hold exclusively? Silent.
        foreach (var device in audio.GetPlaybackDevices().Where(d => !AudioRoutingService.IsVoicemeeterDevice(d.Name)))
        {
            var locked = audio.IsPlaybackDeviceLocked(new AudioEndpointRef { Id = device.Id, Name = device.Name });
            Console.WriteLine($"  {device.Name}: {(locked switch { true => "LOCKED (exclusive)", false => "shared", _ => "unknown" })}");
        }

        Console.WriteLine($"before: {Count()} playback devices ({Thread()})");
        var current = audio.GetDefaultPlayback();
        Console.WriteLine($"default playback: {current?.Name}");
        // Re-assert the device that is already the default: exercises the switching code, changes nothing.
        bool ok = current is not null && await audio.SetDefaultPlaybackAsync(current, communicationsToo: false);
        Console.WriteLine($"set default (same device) ok={ok}");
        Console.WriteLine($"right after: {Count()} playback devices ({Thread()})");
        var other = await Task.Run(() => (Count(), Thread()));
        Console.WriteLine($"on another pool thread: {other.Item1} ({other.Item2})");
        var sta = new System.Threading.Thread(() => Console.WriteLine($"on an STA thread: {Count()} ({Thread()})"));
        sta.SetApartmentState(ApartmentState.STA); sta.Start(); sta.Join();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Console.WriteLine($"after a full GC: {Count()} playback devices");
        for (int i = 0; i < 6; i++)
        {
            var timer = Stopwatch.StartNew();
            ok = current is not null && await audio.SetDefaultPlaybackAsync(current, communicationsToo: false);
            Console.WriteLine($"round {i + 2}: set default ok={ok} in {timer.ElapsedMilliseconds} ms, then {Count()} playback / {audio.GetRecordingDevices().Count} recording devices, default='{audio.GetDefaultPlayback()?.Name}'");
        }
        return Count() > 0 ? 0 : 1;
    }

    // ───────────────────────── page render ─────────────────────────

    private static void RenderMetronome(string outDir)
    {
        // Settings go to a throwaway folder — never the real %AppData%.
        string temp = Path.Combine(Path.GetTempPath(), "CenterHubRender-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        using var service = new MetronomeService();
        var vm = new MetronomeViewModel(service, new MetronomeSettingsService(null, temp));
        var window = new Window
        {
            Width = 1000,
            Height = 1500,
            Background = new SolidColorBrush(Color.Parse("#0F0F16")),
            Content = new MetronomeView { DataContext = vm },
        };
        window.Show();

        void Shot(string name)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            string path = Path.Combine(outDir, name + ".png");
            frame.Save(path);
            Console.WriteLine(path);
        }

        Shot("metronome-1-click");

        vm.IsDrumsMode = true;
        Shot("metronome-2-drums");

        // Fake a live position (no audio is opened): bar 3, beat 2, mid-fill.
        var style = vm.SelectedStyle!;
        var fill = style.Parts[0].Fills[0];
        var onPosition = typeof(MetronomeViewModel).GetMethod("OnPosition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        vm.IsPlaying = true;
        onPosition.Invoke(vm, new object[]
        {
            new DrumEngineEvent(0, style.StepsPerBeat, fill.Steps, 2, style.Beats, true, 3, DrumSection.Fill, 0, fill, false),
        });
        Shot("metronome-3-drums-playing");

        // Stop (the engine never started, so the view-model resets), then the widest grid (24 steps).
        onPosition.Invoke(vm, new object[]
        {
            new DrumEngineEvent(0, 0, fill.Steps, 1, style.Beats, true, 3, DrumSection.Stopped, 0, null, false),
        });
        vm.SelectedStyle = DrumStyleLibrary.All.OrderByDescending(s => s.StepsPerBar).First();
        Shot("metronome-4-wide-grid");

        vm.Dispose();
        try { Directory.Delete(temp, true); } catch { }
    }

    /// <summary>The command palette as the shell shows it (inside the dimmed overlay layer), empty and filtered.</summary>
    private static void RenderPalette(string outDir)
    {
        var vm = new CommandPaletteViewModel();
        var window = new Window
        {
            Width = 1100, Height = 760,
            Background = new SolidColorBrush(Color.Parse("#0F0F16")),
            Content = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#A8000000")),
                Child = new CommandPaletteView { DataContext = vm },
            },
        };
        window.Show();

        void Shot(string name)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            string path = Path.Combine(outDir, name + ".png");
            frame.Save(path);
            Console.WriteLine($"{path}  results={vm.Results.Count}");
        }

        vm.OnShown();
        Shot("palette-1-empty");
        vm.Query = "metro";
        Shot("palette-2-metro");
        vm.Query = "tempo 120";
        Shot("palette-3-tempo");
        vm.Dispose();
    }

    /// <summary>The Metronome page at several window widths — does it reflow instead of clipping?</summary>
    private static void RenderWidths(string outDir)
    {
        string temp = Path.Combine(Path.GetTempPath(), "CenterHubRender-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        using var service = new MetronomeService();
        // A real looper service so its card shows; nothing is opened (no capture, no output).
        using var looper = new LooperService(service, new AudioDeviceService(), new VoicemeeterSettingsService(null, temp));
        var vm = new MetronomeViewModel(service, new MetronomeSettingsService(null, temp), null, null, looper) { IsDrumsMode = true };

        // Give the looper a loop without any device: drive the engine offline and feed a decaying strum.
        {
            var engine = (LooperEngine)typeof(LooperService).GetField("_looper", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(looper)!;
            const int rate = 44100;
            engine.PressRecordFree(0, 0, rate * 3, 120, 0);
            var buffer = new float[1024];
            var input = new float[512];
            long fed = 0;
            while (service.Engine.FramesRendered < rate * 4)
            {
                service.Engine.Read(buffer, 0, buffer.Length);
                for (int i = 0; i < input.Length; i++)
                {
                    long f = fed + i;
                    double t = (f % (rate * 3 / 4)) / (double)rate;           // a strum every 0.75 s
                    input[i] = (float)(0.08 * Math.Exp(-t * 5) * Math.Sin(2 * Math.PI * 196 * f / rate));
                }
                engine.WriteInput(fed, input, 0, input.Length);
                fed += input.Length;
            }
            while (service.Engine.TryDequeueEvent(out _)) { }
            looper.SetTrim(180, 320);
            typeof(MetronomeViewModel).GetMethod("RefreshLooper", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(vm, null);
            Console.WriteLine($"offline loop: {looper.State}, {looper.LoopSeconds:F2} s, gain x{looper.LoopGain:F1}");
        }

        foreach (int width in new[] { 480, 640, 900, 1300 })
        {
            var view = new MetronomeView { DataContext = vm };
            var window = new Window
            {
                Width = width, Height = 2000,
                Background = new SolidColorBrush(Color.Parse("#0F0F16")),
                Content = view,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            string path = Path.Combine(outDir, $"metronome-w{width}.png");
            frame.Save(path);
            var root = view.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(p => p.Classes.Contains("root"));
            var title = view.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("page-title"));
            Console.WriteLine($"{path}  view={view.Bounds.Width:F0} root={root?.Bounds.Width:F0} narrow={root?.Classes.Contains(":narrow")}" +
                              $"  title={title?.FontSize} templated={title?.TemplatedParent is not null}");
            window.Close();
        }

        // Light theme, switched live (pages use DynamicResource, so this must repaint everything).
        {
            var view = new MetronomeView { DataContext = vm };
            var window = new Window { Width = 900, Height = 1400, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            window.Background = new SolidColorBrush(Color.Parse("#F3F3F7"));
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            string path = Path.Combine(outDir, "metronome-light.png");
            frame.Save(path);
            Console.WriteLine(path);
            window.Close();
            Avalonia.Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        }
        vm.Dispose();
        try { Directory.Delete(temp, true); } catch { }
    }

    // ───────────────────────── silent audio checks ─────────────────────────

    /// <summary>
    /// Drives the REAL <see cref="MetronomeService"/> (real device, real event pump) at master
    /// volume 0 and checks that beats are reported on time. Returns 0 when timing is good.
    /// </summary>
    /// <summary>
    /// The looper's REAL capture path, silently: drums at master volume 0 (the loop is silent too),
    /// record one bar from the guitar input, then look at what landed in the loop — the right
    /// length, and no holes (holes = the capture-to-engine clock mapping dropped or overlapped audio).
    /// </summary>
    private static int LooperProbe(string outDir)
    {
        using var service = new MetronomeService();
        service.Engine.MasterVolume = 0f;
        service.Engine.Bpm = 120;
        service.Engine.SetStyle(DrumStyleLibrary.Find("rock-8ths"));
        service.Engine.IntroEnabled = false;
        service.Engine.CountInEnabled = false;

        using var looper = new LooperService(service, new AudioDeviceService(), new VoicemeeterSettingsService());
        looper.LengthBars = 1;

        var clock = Stopwatch.StartNew();
        var pumpTick = typeof(MetronomeService).GetMethod("OnPumpTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        float peakLevel = 0;
        void Pump(int ms)
        {
            long until = clock.ElapsedMilliseconds + ms;
            while (clock.ElapsedMilliseconds < until)
            {
                Dispatcher.UIThread.RunJobs();
                pumpTick.Invoke(service, new object?[] { null, EventArgs.Empty });
                peakLevel = Math.Max(peakLevel, looper.InputLevel);
                Thread.Sleep(10);
            }
        }

        // What Banana itself uses for its hardware strips (read-only).
        try
        {
            using var vm = new VoicemeeterService();
            Console.WriteLine($"Banana: {vm.RefreshStatus()}");
            for (int strip = 0; strip < 3; strip++)
                Console.WriteLine($"  Banana strip {strip} input: \"{vm.GetHardwareInputName(strip)}\"");
        }
        catch (Exception ex) { Console.WriteLine($"Banana: could not read ({ex.Message})"); }

        // Optional 4th argument: part of an input device's name to probe instead of the automatic choice.
        string? want = Environment.GetCommandLineArgs().Skip(1).ElementAtOrDefault(2);
        foreach (var d in looper.GetInputDevices())
        {
            bool pick = want != null && d.Name.Contains(want, StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  device: {d.Name}{(pick ? "   <- probing this one" : "")}");
            if (pick) looper.InputDeviceId = d.Id;
        }

        bool opened = looper.OpenInput();
        Console.WriteLine($"input: \"{looper.InputDeviceName}\" opened={opened} error={looper.LastError ?? "-"} format={looper.InputFormat}");
        if (!opened) return 1;
        Pump(700);
        Console.WriteLine($"input level while idle: {peakLevel:F4}");

        service.Start();
        if (!service.IsPlaying) { Console.WriteLine("FAIL: could not open an audio output"); return 1; }
        Pump(300);
        looper.PressRecord();
        Console.WriteLine($"after Record: {looper.State}");
        var seen = new List<LooperState>();
        var errors = new List<string>();
        long began = clock.ElapsedMilliseconds, until = began + 7000, nextNote = began + 250;
        while (clock.ElapsedMilliseconds < until)
        {
            Pump(50);
            if (seen.Count == 0 || seen[^1] != looper.State) seen.Add(looper.State);
            if (clock.ElapsedMilliseconds >= nextNote)
            {
                errors.Add($"{(clock.ElapsedMilliseconds - began) / 1000.0:F1}s:{looper.ClockErrorFrames:F0}");
                nextNote += errors.Count < 8 ? 250 : 1000;
            }
        }
        Console.WriteLine($"clock error (frames) over time: {string.Join("  ", errors)}");
        Console.WriteLine($"states: {string.Join(" -> ", seen)}; bars={looper.LoopBars} bpm={looper.LoopBpm} layers={looper.LayerCount} audible frame={service.GetAudibleFrame()}");

        var stats = looper.InputStats;
        Console.WriteLine($"capture buffers written: {stats.Buffers}, clock corrections (stretched to fit, no click): {stats.Slips}, real gaps/overlaps: {stats.Jumps}");

        string wav = Path.Combine(outDir, "looper-probe.wav");
        bool exported = looper.ExportWav(wav);
        service.Stop();
        Pump(400);
        looper.CloseInput();
        if (!exported) { Console.WriteLine("FAIL: nothing was recorded"); return 1; }

        using var reader = new AudioFileReader(wav);
        var data = new float[reader.Length / 4];
        int read = reader.Read(data, 0, data.Length);
        int frames = read / reader.WaveFormat.Channels;
        float peak = 0; int zeros = 0, longestZeroRun = 0, run = 0;
        for (int i = 0; i < read; i += reader.WaveFormat.Channels)
        {
            float v = Math.Abs(data[i]);
            peak = Math.Max(peak, v);
            if (v == 0) { zeros++; run++; longestZeroRun = Math.Max(longestZeroRun, run); } else run = 0;
        }
        int expected = 2 * reader.WaveFormat.SampleRate;   // one 4/4 bar at 120 BPM
        Console.WriteLine($"loop: {frames} frames (expected {expected}), peak {peak:F4}, exact-zero samples {100.0 * zeros / Math.Max(1, frames):F1} %, longest zero run {longestZeroRun} frames ({1000.0 * longestZeroRun / reader.WaveFormat.SampleRate:F1} ms)");

        bool ok = seen.Contains(LooperState.Recording) && looper.State == LooperState.Playing && Math.Abs(frames - expected) <= 2;
        Console.WriteLine(ok ? "PASS (structure) — holes are only meaningful if the input is not digital silence" : "FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// The looper on its own (drum machine stopped), silently on the real devices: automatic input
    /// (must be the Sound tab's guitar = Banana's guitar strip), count-in, a fixed 1-bar take, loop,
    /// trim, export. Master volume 0, so neither the count-in nor the loop is heard.
    /// </summary>
    private static int LooperFreeProbe(string outDir)
    {
        using var service = new MetronomeService();
        service.Engine.MasterVolume = 0f;
        service.Engine.Bpm = 120;
        service.Engine.SetStyle(null);
        service.Engine.SetClickBeats(4);

        using var vm = new VoicemeeterService();
        Console.WriteLine($"Banana: {vm.RefreshStatus()}, guitar strip input: \"{vm.GetHardwareInputName(1)}\"");
        using var looper = new LooperService(service, new AudioDeviceService(), new VoicemeeterSettingsService(), vm);
        looper.CountInBars = 1;
        looper.LengthBars = 1;

        var clock = Stopwatch.StartNew();
        var pumpTick = typeof(MetronomeService).GetMethod("OnPumpTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var seen = new List<string>();
        void Pump(int ms)
        {
            long until = clock.ElapsedMilliseconds + ms;
            while (clock.ElapsedMilliseconds < until)
            {
                Dispatcher.UIThread.RunJobs();
                pumpTick.Invoke(service, new object?[] { null, EventArgs.Empty });
                string now = looper.State + (looper.IsCountingIn ? $"(count-in {looper.CountInBeatsLeft})" : "");
                if (seen.Count == 0 || seen[^1] != now) seen.Add(now);
                Thread.Sleep(10);
            }
        }

        Console.WriteLine($"automatic input would be: \"{looper.InputDeviceName}\"");
        looper.PressRecord();                       // drums are stopped → free mode
        Console.WriteLine($"after Record: {looper.State}, input \"{looper.InputDeviceName}\" open={looper.IsInputOpen} format={looper.InputFormat} error={looper.LastError ?? "-"}");
        Pump(9000);                                 // 2 s count-in + 2 s take + ~2.5 loop cycles
        var stats = looper.InputStats;
        Console.WriteLine($"states: {string.Join(" -> ", seen)}");
        Console.WriteLine($"free={looper.IsFreeLoop} bars={looper.LoopBars} seconds={looper.LoopSeconds:F3} recorded={looper.RecordedSeconds:F3} layers={looper.LayerCount} gain x{looper.LoopGain:F2} drums playing={service.IsPlaying}");
        Console.WriteLine($"capture buffers {stats.Buffers}, stretched corrections {stats.Slips}, real gaps/overlaps {stats.Jumps}, clock error {looper.ClockErrorFrames:F0} frames");

        looper.SetTrim(150, 250);
        Console.WriteLine($"trim 150/250 ms -> loop {looper.LoopSeconds:F3} s (start {looper.TrimStartMs:F0}, end {looper.TrimEndMs:F0}); waveform buckets {looper.GetWaveform(240).Length}");
        string wav = Path.Combine(outDir, "looper-free.wav");
        bool exported = looper.ExportWav(wav);
        long frames = 0;
        if (exported) { using var reader = new AudioFileReader(wav); frames = reader.Length / reader.WaveFormat.BlockAlign; }
        try { File.Delete(wav); } catch { }
        Console.WriteLine($"export: {exported}, {frames} frames ({frames / 44100.0:F3} s)");

        looper.PressStop();
        Pump(300);
        Console.WriteLine($"after Stop: {looper.State}");
        looper.Clear();
        looper.CloseInput();
        Pump(2500);
        var outputField = typeof(MetronomeService).GetField("_output", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Console.WriteLine($"after Clear: {looper.State}, output closed after idle: {outputField.GetValue(service) == null}");

        bool ok = seen.Any(s => s.StartsWith("Armed(count-in")) && seen.Contains("Recording") && seen.Contains("Playing")
                  && looper.InputDeviceName?.Contains("KATANA", StringComparison.OrdinalIgnoreCase) == true
                  && Math.Abs(frames / 44100.0 - 1.6) < 0.01 && stats.Jumps <= 1;
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }

    private static int SilentDeviceCheck()
    {
        using var service = new MetronomeService();
        service.Engine.MasterVolume = 0f;
        service.Engine.Bpm = 120;
        service.Engine.SetStyle(DrumStyleLibrary.Find("rock-8ths"));
        service.Engine.IntroEnabled = false;

        var clock = Stopwatch.StartNew();
        var beats = new List<double>();
        bool stopped = false;
        service.PositionChanged += e =>
        {
            if (e.Section == DrumSection.Stopped) stopped = true;
            else if (e.IsBeatStart) beats.Add(clock.Elapsed.TotalMilliseconds);
        };

        // The headless dispatcher never fires DispatcherTimers, so tick the service's pump by hand.
        var pumpTick = typeof(MetronomeService).GetMethod("OnPumpTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var outputField = typeof(MetronomeService).GetField("_output", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Pump(int ms)
        {
            long until = clock.ElapsedMilliseconds + ms;
            while (clock.ElapsedMilliseconds < until)
            {
                Dispatcher.UIThread.RunJobs();
                pumpTick.Invoke(service, new object?[] { null, EventArgs.Empty });
                Thread.Sleep(10);
            }
        }

        clock.Restart();
        service.Start();
        if (!service.IsPlaying) { Console.WriteLine("FAIL: could not open an audio output"); return 1; }
        Console.WriteLine($"output: {outputField.GetValue(service)?.GetType().Name}");

        Pump(4300);
        service.Engine.RequestOutro();   // bar 3 is playing: outro in bar 4, final hit at 8.0 s
        Pump(4500);

        var gaps = beats.Zip(beats.Skip(1), (a, b) => b - a).ToList();
        double drift = beats.Count > 1 ? beats[^1] - beats[0] - 500.0 * (beats.Count - 1) : double.NaN;
        Console.WriteLine($"beats={beats.Count} (expected 16), stopped event={stopped}, first beat at {beats.FirstOrDefault():F0} ms");
        if (gaps.Count > 0)
            Console.WriteLine($"beat gap min={gaps.Min():F0} max={gaps.Max():F0} avg={gaps.Average():F1} ms (expected 500), drift {drift:F1} ms");

        Pump(2500);
        bool closed = outputField.GetValue(service) == null;
        Console.WriteLine($"output closed after idle: {closed}");

        bool ok = beats.Count == 16 && stopped && closed && Math.Abs(drift) < 40 && gaps.Min() > 440 && gaps.Max() < 560;
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>How well does each output configuration keep up on the default device? (played seconds per second)</summary>
    private static void DeviceRateDiag()
    {
        using (var devices = new MMDeviceEnumerator())
        {
            var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            Console.WriteLine($"default render device: {device.FriendlyName}; mix format {device.AudioClient.MixFormat.SampleRate} Hz");
        }

        var configs = new (string Name, Func<IWavePlayer> Make, bool To16)[]
        {
            ("WaveOutEvent 80 ms / 2 buffers", () => new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 2 }, true),
            ("WaveOutEvent 100 ms / 3 buffers", () => new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 3 }, true),
            ("WasapiOut shared, event, 50 ms", () => new WasapiOut(AudioClientShareMode.Shared, true, 50), false),
            ("WasapiOut shared, event, 100 ms", () => new WasapiOut(AudioClientShareMode.Shared, true, 100), false),
        };

        foreach (var (name, make, to16) in configs)
        {
            try
            {
                var engine = new DrumMachineEngine(new DrumKit()) { MasterVolume = 0f, Bpm = 120 };
                using var output = make();
                output.Init(engine, to16);
                var position = (IWavePosition)output;
                double Played() => (double)position.GetPosition() / position.OutputWaveFormat.AverageBytesPerSecond;

                var clock = Stopwatch.StartNew();
                output.Play();
                engine.Start();
                Thread.Sleep(1000);                       // exclude start-up

                double t0 = clock.Elapsed.TotalSeconds, p0 = Played();
                long r0 = engine.FramesRendered;
                double minBuffered = double.MaxValue, maxBuffered = 0;
                for (int i = 0; i < 80; i++)
                {
                    Thread.Sleep(100);
                    double buffered = (double)engine.FramesRendered / engine.WaveFormat.SampleRate - Played();
                    minBuffered = Math.Min(minBuffered, buffered);
                    maxBuffered = Math.Max(maxBuffered, buffered);
                }
                double t1 = clock.Elapsed.TotalSeconds, p1 = Played();
                long r1 = engine.FramesRendered;

                // Below ~0.999 the device is starving (under-runs): audible gaps and a dragging tempo.
                Console.WriteLine($"{name,-34} played {(p1 - p0) / (t1 - t0):F4} s/s, rendered {(r1 - r0) / (t1 - t0):F0} frames/s, " +
                                  $"buffered {minBuffered * 1000:F0}..{maxBuffered * 1000:F0} ms");
                output.Stop();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{name}: FAILED {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
