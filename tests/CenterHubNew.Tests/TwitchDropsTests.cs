using Xunit;
using CenterHubNew.MVVM.Services.TwitchDrops;
using Microsoft.Web.WebView2.Core;

namespace CenterHubNew.Tests;

/// <summary>Collects posted continuations so the tests run the service loop deterministically on the test thread.</summary>
internal sealed class QueueContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public void Drain()
    {
        int guard = 0;
        while (_queue.Count > 0)
        {
            var (cb, st) = _queue.Dequeue();
            cb(st);
            if (++guard > 100_000) throw new InvalidOperationException("The loop never settled");
        }
    }
}

/// <summary>A clock plus a delay that only completes when the test advances time.</summary>
internal sealed class VirtualTime
{
    private readonly List<(DateTimeOffset Due, TaskCompletionSource<bool> Tcs)> _waiters = new();
    private readonly Action _drain;

    public VirtualTime(Action drain) => _drain = drain;

    public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public int Pending => _waiters.Count;

    public Task Delay(TimeSpan span, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
        var tcs = new TaskCompletionSource<bool>();
        var entry = (Now + span, tcs);
        _waiters.Add(entry);
        ct.Register(() =>
        {
            _waiters.Remove(entry);
            tcs.TrySetCanceled(ct);
        });
        return tcs.Task;
    }

    public void Advance(TimeSpan span)
    {
        var target = Now + span;
        while (true)
        {
            var next = _waiters.Where(w => w.Due <= target).OrderBy(w => w.Due).Cast<(DateTimeOffset Due, TaskCompletionSource<bool> Tcs)?>().FirstOrDefault();
            if (next is null) break;
            _waiters.Remove(next.Value);
            if (next.Value.Due > Now) Now = next.Value.Due;
            next.Value.Tcs.TrySetResult(true);
            _drain();
        }
        if (target > Now) Now = target;
    }

    /// <summary>The PC slept: wall-clock time passes but no timer fired.</summary>
    public void Jump(TimeSpan span) => Now += span;
}

internal sealed class FakeTwitchBrowser : ITwitchBrowser
{
    private readonly VirtualTime _time;
    private string? _channel;
    private DateTimeOffset _openedAt;
    private bool _frozen;
    private double _frozenAt;

    public FakeTwitchBrowser(VirtualTime time) => _time = time;

    public List<TwitchChannel> Live = new()
    {
        new("alpha", "Alpha stream"), new("bravo", "Bravo stream"), new("charlie", "Charlie stream"),
    };
    public bool DirectoryLoaded = true;
    public bool SignedIn = true;
    public int DirectoryFailures;
    public Exception DirectoryError = new IOException("Could not load www.twitch.tv (ConnectionAborted)");
    public HashSet<string> NeverStarts = new();
    public string? PathOverride;
    public string? Game = "black-desert";

    public int DirectoryOpens;
    public int ChannelOpens;
    public int StopCalls;
    public int WrongGameReads;
    public bool Background;
    public readonly List<string> Windows = new();
    public readonly List<string> ChannelsOpened = new();
    public Action? OnWindowOpened;
    public bool PlayerVisible;
    public bool Disposed;

    public bool IsPlayerWindowVisible => PlayerVisible;

    public event EventHandler? BrowserWindowClosed;
    public event EventHandler? PlayerWindowVisibilityChanged;
    public event EventHandler? ProcessFailed;

    public void RaiseWindowClosed() => BrowserWindowClosed?.Invoke(this, EventArgs.Empty);
    public void RaiseProcessFailed() => ProcessFailed?.Invoke(this, EventArgs.Empty);

    private double Position => _frozen ? _frozenAt : Math.Max(0, (_time.Now - _openedAt).TotalSeconds - 1);

    public void Freeze() { _frozenAt = Position; _frozen = true; }
    public void Unfreeze() { _openedAt = _time.Now - TimeSpan.FromSeconds(_frozenAt + 1); _frozen = false; }

    public Task OpenDirectoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DirectoryOpens++;
        if (DirectoryFailures > 0) { DirectoryFailures--; throw DirectoryError; }
        return Task.CompletedTask;
    }

    public Task<DirectorySnapshot> ReadDirectoryAsync() =>
        Task.FromResult(DirectoryLoaded
            ? new DirectorySnapshot(true, SignedIn, Live.ToList())
            : new DirectorySnapshot(false, null, Array.Empty<TwitchChannel>()));

    public Task OpenChannelAsync(string login, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ChannelOpens++;
        ChannelsOpened.Add(login);
        _channel = login;
        _openedAt = _time.Now;
        _frozen = false;
        PathOverride = null;
        return Task.CompletedTask;
    }

    public Task<PlayerSnapshot> ReadPlayerAsync()
    {
        if (_channel is null) return Task.FromResult(new PlayerSnapshot(null, false, true, 0, null));
        bool starts = !NeverStarts.Contains(_channel);
        if (Game != "black-desert") WrongGameReads++;
        return Task.FromResult(new PlayerSnapshot(PathOverride ?? _channel, starts, !starts, starts ? Position : 0,
            Game is null ? null : Game));
    }

    public void SetBackground(bool background) => Background = background;

    public Task StopAsync()
    {
        StopCalls++;
        _channel = null;
        return Task.CompletedTask;
    }

    public void ShowPlayerWindow() { PlayerVisible = true; PlayerWindowVisibilityChanged?.Invoke(this, EventArgs.Empty); }
    public void HidePlayerWindow() { PlayerVisible = false; PlayerWindowVisibilityChanged?.Invoke(this, EventArgs.Empty); }

    public Task OpenBrowserWindowAsync(string url)
    {
        Windows.Add(url);
        OnWindowOpened?.Invoke();
        return Task.CompletedTask;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class DropsHarness : IDisposable
{
    private readonly SynchronizationContext? _old;
    public readonly QueueContext Ctx = new();
    public readonly VirtualTime Time;
    public readonly FakeTwitchBrowser Browser;
    public readonly TwitchDropsService Service;

    public DropsHarness()
    {
        _old = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(Ctx);
        Time = new VirtualTime(Ctx.Drain);
        Browser = new FakeTwitchBrowser(Time);
        Service = new TwitchDropsService(Browser, null, () => Time.Now, Time.Delay);
    }

    public void Start() { Service.Start(); Ctx.Drain(); }
    public void Advance(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

    /// <summary>Advances one virtual second at a time until the condition holds.</summary>
    public void AdvanceUntil(Func<bool> condition, double maxSeconds = 600)
    {
        for (double t = 0; t < maxSeconds && !condition(); t++) Advance(1);
        Assert.True(condition(), $"condition not reached; state {Service.State}, channel {Service.CurrentChannel}, status '{Service.StatusText}'");
    }

    public void Stop()
    {
        var t = Service.StopAsync();
        Ctx.Drain();
        Assert.True(t.IsCompleted);
    }

    public void ReachWatching(string channel = "alpha")
    {
        Start();
        AdvanceUntil(() => Service.State == TwitchDropsState.Watching && Service.CurrentChannel == channel, 30);
    }

    public void Dispose()
    {
        Service.Dispose();
        SynchronizationContext.SetSynchronizationContext(_old);
    }
}

public class TwitchPageParserTests
{
    [Fact]
    public void Directory_normal_page()
    {
        var snap = TwitchPageParser.ParseDirectory("""
            {"menu":true,"login":false,"cards":[{"href":"/Alpha","title":" Alpha live "},{"href":"/bravo_2","title":""}]}
            """);
        Assert.True(snap.Loaded);
        Assert.True(snap.SignedIn);
        Assert.Equal(new[] { "alpha", "bravo_2" }, snap.Channels.Select(c => c.Login));
        Assert.Equal("Alpha live", snap.Channels[0].Title);
        Assert.Null(snap.Channels[1].Title);
    }

    [Fact]
    public void Directory_signed_out_and_not_loaded()
    {
        var out1 = TwitchPageParser.ParseDirectory("""{"menu":true,"login":true,"cards":[]}""");
        Assert.True(out1.Loaded);
        Assert.False(out1.SignedIn);

        var early = TwitchPageParser.ParseDirectory("""{"menu":false,"login":false,"cards":[]}""");
        Assert.False(early.Loaded);
        Assert.Null(early.SignedIn);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("undefined")]
    [InlineData("{{{ nope")]
    [InlineData("[1,2,3]")]
    [InlineData("\"just a string\"")]
    [InlineData("{\"menu\":\"yes\",\"cards\":5}")]
    public void Garbage_never_throws(string json)
    {
        var d = TwitchPageParser.ParseDirectory(json);
        Assert.False(d.Loaded);
        Assert.Empty(d.Channels);
        var p = TwitchPageParser.ParsePlayer(json);
        Assert.Null(p.Channel);
        Assert.False(p.HasVideo);
        Assert.Equal(0, p.Position);
    }

    [Fact]
    public void Directory_drops_bad_logins_and_duplicates_keeping_order()
    {
        var snap = TwitchPageParser.ParseDirectory("""
            {"menu":true,"login":false,"cards":[
              {"href":"/zed"},{"href":"/ZED"},{"href":"/a"},{"href":"/has space"},
              {"href":""},{"href":null},{"title":"no href"},5,
              {"href":"/this_name_is_way_too_long_to_be_valid"},{"href":"/alpha?sr=a"},{"href":"/Bad-Dash"}]}
            """);
        Assert.Equal(new[] { "zed", "alpha" }, snap.Channels.Select(c => c.Login));
    }

    [Fact]
    public void Player_normal_page()
    {
        var p = TwitchPageParser.ParsePlayer("""
            {"path":"/Alpha","video":true,"paused":false,"t":12.5,"game":"/directory/category/black-desert"}
            """);
        Assert.Equal("alpha", p.Channel);
        Assert.True(p.HasVideo);
        Assert.False(p.Paused);
        Assert.Equal(12.5, p.Position);
        Assert.Equal("black-desert", p.GameSlug);
    }

    [Fact]
    public void Player_missing_fields_and_odd_values()
    {
        var p = TwitchPageParser.ParsePlayer("""{"path":"/","video":false}""");
        Assert.Null(p.Channel);
        Assert.True(p.Paused);
        Assert.Equal(0, p.Position);
        Assert.Null(p.GameSlug);

        var q = TwitchPageParser.ParsePlayer("""{"path":"/zed/videos","video":true,"paused":false,"t":-3,"game":"/directory/category/path-of-exile?sort=x"}""");
        Assert.Equal("zed", q.Channel);
        Assert.Equal(0, q.Position);
        Assert.Equal("path-of-exile", q.GameSlug);

        // the game link exists but is not a category link: unknown, not "wrong"
        Assert.Null(TwitchPageParser.ParsePlayer("""{"path":"/zed","game":"/somewhere/else"}""").GameSlug);
    }
}

public class TwitchDropsServiceTests
{
    [Fact]
    public void Happy_path_reaches_watching_then_moves_to_background()
    {
        using var h = new DropsHarness();
        h.Start();
        Assert.True(h.Service.IsRunning);
        Assert.Equal(TwitchDropsState.Starting, h.Service.State);
        Assert.False(h.Browser.Background); // the player must be "visible" while it starts

        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        Assert.Equal("alpha", h.Service.CurrentChannel);
        Assert.Equal("Alpha stream", h.Service.CurrentTitle);
        Assert.Equal(3, h.Service.Channels.Count);
        Assert.False(h.Browser.Background);

        h.Advance(3);
        Assert.True(h.Browser.Background);
        Assert.Equal(TwitchDropsState.Watching, h.Service.State);
        Assert.Equal(1, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void Signed_out_asks_to_sign_in_once_then_continues_when_the_window_closes()
    {
        using var h = new DropsHarness();
        h.Browser.SignedIn = false;
        h.Start();
        Assert.Equal(TwitchDropsState.NeedsSignIn, h.Service.State);
        Assert.Equal(new[] { TwitchDropsService.SignInUrl }, h.Browser.Windows);

        h.Advance(3600);
        Assert.Equal(TwitchDropsState.NeedsSignIn, h.Service.State);
        Assert.Single(h.Browser.Windows);
        Assert.Empty(h.Browser.ChannelsOpened); // never watch signed out

        // closed but still signed out: asks again, does not reopen the window by itself
        h.Browser.RaiseWindowClosed();
        h.Ctx.Drain();
        Assert.Equal(2, h.Browser.DirectoryOpens);
        Assert.Equal(TwitchDropsState.NeedsSignIn, h.Service.State);
        Assert.Single(h.Browser.Windows);

        // signed in now, window closed
        h.Browser.SignedIn = true;
        h.Browser.RaiseWindowClosed();
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        Assert.Single(h.Browser.Windows);
    }

    [Fact]
    public void Retry_button_also_continues_after_sign_in()
    {
        using var h = new DropsHarness();
        h.Browser.SignedIn = false;
        h.Start();
        h.Browser.SignedIn = true;
        h.Service.Retry();
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
    }

    [Fact]
    public void A_window_closed_before_the_wait_starts_is_not_lost()
    {
        using var h = new DropsHarness();
        h.Browser.SignedIn = false;
        h.Browser.OnWindowOpened = () => h.Browser.RaiseWindowClosed(); // user closes it at once
        h.Start();
        h.Ctx.Drain();
        Assert.True(h.Browser.DirectoryOpens >= 2, "the loop must look again instead of waiting for a close that already happened");
        Assert.Single(h.Browser.Windows);
    }

    [Fact]
    public void No_streams_waits_five_minutes_then_finds_one()
    {
        using var h = new DropsHarness();
        h.Browser.Live.Clear();
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.NoStreams, 20); // 8 s grace for a really empty page
        Assert.True(h.Browser.Background);
        Assert.Equal(1, h.Browser.DirectoryOpens);

        h.Browser.Live.Add(new TwitchChannel("delta", "Delta"));
        h.Advance(200);
        Assert.Equal(TwitchDropsState.NoStreams, h.Service.State);
        Assert.Equal(1, h.Browser.DirectoryOpens);

        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 120);
        Assert.Equal("delta", h.Service.CurrentChannel);
        Assert.Equal(2, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void Retry_skips_the_no_streams_wait()
    {
        using var h = new DropsHarness();
        h.Browser.Live.Clear();
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.NoStreams, 20);
        h.Browser.Live.Add(new TwitchChannel("delta", null));
        h.Service.Retry();
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 20);
    }

    [Fact]
    public void Raid_moves_to_another_stream()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.Live = new() { new TwitchChannel("delta", "Raid target") };
        h.Browser.PathOverride = "delta";
        h.AdvanceUntil(() => h.Service.CurrentChannel == "delta" && h.Service.State == TwitchDropsState.Watching, 60);
        Assert.Equal(2, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void Changed_game_needs_two_polls_then_another_stream_is_used()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.Game = "path-of-exile";
        h.AdvanceUntil(() => h.Browser.WrongGameReads == 1, 30);
        Assert.Equal("alpha", h.Service.CurrentChannel);
        Assert.Equal(TwitchDropsState.Watching, h.Service.State);

        h.AdvanceUntil(() => h.Browser.WrongGameReads >= 2, 30);
        h.Browser.Game = "black-desert"; // the next stream is fine
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching && h.Service.CurrentChannel == "bravo", 30);
    }

    [Fact]
    public void A_single_wrong_game_poll_is_forgiven()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.Game = "just-chatting";
        h.AdvanceUntil(() => h.Browser.WrongGameReads == 1, 30);
        h.Browser.Game = "black-desert";
        h.Advance(120);
        Assert.Equal("alpha", h.Service.CurrentChannel);
        Assert.Equal(1, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void Stalled_stream_is_replaced_and_cooled_down()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.Freeze();
        h.AdvanceUntil(() => h.Service.CurrentChannel == "bravo" && h.Service.State == TwitchDropsState.Watching, 200);
        Assert.Equal(new[] { "alpha", "bravo" }, h.Browser.ChannelsOpened);

        // bravo stalls as well: alpha is still cooling down, so charlie is next
        h.Browser.Freeze();
        h.AdvanceUntil(() => h.Service.CurrentChannel == "charlie" && h.Service.State == TwitchDropsState.Watching, 200);
        Assert.Equal(new[] { "alpha", "bravo", "charlie" }, h.Browser.ChannelsOpened);
    }

    [Fact]
    public void A_stream_that_never_starts_is_skipped()
    {
        using var h = new DropsHarness();
        h.Browser.NeverStarts.Add("alpha");
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 120);
        Assert.Equal("bravo", h.Service.CurrentChannel);
        Assert.Equal(new[] { "alpha", "bravo" }, h.Browser.ChannelsOpened);
    }

    [Fact]
    public void Everything_cooling_down_waits_five_minutes()
    {
        using var h = new DropsHarness();
        h.Browser.Live = new() { new TwitchChannel("alpha", null) };
        h.Browser.NeverStarts.Add("alpha");
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.NoStreams, 120);
        Assert.Equal(1, h.Browser.ChannelOpens);
    }

    [Fact]
    public void Picking_a_cooling_down_channel_by_hand_tries_it_again()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.Freeze();
        h.AdvanceUntil(() => h.Service.CurrentChannel == "bravo" && h.Service.State == TwitchDropsState.Watching, 200);

        h.Browser.Unfreeze();
        h.Service.PreferChannel("alpha");
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching && h.Service.CurrentChannel == "alpha", 10);
        Assert.Equal(new[] { "alpha", "bravo", "alpha" }, h.Browser.ChannelsOpened);
    }

    [Fact]
    public void Retry_gives_cooling_down_streams_a_new_chance()
    {
        using var h = new DropsHarness();
        h.Browser.Live = new() { new TwitchChannel("alpha", null) };
        h.Browser.NeverStarts.Add("alpha");
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.NoStreams, 120);

        h.Browser.NeverStarts.Clear();
        h.Service.Retry();
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        Assert.Equal("alpha", h.Service.CurrentChannel);
    }

    [Fact]
    public void Swaps_every_15_minutes_through_every_stream_before_repeating()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Advance(14 * 60);
        Assert.Equal(new[] { "alpha" }, h.Browser.ChannelsOpened);
        h.AdvanceUntil(() => h.Browser.ChannelsOpened.Count == 4, 50 * 60);
        Assert.Equal(new[] { "alpha", "bravo", "charlie", "alpha" }, h.Browser.ChannelsOpened);
        Assert.Equal(4, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void A_hand_picked_stream_is_kept_at_the_swap_until_it_leaves_the_list()
    {
        using var h = new DropsHarness();
        h.Service.PreferChannel("bravo");
        h.ReachWatching("bravo");
        h.AdvanceUntil(() => h.Browser.ChannelsOpened.Count == 2, 16 * 60);
        Assert.Equal(new[] { "bravo", "bravo" }, h.Browser.ChannelsOpened);

        // It ended, but the page still plays something: only the list knows.
        h.Browser.Live.RemoveAll(c => c.Login == "bravo");
        h.AdvanceUntil(() => h.Service.CurrentChannel == "alpha" && h.Service.State == TwitchDropsState.Watching, 16 * 60);
    }

    [Fact]
    public void The_only_live_stream_is_opened_again_at_the_swap()
    {
        using var h = new DropsHarness();
        h.Browser.Live = new() { new TwitchChannel("alpha", null) };
        h.ReachWatching();
        h.AdvanceUntil(() => h.Browser.ChannelsOpened.Count == 2, 16 * 60);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        Assert.Equal("alpha", h.Service.CurrentChannel);
    }

    [Fact]
    public void Preferred_channel_is_chosen_and_switched_to_while_running()
    {
        using var h = new DropsHarness();
        h.Service.PreferChannel("Bravo");
        Assert.Equal("bravo", h.Service.PreferredChannel);
        h.Start();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        Assert.Equal("bravo", h.Service.CurrentChannel);

        h.Service.PreferChannel("charlie");
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching && h.Service.CurrentChannel == "charlie", 10);

        // not live: falls back to the first stream but stays preferred
        h.Service.PreferChannel("nobody_live");
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching && h.Service.CurrentChannel == "alpha", 10);
        Assert.Equal("nobody_live", h.Service.PreferredChannel);

        h.Service.PreferChannel(null);
        Assert.Null(h.Service.PreferredChannel);
        h.Service.PreferChannel("not a login!");
        Assert.Null(h.Service.PreferredChannel);
    }

    [Fact]
    public void Preferring_the_channel_already_watched_does_not_restart()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Service.PreferChannel("alpha");
        h.Ctx.Drain();
        h.Advance(60);
        Assert.Equal(1, h.Browser.DirectoryOpens);
    }

    [Fact]
    public void Watched_time_counts_only_progress_and_is_capped_per_poll()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        Assert.Equal(TimeSpan.Zero, h.Service.WatchedTime);

        h.Advance(13); // 3 s + first 10 s poll
        Assert.Equal(TimeSpan.FromSeconds(13), h.Service.WatchedTime);
        h.Advance(10);
        Assert.Equal(TimeSpan.FromSeconds(23), h.Service.WatchedTime);

        h.Browser.Freeze();
        h.Advance(20);
        Assert.Equal(TimeSpan.FromSeconds(23), h.Service.WatchedTime);
        h.Browser.Unfreeze();
        h.Advance(10);
        Assert.Equal(TimeSpan.FromSeconds(33), h.Service.WatchedTime);

        // the PC sleeps for an hour: the poll after it counts at most 15 s
        h.Time.Jump(TimeSpan.FromHours(1));
        h.Advance(1);
        Assert.Equal(TimeSpan.FromSeconds(48), h.Service.WatchedTime);
    }

    [Fact]
    public void Navigation_errors_back_off_30_60_120_240_then_5_minutes()
    {
        using var h = new DropsHarness();
        h.Browser.DirectoryFailures = 7;
        h.Start();
        Assert.Equal(TwitchDropsState.Error, h.Service.State);
        Assert.Contains("30 s", h.Service.StatusText);
        Assert.Equal(1, h.Browser.DirectoryOpens);

        h.Advance(29);
        Assert.Equal(1, h.Browser.DirectoryOpens);
        h.Advance(1);
        Assert.Equal(2, h.Browser.DirectoryOpens);
        h.Advance(59);
        Assert.Equal(2, h.Browser.DirectoryOpens);
        h.Advance(1);
        Assert.Equal(3, h.Browser.DirectoryOpens);
        h.Advance(120);
        Assert.Equal(4, h.Browser.DirectoryOpens);
        h.Advance(240);
        Assert.Equal(5, h.Browser.DirectoryOpens);
        h.Advance(299);
        Assert.Equal(5, h.Browser.DirectoryOpens);
        h.Advance(1);
        Assert.Equal(6, h.Browser.DirectoryOpens);
        h.Advance(300);
        Assert.Equal(7, h.Browser.DirectoryOpens);

        // the 8th attempt succeeds
        h.Advance(300);
        Assert.Equal(8, h.Browser.DirectoryOpens);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
    }

    [Fact]
    public void Retry_skips_the_error_back_off()
    {
        using var h = new DropsHarness();
        h.Browser.DirectoryFailures = 1;
        h.Start();
        Assert.Equal(TwitchDropsState.Error, h.Service.State);
        h.Service.Retry();
        h.Ctx.Drain();
        Assert.Equal(2, h.Browser.DirectoryOpens);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
    }

    [Fact]
    public void Back_off_resets_after_watching()
    {
        using var h = new DropsHarness();
        h.Browser.DirectoryFailures = 2; // 30 s, then 60 s
        h.Start();
        h.Advance(30);
        h.Advance(60);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);

        h.Browser.DirectoryFailures = 1;
        h.Browser.PathOverride = "elsewhere"; // leave the stream -> directory fails once
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Error, 30);
        Assert.Contains("30 s", h.Service.StatusText); // not 120 s
    }

    [Fact]
    public void Missing_runtime_is_a_dead_end_with_a_clear_message()
    {
        using var h = new DropsHarness();
        h.Browser.DirectoryFailures = 1;
        h.Browser.DirectoryError = new WebView2RuntimeNotFoundException("not installed");
        h.Start();
        Assert.False(h.Service.IsRunning);
        Assert.Equal(TwitchDropsState.Error, h.Service.State);
        Assert.Equal("Microsoft Edge WebView2 Runtime is missing", h.Service.StatusText);
        Assert.Equal(0, h.Time.Pending);
    }

    [Fact]
    public void A_dead_browser_process_starts_over_from_the_directory()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Browser.RaiseProcessFailed();
        h.Ctx.Drain();
        Assert.Equal(2, h.Browser.DirectoryOpens);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
    }

    [Fact]
    public void Start_twice_is_one_loop()
    {
        using var h = new DropsHarness();
        h.Start();
        h.Service.Start();
        h.Ctx.Drain();
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
        h.Advance(60);
        Assert.Equal(1, h.Browser.DirectoryOpens);
        Assert.Equal(1, h.Browser.ChannelOpens);
    }

    [Fact]
    public void Can_start_again_after_stop_with_a_fresh_session()
    {
        using var h = new DropsHarness();
        h.ReachWatching();
        h.Advance(30);
        Assert.True(h.Service.WatchedTime > TimeSpan.Zero);
        h.Stop();
        Assert.Equal(TwitchDropsState.Stopped, h.Service.State);

        h.Start();
        Assert.Equal(TimeSpan.Zero, h.Service.WatchedTime);
        h.AdvanceUntil(() => h.Service.State == TwitchDropsState.Watching, 10);
    }

    [Theory]
    [InlineData("finding")]
    [InlineData("signin")]
    [InlineData("nostreams")]
    [InlineData("starting")]
    [InlineData("watching")]
    [InlineData("error")]
    public void Stop_from_every_state_ends_the_loop_and_stops_the_browser(string where)
    {
        using var h = new DropsHarness();
        switch (where)
        {
            case "finding":
                h.Browser.DirectoryLoaded = false;
                h.Start();
                Assert.Equal(TwitchDropsState.Finding, h.Service.State);
                break;
            case "signin":
                h.Browser.SignedIn = false;
                h.Start();
                Assert.Equal(TwitchDropsState.NeedsSignIn, h.Service.State);
                break;
            case "nostreams":
                h.Browser.Live.Clear();
                h.Start();
                h.AdvanceUntil(() => h.Service.State == TwitchDropsState.NoStreams, 20);
                break;
            case "starting":
                h.Browser.NeverStarts.Add("alpha");
                h.Start();
                h.Advance(5);
                Assert.Equal(TwitchDropsState.Starting, h.Service.State);
                break;
            case "watching":
                h.ReachWatching();
                break;
            case "error":
                h.Browser.DirectoryFailures = 5;
                h.Start();
                Assert.Equal(TwitchDropsState.Error, h.Service.State);
                break;
        }

        Assert.True(h.Service.IsRunning);
        h.Stop();
        Assert.False(h.Service.IsRunning);
        Assert.Equal(TwitchDropsState.Stopped, h.Service.State);
        Assert.Equal(1, h.Browser.StopCalls);
        Assert.True(h.Browser.Background);
        Assert.Null(h.Service.CurrentChannel);
        Assert.Equal(0, h.Time.Pending);

        int opens = h.Browser.DirectoryOpens;
        h.Advance(3600);
        Assert.Equal(opens, h.Browser.DirectoryOpens); // really over
    }

    [Fact]
    public void Dispose_cancels_the_loop_but_leaves_the_browser_to_its_owner()
    {
        var h = new DropsHarness();
        h.ReachWatching();
        h.Service.Dispose();
        h.Ctx.Drain();
        Assert.False(h.Service.IsRunning);
        Assert.False(h.Browser.Disposed);
        h.Dispose();
    }

    [Fact]
    public void Changed_is_raised_and_player_commands_reach_the_browser()
    {
        using var h = new DropsHarness();
        int changes = 0;
        h.Service.Changed += (_, _) => changes++;
        h.ReachWatching();
        Assert.True(changes > 0);

        h.Service.ShowPlayer();
        Assert.True(h.Service.IsPlayerShown);
        h.Service.HidePlayer();
        Assert.False(h.Service.IsPlayerShown);

        Assert.True(h.Service.OpenInventoryAsync().IsCompletedSuccessfully);
        Assert.True(h.Service.OpenCampaignsAsync().IsCompletedSuccessfully);
        Assert.True(h.Service.SignInAsync().IsCompletedSuccessfully);
        Assert.Equal(new[] { TwitchDropsService.InventoryUrl, TwitchDropsService.CampaignsUrl, TwitchDropsService.SignInUrl },
            h.Browser.Windows);
    }
}
