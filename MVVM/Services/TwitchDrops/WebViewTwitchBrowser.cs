using System;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace CenterHubNew.MVVM.Services.TwitchDrops
{
    /// <summary>
    /// <see cref="ITwitchBrowser"/> on WebView2. The real Twitch site plays in a WebView2 hosted by a plain WinForms
    /// <see cref="Form"/> that is never shown unless the user asks for it (the player has to be "visible" once for Twitch
    /// to start; after that it keeps playing with the controller hidden). The tab is muted through
    /// <c>CoreWebView2.IsMuted</c>, which does not touch Twitch's own player controls.
    /// Everything runs on the UI thread (Avalonia pumps the Win32 messages WebView2 needs), so there is no
    /// ConfigureAwait(false) in here. The sign-in lives in WebView2's own profile folder; CenterHub never reads it.
    /// </summary>
    public sealed class WebViewTwitchBrowser : ITwitchBrowser
    {
        private static readonly Regex LoginRx = new("^[a-z0-9_]{2,25}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
        private const string DirectoryUrl = "https://www.twitch.tv/directory/category/black-desert?filter=drops";

        // Twitch's own saved quality preference: keeps bandwidth and GPU use low for a stream nobody watches.
        private const string PlayerInitScript =
            "(()=>{try{if(location.hostname==='www.twitch.tv')localStorage.setItem('video-quality','{\"default\":\"160p30\"}');}catch(e){}})();";

        private readonly string _userDataFolder;
        private readonly ILogger? _logger;
        private readonly AsyncOnce<CoreWebView2Environment> _env;
        private readonly AsyncOnce<Host> _playerOnce;
        private readonly AsyncOnce<Host> _windowOnce;
        private Host? _player;
        private Host? _window;
        private bool _background;
        private bool _disposed;

        public WebViewTwitchBrowser(string? userDataFolder = null, ILogger? logger = null)
        {
            _userDataFolder = userDataFolder ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CenterHub", "twitch-webview");
            _logger = logger;
            _env = new AsyncOnce<CoreWebView2Environment>(CreateEnvironmentAsync);
            _playerOnce = new AsyncOnce<Host>(CreatePlayerAsync);
            _windowOnce = new AsyncOnce<Host>(CreateWindowAsync);
        }

        public event EventHandler? BrowserWindowClosed;
        public event EventHandler? PlayerWindowVisibilityChanged;
        public event EventHandler? ProcessFailed;

        public bool IsPlayerWindowVisible => _player?.Form.Visible == true;

        // ---------------------------------------------------------------- environment / hosts

        private sealed class Host
        {
            public Host(Form form, CoreWebView2Controller controller)
            {
                Form = form;
                Controller = controller;
            }
            public Form Form { get; }
            public CoreWebView2Controller Controller { get; }
            public CoreWebView2 View => Controller.CoreWebView2;
            public bool Closed;
        }

        private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
        {
            Directory.CreateDirectory(_userDataFolder);
            var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
            return await CoreWebView2Environment.CreateAsync(null, _userDataFolder, options);
        }

        private static void FitToClient(Host host)
        {
            if (host.Form.WindowState == FormWindowState.Minimized) return; // client size is 0x0 then
            try { host.Controller.Bounds = new Rectangle(Point.Empty, host.Form.ClientSize); }
            catch (Exception) { /* controller already closed */ }
        }

        private static void ApplyCommonSettings(CoreWebView2 wv)
        {
            wv.IsMuted = true;
            wv.Settings.AreDefaultScriptDialogsEnabled = false;
            wv.Settings.AreDevToolsEnabled = false;
            wv.Settings.IsStatusBarEnabled = false;
            wv.Settings.IsPasswordAutosaveEnabled = false;
            wv.Settings.IsGeneralAutofillEnabled = false;
        }

        private async Task<Host> CreatePlayerAsync()
        {
            var env = await _env.GetAsync();
            ThrowIfDisposed();

            var form = new Form
            {
                Text = "Twitch Drops \u2014 player",
                StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(1280, 720),
            };
            try
            {
                _ = form.Handle; // force the native window without showing it
                var controller = await env.CreateCoreWebView2ControllerAsync(form.Handle);
                var host = new Host(form, controller);
                try
                {
                    FitToClient(host);
                    controller.IsVisible = !_background; // a player that was never visible does not start
                    ApplyCommonSettings(controller.CoreWebView2);
                    controller.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
                    controller.CoreWebView2.ProcessFailed += (_, e) => OnProcessFailed(host, e);
                    await controller.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PlayerInitScript);

                    form.Resize += (_, _) => FitToClient(host);
                    form.VisibleChanged += (_, _) =>
                    {
                        FitToClient(host);
                        ApplyPlayerVisibility();
                        PlayerWindowVisibilityChanged?.Invoke(this, EventArgs.Empty);
                    };
                    form.FormClosing += (_, e) =>
                    {
                        if (e.CloseReason == CloseReason.UserClosing)
                        {
                            e.Cancel = true;
                            form.Hide();
                        }
                    };
                }
                catch
                {
                    try { controller.Close(); } catch { }
                    throw;
                }

                if (_disposed)
                {
                    CloseHost(host);
                    throw new ObjectDisposedException(nameof(WebViewTwitchBrowser));
                }
                _player = host;
                return host;
            }
            catch
            {
                try { form.Dispose(); } catch { }
                throw;
            }
        }

        private async Task<Host> CreateWindowAsync()
        {
            var env = await _env.GetAsync();
            ThrowIfDisposed();

            var form = new Form
            {
                Text = "Twitch",
                StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(1100, 800),
            };
            try
            {
                _ = form.Handle;
                var controller = await env.CreateCoreWebView2ControllerAsync(form.Handle);
                var host = new Host(form, controller);
                try
                {
                    FitToClient(host);
                    controller.IsVisible = true;
                    var wv = controller.CoreWebView2;
                    ApplyCommonSettings(wv); // tab-muted, passwords never saved
                    wv.NewWindowRequested += (_, e) =>
                    {
                        e.Handled = true;
                        if (e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            wv.Navigate(e.Uri);
                    };
                    wv.DocumentTitleChanged += (_, _) => UpdateWindowTitle(host);
                    wv.SourceChanged += (_, _) => UpdateWindowTitle(host);
                    wv.ProcessFailed += (_, e) => OnProcessFailed(host, e);

                    form.Resize += (_, _) => FitToClient(host);
                    form.VisibleChanged += (_, _) => FitToClient(host);
                    form.FormClosed += (_, _) => OnWindowClosed(host);
                }
                catch
                {
                    try { controller.Close(); } catch { }
                    throw;
                }

                if (_disposed)
                {
                    CloseHost(host);
                    throw new ObjectDisposedException(nameof(WebViewTwitchBrowser));
                }
                _window = host;
                return host;
            }
            catch
            {
                try { form.Dispose(); } catch { }
                throw;
            }
        }

        private static void UpdateWindowTitle(Host host)
        {
            if (host.Closed) return;
            try
            {
                var wv = host.View;
                string site = "";
                if (Uri.TryCreate(wv.Source, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                    site = uri.Host;
                var title = wv.DocumentTitle;
                host.Form.Text = site.Length == 0 ? (title ?? "Twitch")
                    : string.IsNullOrWhiteSpace(title) || title == wv.Source ? site : $"{site} \u2014 {title}";
            }
            catch (Exception) { /* closing */ }
        }

        private void OnWindowClosed(Host host)
        {
            if (!host.Closed) CloseHost(host);
            if (ReferenceEquals(_window, host)) _window = null;
            _windowOnce.Reset();
            BrowserWindowClosed?.Invoke(this, EventArgs.Empty);
        }

        private void OnProcessFailed(Host host, CoreWebView2ProcessFailedEventArgs e)
        {
            if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited &&
                e.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited)
                return;

            _logger?.LogWarning("WebView2 process failed: {Kind}", e.ProcessFailedKind);
            bool isPlayer = ReferenceEquals(host, _player);
            bool isWindow = ReferenceEquals(host, _window);

            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                // The whole browser is gone: every controller and the environment must be recreated.
                DisposePlayer();
                DisposeWindow();
                _env.Reset();
            }
            else if (isPlayer) DisposePlayer();
            else if (isWindow) DisposeWindow();

            ProcessFailed?.Invoke(this, EventArgs.Empty);
        }

        private void DisposePlayer()
        {
            var p = _player;
            _player = null;
            _playerOnce.Reset();
            if (p is not null) CloseHost(p);
        }

        private void DisposeWindow()
        {
            var w = _window;
            _window = null;
            _windowOnce.Reset();
            if (w is not null)
            {
                bool raise = !w.Closed;
                CloseHost(w);
                if (raise) BrowserWindowClosed?.Invoke(this, EventArgs.Empty);
            }
        }

        private static void CloseHost(Host host)
        {
            if (host.Closed) return;
            host.Closed = true;
            try { host.Controller.Close(); } catch { }
            try { host.Form.Dispose(); } catch { }
        }

        private void ApplyPlayerVisibility()
        {
            var p = _player;
            if (p is null || p.Closed) return;
            try { p.Controller.IsVisible = !_background || p.Form.Visible; }
            catch (Exception) { /* closed */ }
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

        // ---------------------------------------------------------------- navigation / scripts

        private static async Task NavigateAsync(CoreWebView2 wv, string url, CancellationToken ct, TimeSpan timeout, bool strict = true)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? failure = null;
            void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
            {
                if (e.IsSuccess) { tcs.TrySetResult(true); return; }
                if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return; // superseded navigation
                failure = e.WebErrorStatus.ToString();
                tcs.TrySetResult(false);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
            wv.NavigationCompleted += Handler;
            try
            {
                wv.Navigate(url);
                bool ok;
                try { ok = await tcs.Task; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (strict) throw new IOException("Twitch took too long to load");
                    return;
                }
                if (!ok && strict)
                {
                    string host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
                    throw new IOException($"Could not load {host} ({failure})");
                }
            }
            finally
            {
                wv.NavigationCompleted -= Handler;
            }
        }

        public async Task OpenDirectoryAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            var host = await _playerOnce.GetAsync();
            await NavigateAsync(host.View, DirectoryUrl, ct, NavigationTimeout);
        }

        public async Task OpenChannelAsync(string login, CancellationToken ct)
        {
            ThrowIfDisposed();
            if (!LoginRx.IsMatch(login ?? "")) throw new ArgumentException("Not a valid Twitch channel name", nameof(login));
            var host = await _playerOnce.GetAsync();
            await NavigateAsync(host.View, "https://www.twitch.tv/" + login!.ToLowerInvariant(), ct, NavigationTimeout);
        }

        private async Task<string?> RunScriptAsync(Host? host, string script)
        {
            if (host is null || host.Closed) return null;
            try { return await host.View.ExecuteScriptAsync(script); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
                                          or ObjectDisposedException or InvalidCastException)
            {
                return null;
            }
        }

        public async Task<DirectorySnapshot> ReadDirectoryAsync() =>
            TwitchPageParser.ParseDirectory(await RunScriptAsync(_player, TwitchPageParser.DirectoryScript));

        public async Task<PlayerSnapshot> ReadPlayerAsync() =>
            TwitchPageParser.ParsePlayer(await RunScriptAsync(_player, TwitchPageParser.PlayerScript));

        /// <summary>Diagnostics only (tools\page-render twitch-probe): runs a read-only script in the player page.</summary>
        internal Task<string?> EvaluateForDiagnosticsAsync(string script) => RunScriptAsync(_player, script);

        public void SetBackground(bool background)
        {
            _background = background;
            ApplyPlayerVisibility();
        }

        public async Task StopAsync()
        {
            var p = _player;
            if (p is null || p.Closed || _disposed) return;
            try { await NavigateAsync(p.View, "about:blank", CancellationToken.None, TimeSpan.FromSeconds(5), strict: false); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Stopping the Twitch player failed"); }
        }

        // ---------------------------------------------------------------- windows

        public void ShowPlayerWindow() => _ = ShowPlayerWindowAsync();

        private async Task ShowPlayerWindowAsync()
        {
            try
            {
                if (_disposed) return;
                var host = await _playerOnce.GetAsync();
                if (host.Closed || _disposed) return;
                var area = Screen.FromPoint(Cursor.Position).WorkingArea;
                host.Form.StartPosition = FormStartPosition.Manual;
                host.Form.Location = new Point(area.Left + Math.Max(0, (area.Width - host.Form.Width) / 2), area.Top + Math.Max(0, (area.Height - host.Form.Height) / 2));
                host.Form.Show();
                host.Form.WindowState = FormWindowState.Normal;
                host.Form.Activate();
                host.Controller.IsVisible = true;
                FitToClient(host);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not show the Twitch player window");
            }
        }

        public void HidePlayerWindow()
        {
            var p = _player;
            if (p is null || p.Closed) return;
            p.Form.Hide(); // VisibleChanged restores the last SetBackground value
            ApplyPlayerVisibility();
        }

        public async Task OpenBrowserWindowAsync(string url)
        {
            ThrowIfDisposed();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("Only https addresses can be opened", nameof(url));

            var host = await _windowOnce.GetAsync();
            if (host.Closed || _disposed) return;
            host.Controller.IsVisible = true;
            host.View.Navigate(uri.AbsoluteUri);
            if (!host.Form.Visible) host.Form.Show();
            if (host.Form.WindowState == FormWindowState.Minimized) host.Form.WindowState = FormWindowState.Normal;
            host.Form.Activate();
            UpdateWindowTitle(host);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var p = _player; _player = null;
            var w = _window; _window = null;
            if (w is not null) CloseHost(w);
            if (p is not null) CloseHost(p);
            _playerOnce.Reset();
            _windowOnce.Reset();
            _env.Reset();
        }

        /// <summary>One shared creation task; a failure is not cached, so a later call retries.</summary>
        private sealed class AsyncOnce<T>
        {
            private readonly Func<Task<T>> _factory;
            private Task<T>? _task;

            public AsyncOnce(Func<Task<T>> factory) => _factory = factory;

            public async Task<T> GetAsync()
            {
                var t = _task ??= _factory();
                try { return await t; }
                catch
                {
                    if (ReferenceEquals(_task, t)) _task = null;
                    throw;
                }
            }

            public void Reset() => _task = null;
        }
    }
}
