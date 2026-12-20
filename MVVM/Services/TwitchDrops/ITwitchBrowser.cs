using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CenterHubNew.MVVM.Services.TwitchDrops
{
    /// <summary>One live channel from the Black Desert drops directory.</summary>
    public sealed record TwitchChannel(string Login, string? Title);

    /// <summary>What the directory page shows right now. <c>SignedIn</c> is null until the top nav has loaded.</summary>
    public sealed record DirectorySnapshot(bool Loaded, bool? SignedIn, IReadOnlyList<TwitchChannel> Channels);

    /// <summary>What the channel page shows right now. <c>Channel</c> is the first path segment, lower-cased.</summary>
    public sealed record PlayerSnapshot(string? Channel, bool HasVideo, bool Paused, double Position, string? GameSlug);

    /// <summary>
    /// A background browser that plays the real Twitch site like a hidden tab. Everything runs on the UI thread.
    /// No cookies, tokens or passwords are ever read or stored by CenterHub; the sign-in lives in WebView2's own profile.
    /// </summary>
    public interface ITwitchBrowser : IDisposable
    {
        Task OpenDirectoryAsync(CancellationToken ct);
        Task<DirectorySnapshot> ReadDirectoryAsync();
        Task OpenChannelAsync(string login, CancellationToken ct);
        Task<PlayerSnapshot> ReadPlayerAsync();

        /// <summary>true = the player is not rendered (cheaper); false = rendered, which Twitch needs to start playback.</summary>
        void SetBackground(bool background);

        /// <summary>Navigates the player to about:blank.</summary>
        Task StopAsync();

        bool IsPlayerWindowVisible { get; }
        void ShowPlayerWindow();
        void HidePlayerWindow();

        /// <summary>Opens (or reuses) a separate visible window, e.g. for signing in.</summary>
        Task OpenBrowserWindowAsync(string url);

        event EventHandler? BrowserWindowClosed;
        event EventHandler? PlayerWindowVisibilityChanged;
        event EventHandler? ProcessFailed;
    }
}
