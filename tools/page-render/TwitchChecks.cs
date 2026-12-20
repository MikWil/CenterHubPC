using System.Diagnostics;
using System.Management;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using CenterHubNew.MVVM.Services.TwitchDrops;
using CenterHubNew.MVVM.View;
using CenterHubNew.MVVM.ViewModel;
using Color = Avalonia.Media.Color;

/// <summary>
/// Twitch Drops page checks.
///   twitch        renders the page (Stopped, NeedsSignIn, Watching with channels) at 480/900/1300 px as
///                 twitch-&lt;state&gt;-w&lt;width&gt;.png, driven by a scripted browser and a virtual clock (no WebView2).
///   twitch-probe  a REAL run of WebViewTwitchBrowser with a temp profile (so signed out): finds a live
///                 Black Desert drops stream, plays it muted, hides it, and exits 0 only if the video position
///                 advanced by at least 50 s over a minute. Never shows a window; always cleans up its temp
///                 profile and the msedgewebview2 processes that use it. Needs internet and the WebView2 runtime.
///   twitch-swap   the real service and browser with a 30 s swap instead of 15 min: three streams in a row.
/// </summary>
internal static class TwitchChecks
{
    // ───────────────────────── page render ─────────────────────────

    /// <summary>A browser that plays a pretend stream; positions follow the virtual clock.</summary>
    private sealed class ScriptedBrowser : ITwitchBrowser
    {
        private readonly Func<DateTimeOffset> _now;
        private DateTimeOffset _openedAt;
        private string? _channel;
        public bool SignedIn = true;

        public ScriptedBrowser(Func<DateTimeOffset> now) => _now = now;

        public bool IsPlayerWindowVisible => false;
        public event EventHandler? BrowserWindowClosed { add { } remove { } }
        public event EventHandler? PlayerWindowVisibilityChanged { add { } remove { } }
        public event EventHandler? ProcessFailed { add { } remove { } }

        public Task OpenDirectoryAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<DirectorySnapshot> ReadDirectoryAsync() => Task.FromResult(new DirectorySnapshot(true, SignedIn, new[]
        {
            new TwitchChannel("blackdesert_eu", "Black Desert Online - Drops are live! Watch to earn rewards"),
            new TwitchChannel("pearlabyss_cm", "New class showcase and Q&A"),
            new TwitchChannel("sleepy_ranger", "Grinding Sycraia, chill stream"),
            new TwitchChannel("dailybdo", "Daily BDO news and events"),
        }));
        public Task OpenChannelAsync(string login, CancellationToken ct) { _channel = login; _openedAt = _now(); return Task.CompletedTask; }
        public Task<PlayerSnapshot> ReadPlayerAsync() =>
            Task.FromResult(new PlayerSnapshot(_channel, true, false, Math.Max(0, (_now() - _openedAt).TotalSeconds - 1), "black-desert"));
        public void SetBackground(bool background) { }
        public Task StopAsync() => Task.CompletedTask;
        public void ShowPlayerWindow() { }
        public void HidePlayerWindow() { }
        public Task OpenBrowserWindowAsync(string url) => Task.CompletedTask;
        public void Dispose() { }
    }

    public static int Render(string outDir)
    {
        foreach (var state in new[] { "stopped", "signin", "watching" })
        {
            var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var browser = new ScriptedBrowser(() => now) { SignedIn = state != "signin" };
            TwitchDropsService? service = null;
            // Virtual time: every wait completes at once, until 1 h 23 min have been "watched" — then it hangs.
            Task Delay(TimeSpan span, CancellationToken ct)
            {
                // The sign-in wait (a day) and the end of the pretend session never complete.
                if (span >= TimeSpan.FromHours(1) || (service is not null && service.WatchedTime >= TimeSpan.FromMinutes(83)))
                    return new TaskCompletionSource().Task;
                now += span;
                return Task.CompletedTask;
            }
            service = new TwitchDropsService(browser, null, () => now, Delay);
            var vm = new TwitchDropsViewModel(service);

            if (state == "signin") service.Start();
            if (state == "watching")
            {
                service.PreferChannel("pearlabyss_cm");
                service.Start();
            }
            Console.WriteLine($"{state}: service state {service.State}, watched {vm.WatchedDisplay}, channels {vm.Channels.Count}");

            foreach (int width in new[] { 480, 900, 1300 })
            {
                var window = new Window
                {
                    Width = width, Height = 1500,
                    Background = new SolidColorBrush(Color.Parse("#0F0F16")),
                    Content = new TwitchDropsView { DataContext = vm },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame()!;
                string path = Path.Combine(outDir, $"twitch-{state}-w{width}.png");
                frame.Save(path);
                Console.WriteLine(path);
                window.Close();
            }
            vm.Dispose();
            service.Dispose();
        }
        return 0;
    }

    // ───────────────────────── real probe ─────────────────────────

    public static int Probe(bool swap = false)
    {
        int result = 1;
        var thread = new Thread(() => result = ProbeOnStaThread(swap));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int ProbeOnStaThread(bool swap)
    {
        int result = 1;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Forms.WindowsFormsSynchronizationContext());
        _ = Task.Run(() => { }); // warm the pool; the probe itself stays on the message-loop thread
        var run = swap ? SwapAsync() : ProbeAsync();
        run.ContinueWith(t =>
        {
            result = t.IsCompletedSuccessfully ? t.Result : 1;
            if (t.IsFaulted) Console.WriteLine(t.Exception);
            System.Windows.Forms.Application.ExitThread();
        }, TaskScheduler.FromCurrentSynchronizationContext());
        System.Windows.Forms.Application.Run();
        return result;
    }

    private static async Task<int> ProbeAsync()
    {
        string temp = Path.Combine(Path.GetTempPath(), "CenterHubTwitchProbe-" + Guid.NewGuid().ToString("N"));
        WebViewTwitchBrowser? browser = null;
        using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = overall.Token;
        try
        {
            browser = new WebViewTwitchBrowser(temp);
            browser.SetBackground(false);

            var sw = Stopwatch.StartNew();
            await browser.OpenDirectoryAsync(ct);
            DirectorySnapshot dir;
            DateTime? menuAt = null;
            while (true)
            {
                dir = await browser.ReadDirectoryAsync();
                if (dir.Loaded)
                {
                    menuAt ??= DateTime.UtcNow;
                    if (dir.Channels.Count > 0 || DateTime.UtcNow - menuAt >= TimeSpan.FromSeconds(8)) break;
                }
                if (sw.Elapsed > TimeSpan.FromSeconds(40)) { Console.WriteLine("FAIL directory never loaded"); return 2; }
                await Task.Delay(1000, ct);
            }
            Console.WriteLine($"directory after {sw.Elapsed.TotalSeconds:F1}s: SignedIn={dir.SignedIn?.ToString() ?? "unknown"}, {dir.Channels.Count} channels");
            foreach (var c in dir.Channels.Take(8)) Console.WriteLine($"  {c.Login}  {c.Title}");
            if (dir.Channels.Count == 0) { Console.WriteLine("FAIL no live Black Desert drops streams right now"); return 3; }

            var pick = dir.Channels[0];
            sw.Restart();
            await browser.OpenChannelAsync(pick.Login, ct);
            PlayerSnapshot snap;
            while (true)
            {
                snap = await browser.ReadPlayerAsync();
                if (snap.Channel == pick.Login && snap.HasVideo && !snap.Paused && snap.Position > 0) break;
                if (sw.Elapsed > TimeSpan.FromSeconds(60)) { Console.WriteLine($"FAIL {pick.Login} did not start: {snap}"); return 4; }
                await Task.Delay(1000, ct);
            }
            Console.WriteLine($"{pick.Login} playing after {sw.Elapsed.TotalSeconds:F1}s: {snap}");

            await Task.Delay(3000, ct);
            browser.SetBackground(true);
            var first = await browser.ReadPlayerAsync();
            Console.WriteLine($"-- background -- start position {first.Position:F1}");

            PlayerSnapshot last = first;
            for (int i = 1; i <= 6; i++)
            {
                await Task.Delay(10_000, ct);
                last = await browser.ReadPlayerAsync();
                string height = await browser.EvaluateForDiagnosticsAsync("(document.querySelector('video')||{}).videoHeight") ?? "?";
                Console.WriteLine($"{i * 10,3}s  {last}  videoHeight={height}");
            }

            double advanced = last.Position - first.Position;
            Console.WriteLine($"position advanced {advanced:F1} s in the background");
            if (advanced < 50) { Console.WriteLine("FAIL less than 50 s"); return 5; }
            Console.WriteLine("OK");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("FAIL probe timed out");
            return 6;
        }
        finally
        {
            try { browser?.Dispose(); } catch { }
            await CleanUpAsync(temp);
        }
    }

    // ───────────────────────── real swap probe ─────────────────────────

    /// <summary>The real browser, except that it claims to be signed in, so the service's loop runs in a signed-out test profile.</summary>
    private sealed class PretendSignedIn : ITwitchBrowser
    {
        private readonly ITwitchBrowser _inner;
        public PretendSignedIn(ITwitchBrowser inner) => _inner = inner;
        public bool IsPlayerWindowVisible => _inner.IsPlayerWindowVisible;
        public event EventHandler? BrowserWindowClosed { add => _inner.BrowserWindowClosed += value; remove => _inner.BrowserWindowClosed -= value; }
        public event EventHandler? PlayerWindowVisibilityChanged { add => _inner.PlayerWindowVisibilityChanged += value; remove => _inner.PlayerWindowVisibilityChanged -= value; }
        public event EventHandler? ProcessFailed { add => _inner.ProcessFailed += value; remove => _inner.ProcessFailed -= value; }
        public Task OpenDirectoryAsync(CancellationToken ct) => _inner.OpenDirectoryAsync(ct);
        public async Task<DirectorySnapshot> ReadDirectoryAsync()
        {
            var d = await _inner.ReadDirectoryAsync();
            return d.Loaded ? d with { SignedIn = true } : d;
        }
        public Task OpenChannelAsync(string login, CancellationToken ct) => _inner.OpenChannelAsync(login, ct);
        public Task<PlayerSnapshot> ReadPlayerAsync() => _inner.ReadPlayerAsync();
        public void SetBackground(bool background) => _inner.SetBackground(background);
        public Task StopAsync() => _inner.StopAsync();
        public void ShowPlayerWindow() { }
        public void HidePlayerWindow() { }
        public Task OpenBrowserWindowAsync(string url) => Task.CompletedTask;
        public void Dispose() => _inner.Dispose();
    }

    /// <summary>The real service and browser with a 30 s swap: passes when three different live streams were each watched.</summary>
    private static async Task<int> SwapAsync()
    {
        string temp = Path.Combine(Path.GetTempPath(), "CenterHubTwitchProbe-" + Guid.NewGuid().ToString("N"));
        var browser = new PretendSignedIn(new WebViewTwitchBrowser(temp));
        var service = new TwitchDropsService(browser, null, () => DateTimeOffset.UtcNow, (s, ct) => Task.Delay(s, ct))
        {
            SwapInterval = TimeSpan.FromSeconds(30),
        };
        var watched = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();
        string last = "";
        service.Changed += (_, _) =>
        {
            string line = $"{service.State} {service.CurrentChannel} watched {service.WatchedTime.TotalSeconds:F0} s";
            if (line != last) Console.WriteLine($"{sw.Elapsed.TotalSeconds,5:F1}s  {line}");
            last = line;
            if (service.State != TwitchDropsState.Watching || service.CurrentChannel is null) return;
            if (watched.Count == 0 || watched[^1] != service.CurrentChannel) watched.Add(service.CurrentChannel);
            if (watched.Count >= 3 && service.WatchedTime >= TimeSpan.FromSeconds(70)) done.TrySetResult();
        };
        try
        {
            service.Start();
            bool ok = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(4))) == done.Task;
            await service.StopAsync();
            ok &= watched.Distinct().Count() >= 3 && service.State == TwitchDropsState.Stopped;
            Console.WriteLine($"{(ok ? "OK" : "FAIL")} watched: {string.Join(" -> ", watched)}");
            return ok ? 0 : 1;
        }
        finally
        {
            service.Dispose();
            browser.Dispose();
            await CleanUpAsync(temp);
        }
    }

    /// <summary>Kills only the WebView2 processes that use this probe's profile folder, then deletes it.</summary>
    private static async Task CleanUpAsync(string temp)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedgewebview2.exe'");
            foreach (ManagementObject mo in searcher.Get())
            {
                var cmd = mo["CommandLine"] as string;
                if (cmd is not null && cmd.Contains(temp, StringComparison.OrdinalIgnoreCase))
                {
                    try { Process.GetProcessById(Convert.ToInt32(mo["ProcessId"])).Kill(); } catch { }
                }
            }
        }
        catch (Exception ex) { Console.WriteLine("process cleanup: " + ex.Message); }

        for (int i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); break; }
            catch { await Task.Delay(500); }
        }
        Console.WriteLine(Directory.Exists(temp) ? $"WARNING temp profile still exists: {temp}" : "temp profile removed");
    }
}
