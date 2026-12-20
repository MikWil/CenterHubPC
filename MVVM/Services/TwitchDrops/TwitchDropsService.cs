using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace CenterHubNew.MVVM.Services.TwitchDrops
{
    public enum TwitchDropsState { Stopped, Finding, NeedsSignIn, NoStreams, Starting, Watching, Error }

    /// <summary>
    /// Keeps one live Black Desert drops stream playing in a background browser tab so Twitch counts the watch time.
    /// It only drives the real Twitch site (directory page, channel page); it never calls Twitch's private endpoints,
    /// fakes visibility or events, reads cookies/tokens, or clicks anything for the user.
    /// All of it runs on the UI thread (the browser needs it); there are no UI controls in here.
    /// </summary>
    public sealed class TwitchDropsService : IDisposable
    {
        public const string Game = "black-desert";
        public const string SignInUrl = "https://www.twitch.tv/login";
        public const string InventoryUrl = "https://www.twitch.tv/drops/inventory";
        public const string CampaignsUrl = "https://www.twitch.tv/drops/campaigns";

        private static readonly Regex LoginRx = new("^[a-z0-9_]{2,25}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan EmptyDirectoryGrace = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan BackgroundDelay = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan WatchPoll = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MaxCountedPerPoll = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan NoStreamsWait = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

        [Flags]
        private enum Signal { None = 0, Retry = 1, Window = 2, Preference = 4, Process = 8 }

        /// <summary>Control flow only: the loop must start over from the directory.</summary>
        private sealed class RestartException : Exception { }

        private readonly ITwitchBrowser _browser;
        private readonly ILogger? _logger;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly object _gate = new();
        private readonly Dictionary<string, DateTimeOffset> _cooldowns = new();
        private readonly Dictionary<string, DateTimeOffset> _lastWatched = new();

        private CancellationTokenSource? _cts;
        private Task? _runTask;
        private Signal _signals;
        private TaskCompletionSource<bool>? _signalTcs;
        private Signal _signalMask;
        private bool _signInOpened;
        private string? _preferred;
        private SynchronizationContext? _context;
        private bool _running;
        private bool _disposed;

        public TwitchDropsService(ITwitchBrowser browser, ILogger<TwitchDropsService>? logger = null)
            : this(browser, logger, () => DateTimeOffset.UtcNow, (span, ct) => Task.Delay(span, ct)) { }

        internal TwitchDropsService(ITwitchBrowser browser, ILogger? logger, Func<DateTimeOffset> clock,
            Func<TimeSpan, CancellationToken, Task> delay)
        {
            _browser = browser;
            _logger = logger;
            _clock = clock;
            _delay = delay;
            _browser.BrowserWindowClosed += OnBrowserWindowClosed;
            _browser.PlayerWindowVisibilityChanged += OnPlayerVisibilityChanged;
            _browser.ProcessFailed += OnBrowserProcessFailed;
        }

        /// <summary>
        /// How long to stay on one stream before going back to the drops list. The list only shows live streams with drops, so
        /// this also catches what the player can't show (an ended stream playing an old video, drops turned off).
        /// </summary>
        internal TimeSpan SwapInterval { get; init; } = TimeSpan.FromMinutes(15);

        // ---------------------------------------------------------------- state

        public TwitchDropsState State { get; private set; } = TwitchDropsState.Stopped;
        public string? CurrentChannel { get; private set; }
        public string? CurrentTitle { get; private set; }
        public IReadOnlyList<TwitchChannel> Channels { get; private set; } = Array.Empty<TwitchChannel>();
        public TimeSpan WatchedTime { get; private set; }
        public string StatusText { get; private set; } = "Stopped";
        public string? PreferredChannel => _preferred;
        /// <summary>True from Start() until the loop has ended (set before the loop's first step, so change events see it).</summary>
        public bool IsRunning => _running;
        public bool IsPlayerShown => _browser.IsPlayerWindowVisible;

        /// <summary>Raised after any property changed. Runs on the thread that changed it (the UI thread).</summary>
        public event EventHandler? Changed;

        private void RaiseChanged()
        {
            if (_disposed) return;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void SetState(TwitchDropsState state, string text)
        {
            State = state;
            StatusText = text;
            RaiseChanged();
        }

        // ---------------------------------------------------------------- commands

        public void Start()
        {
            if (_disposed || IsRunning) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            WatchedTime = TimeSpan.Zero;
            CurrentChannel = null;
            CurrentTitle = null;
            _signInOpened = false;
            _cooldowns.Clear();
            _lastWatched.Clear();
            _signals = Signal.None;
            _context = SynchronizationContext.Current;
            _running = true;
            SetState(TwitchDropsState.Finding, "Looking for a Black Desert stream with drops...");
            _runTask = RunAsync(_cts.Token); // runs on the caller's (UI) thread until its first real await
        }

        public async Task StopAsync()
        {
            var task = _runTask;
            if (task is null || task.IsCompleted) return;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            try { await task; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger?.LogDebug(ex, "Twitch drops loop ended with an error while stopping"); }
        }

        /// <summary>Skips a wait (sign-in, no streams, error back-off) and looks again right now.</summary>
        public void Retry()
        {
            _cooldowns.Clear(); // asked for by hand: give every stream a new chance
            Raise(Signal.Retry);
        }

        /// <summary>Watch this channel now (while it is live); null goes back to automatic.</summary>
        public void PreferChannel(string? login)
        {
            string? value = login is not null && LoginRx.IsMatch(login) ? login.ToLowerInvariant() : null;
            // Picked by hand: try it even if it stalled a moment ago (also when it already was the pick).
            if (value is not null) _cooldowns.Remove(value);
            else if (_preferred is null) return;
            _preferred = value;
            RaiseChanged();
            // Back to automatic keeps watching the current stream.
            if (IsRunning && value is not null && value != CurrentChannel) Raise(Signal.Preference);
        }

        public Task SignInAsync()
        {
            _signInOpened = true;
            return _browser.OpenBrowserWindowAsync(SignInUrl);
        }

        public Task OpenInventoryAsync() => _browser.OpenBrowserWindowAsync(InventoryUrl);
        public Task OpenCampaignsAsync() => _browser.OpenBrowserWindowAsync(CampaignsUrl);
        public void ShowPlayer() => _browser.ShowPlayerWindow();
        public void HidePlayer() => _browser.HidePlayerWindow();

        // ---------------------------------------------------------------- events from the browser

        private void OnBrowserWindowClosed(object? sender, EventArgs e) => Raise(Signal.Window);
        private void OnBrowserProcessFailed(object? sender, EventArgs e) => Raise(Signal.Process);
        private void OnPlayerVisibilityChanged(object? sender, EventArgs e) => RaiseChanged();

        // ---------------------------------------------------------------- signals (no lost wake-ups)

        private void Raise(Signal s)
        {
            TaskCompletionSource<bool>? toWake = null;
            lock (_gate)
            {
                _signals |= s;
                if (_signalTcs is not null && (_signalMask & s) != 0)
                {
                    toWake = _signalTcs;
                    _signalTcs = null;
                }
            }
            if (toWake is null) return;
            // Never resume the loop inside the caller's click/event handler: hop through the UI context.
            var ctx = _context;
            if (ctx is not null && SynchronizationContext.Current == ctx) ctx.Post(_ => toWake.TrySetResult(true), null);
            else toWake.TrySetResult(true);
        }

        private Signal Take(Signal mask)
        {
            lock (_gate)
            {
                var taken = _signals & mask;
                _signals &= ~mask;
                return taken;
            }
        }

        /// <summary>Waits for the time to pass or for one of the signals in <paramref name="mask"/>; signals stay pending.</summary>
        private async Task WaitAsync(TimeSpan span, Signal mask, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var sig = new TaskCompletionSource<bool>();
            lock (_gate)
            {
                if ((_signals & mask) != 0) return; // it fired before we started waiting
                _signalTcs = sig;
                _signalMask = mask;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = _delay(span, cts.Token);
            try { await Task.WhenAny(delayTask, sig.Task); }
            finally
            {
                lock (_gate) { if (ReferenceEquals(_signalTcs, sig)) _signalTcs = null; }
                cts.Cancel();
            }
            try { await delayTask; }
            catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
        }

        private void ThrowIfRestartRequested()
        {
            if (Take(Signal.Process | Signal.Preference) != 0) throw new RestartException();
        }

        // ---------------------------------------------------------------- the loop

        private async Task RunAsync(CancellationToken ct)
        {
            int failures = 0;
            bool terminal = false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await RunOnceAsync(ct, () => failures = 0);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (RestartException) { /* go round again */ }
                    catch (ObjectDisposedException) { break; }
                    catch (WebView2RuntimeNotFoundException ex)
                    {
                        _logger?.LogError(ex, "WebView2 runtime missing");
                        terminal = true;
                        _running = false;
                        CurrentChannel = null;
                        CurrentTitle = null;
                        SetState(TwitchDropsState.Error, "Microsoft Edge WebView2 Runtime is missing");
                        return;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        var backoff = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds,
                            FirstBackoff.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 10))));
                        _logger?.LogWarning(ex, "Twitch drops step failed (attempt {Failures})", failures);
                        CurrentChannel = null;
                        CurrentTitle = null;
                        SetState(TwitchDropsState.Error,
                            $"{Short(ex.Message)} Trying again in {FormatWait(backoff)}.");
                        Take(Signal.Retry | Signal.Process | Signal.Preference);
                        try { await WaitAsync(backoff, Signal.Retry, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    }
                }
            }
            finally
            {
                CurrentChannel = null;
                CurrentTitle = null;
                try { _browser.SetBackground(true); } catch (Exception) { }
                try { await _browser.StopAsync(); }
                catch (Exception ex) { _logger?.LogDebug(ex, "Stopping the browser failed"); }
                _running = false;
                if (!terminal) SetState(TwitchDropsState.Stopped, "Stopped");
                else RaiseChanged();
            }
        }

        private async Task RunOnceAsync(CancellationToken ct, Action onWatching)
        {
            // a) find
            Take(Signal.Retry | Signal.Window | Signal.Preference | Signal.Process);
            CurrentChannel = null;
            CurrentTitle = null;
            SetState(TwitchDropsState.Finding, "Looking for a Black Desert stream with drops...");
            _browser.SetBackground(false);
            await _browser.OpenDirectoryAsync(ct);
            var dir = await ReadDirectoryWhenLoadedAsync(ct);

            // b) a signed-out account earns nothing
            if (dir.SignedIn == false)
            {
                SetState(TwitchDropsState.NeedsSignIn, "Sign in to Twitch to earn drops");
                Take(Signal.Retry | Signal.Window);
                if (!_signInOpened)
                {
                    _signInOpened = true;
                    await _browser.OpenBrowserWindowAsync(SignInUrl);
                }
                await WaitAsync(TimeSpan.FromDays(1), Signal.Retry | Signal.Window | Signal.Process, ct);
                return;
            }

            Channels = dir.Channels;
            RaiseChanged();

            // c) choose
            var pick = Choose(dir.Channels);
            if (pick is null)
            {
                _browser.SetBackground(true);
                SetState(TwitchDropsState.NoStreams, dir.Channels.Count == 0
                    ? "No Black Desert streams with drops are live. Checking again in 5 minutes."
                    : "Every live drops stream was tried recently. Checking again in 5 minutes.");
                await WaitAsync(NoStreamsWait, Signal.Retry | Signal.Preference | Signal.Process, ct);
                return;
            }

            // d) start playing it
            CurrentChannel = pick.Login;
            CurrentTitle = pick.Title;
            SetState(TwitchDropsState.Starting, $"Starting {pick.Login}...");
            _browser.SetBackground(false);
            await _browser.OpenChannelAsync(pick.Login, ct);
            var started = await WaitForPlaybackAsync(pick.Login, ct);
            if (started is null)
            {
                _logger?.LogInformation("{Channel} did not start playing, trying another", pick.Login);
                _cooldowns[pick.Login] = _clock() + Cooldown;
                return;
            }

            // e) watch
            onWatching();
            await WatchAsync(pick, started, ct);
        }

        private TwitchChannel? Choose(IReadOnlyList<TwitchChannel> channels)
        {
            var now = _clock();
            foreach (var key in _cooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                _cooldowns.Remove(key);

            bool Available(TwitchChannel c) => !_cooldowns.ContainsKey(c.Login);
            if (_preferred is not null)
            {
                var p = channels.FirstOrDefault(c => c.Login == _preferred && Available(c));
                if (p is not null) return p;
            }
            // Never watched first, then the one watched longest ago (a stable sort keeps Twitch's order).
            return channels.Where(Available)
                .OrderBy(c => _lastWatched.TryGetValue(c.Login, out var at) ? at : DateTimeOffset.MinValue)
                .FirstOrDefault();
        }

        private async Task<DirectorySnapshot> ReadDirectoryWhenLoadedAsync(CancellationToken ct)
        {
            var start = _clock();
            DateTimeOffset? menuSeen = null;
            while (true)
            {
                ThrowIfRestartRequested();
                var snap = await _browser.ReadDirectoryAsync();
                var now = _clock();
                if (snap.Loaded)
                {
                    menuSeen ??= now;
                    if (snap.SignedIn == false || snap.Channels.Count > 0 || now - menuSeen.Value >= EmptyDirectoryGrace)
                        return snap;
                }
                if (now - start >= DirectoryTimeout)
                    throw new IOException("Twitch did not finish loading.");
                await WaitAsync(PollInterval, Signal.Process, ct);
            }
        }

        private async Task<PlayerSnapshot?> WaitForPlaybackAsync(string login, CancellationToken ct)
        {
            var start = _clock();
            while (true)
            {
                ThrowIfRestartRequested();
                var snap = await _browser.ReadPlayerAsync();
                if (snap.Channel == login && snap.HasVideo && !snap.Paused && snap.Position > 0) return snap;
                if (_clock() - start >= StartTimeout) return null;
                await WaitAsync(PollInterval, Signal.Process | Signal.Preference, ct);
            }
        }

        private async Task WatchAsync(TwitchChannel channel, PlayerSnapshot first, CancellationToken ct)
        {
            var login = channel.Login;
            SetState(TwitchDropsState.Watching, $"Watching {login}");

            var lastPos = first.Position;
            var lastPoll = _clock();
            var startedAt = lastPoll;
            var lastProgress = lastPoll;
            _lastWatched[login] = startedAt;
            int wrongGame = 0;

            // Twitch has to see the player once; after a moment it keeps playing with the controller hidden.
            await WaitAsync(BackgroundDelay, Signal.Process | Signal.Preference, ct);
            ThrowIfRestartRequested();
            _browser.SetBackground(true);

            while (true)
            {
                await WaitAsync(WatchPoll, Signal.Process | Signal.Preference, ct);
                ThrowIfRestartRequested();

                var snap = await _browser.ReadPlayerAsync();
                var now = _clock();
                var elapsed = now - lastPoll;
                lastPoll = now;

                if (snap.Position > lastPos + 0.01)
                {
                    WatchedTime += elapsed > MaxCountedPerPoll ? MaxCountedPerPoll : elapsed;
                    lastProgress = now;
                }
                lastPos = snap.Position;
                RaiseChanged();

                if (snap.Channel is not null && snap.Channel != login)
                {
                    _logger?.LogInformation("Channel changed from {Old} to {New} (raid or host)", login, snap.Channel);
                    return;
                }

                if (snap.GameSlug is not null && snap.GameSlug != Game) wrongGame++;
                else if (snap.GameSlug is not null) wrongGame = 0;
                if (wrongGame >= 2)
                {
                    _logger?.LogInformation("{Channel} switched to {Game}", login, snap.GameSlug);
                    _cooldowns[login] = now + Cooldown;
                    return;
                }

                if (now - lastProgress >= StallLimit)
                {
                    _logger?.LogInformation("{Channel} stopped progressing", login);
                    _cooldowns[login] = now + Cooldown;
                    return;
                }

                if (now - startedAt >= SwapInterval)
                {
                    _logger?.LogInformation("Time to check the drops list and swap from {Channel}", login);
                    return;
                }
            }
        }

        private static string Short(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "Something went wrong.";
            var line = message.Split('\n', 2)[0].Trim();
            if (line.Length > 120) line = line[..120] + "...";
            return line.EndsWith('.') ? line : line + ".";
        }

        private static string FormatWait(TimeSpan t) =>
            t.TotalSeconds < 90 ? $"{(int)t.TotalSeconds} s" : $"{(int)Math.Round(t.TotalMinutes)} min";

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _browser.BrowserWindowClosed -= OnBrowserWindowClosed;
            _browser.PlayerWindowVisibilityChanged -= OnPlayerVisibilityChanged;
            _browser.ProcessFailed -= OnBrowserProcessFailed;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            // The browser is owned (and disposed) by the DI container.
        }
    }
}
