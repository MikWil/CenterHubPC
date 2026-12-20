using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;
using CenterHubNew.MVVM.Services;
using CenterHubNew.MVVM.Services.TwitchDrops;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace CenterHubNew.MVVM.ViewModel
{
    /// <summary>One live channel in the list on the Twitch Drops page.</summary>
    public sealed partial class TwitchChannelItem : ObservableObject
    {
        public TwitchChannelItem(TwitchChannel channel)
        {
            Login = channel.Login;
            Title = channel.Title ?? "";
        }

        public string Login { get; }
        public string Title { get; }
        public bool HasTitle => Title.Length > 0;

        /// <summary>The one the user picked (stays picked while it is live).</summary>
        [ObservableProperty] private bool _isPreferred;
        /// <summary>The one being played right now.</summary>
        [ObservableProperty] private bool _isCurrent;
    }

    public partial class TwitchDropsViewModel : BaseViewModel
    {
        private readonly TwitchDropsService _service;
        private IReadOnlyList<TwitchChannel>? _shownChannels;
        private TwitchDropsState _lastState = TwitchDropsState.Stopped;
        private bool _watchedThisRun;

        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private bool _isWatching;
        [ObservableProperty] private bool _needsSignIn;
        [ObservableProperty] private bool _hasChannels;
        [ObservableProperty] private bool _isPlayerShown;
        [ObservableProperty] private bool _isAutomatic = true;
        [ObservableProperty] private string _statusTitle = "Not running";
        [ObservableProperty] private string _statusText = "Stopped";
        [ObservableProperty] private string _channelDisplay = "None";
        [ObservableProperty] private string _titleDisplay = "";
        [ObservableProperty] private bool _hasTitle;
        [ObservableProperty] private string _watchedDisplay = "0 min";
        [ObservableProperty] private string _startStopText = "Start";
        [ObservableProperty] private string _playerButtonText = "Show player";

        public ObservableCollection<TwitchChannelItem> Channels { get; } = new();

        public TwitchDropsViewModel(TwitchDropsService service, ILogger<TwitchDropsViewModel>? logger = null) : base(logger)
        {
            _service = service;
            _service.Changed += OnServiceChanged;
            Refresh();
        }

        private void OnServiceChanged(object? sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (Dispatcher.UIThread.CheckAccess()) Refresh();
            else Dispatcher.UIThread.Post(Refresh);
        }

        private void Refresh()
        {
            if (IsDisposed) return;
            var state = _service.State;

            IsRunning = _service.IsRunning;
            IsWatching = state == TwitchDropsState.Watching;
            NeedsSignIn = state == TwitchDropsState.NeedsSignIn;
            IsPlayerShown = _service.IsPlayerShown;
            StartStopText = IsRunning ? "Stop" : "Start";
            PlayerButtonText = IsPlayerShown ? "Hide player" : "Show player";
            StatusTitle = state switch
            {
                TwitchDropsState.Stopped => "Not running",
                TwitchDropsState.Finding => "Looking for a stream",
                TwitchDropsState.NeedsSignIn => "Sign-in needed",
                TwitchDropsState.NoStreams => "No streams right now",
                TwitchDropsState.Starting => "Starting the stream",
                TwitchDropsState.Watching => "Watching",
                _ => "Something went wrong",
            };
            StatusText = _service.StatusText;
            ChannelDisplay = _service.CurrentChannel ?? "None";
            TitleDisplay = _service.CurrentTitle ?? "";
            HasTitle = TitleDisplay.Length > 0;
            WatchedDisplay = FormatWatched(_service.WatchedTime);
            IsAutomatic = _service.PreferredChannel is null;

            if (!ReferenceEquals(_shownChannels, _service.Channels))
            {
                _shownChannels = _service.Channels;
                Channels.Clear();
                foreach (var c in _service.Channels) Channels.Add(new TwitchChannelItem(c));
            }
            HasChannels = Channels.Count > 0;
            foreach (var item in Channels)
            {
                item.IsPreferred = item.Login == _service.PreferredChannel;
                item.IsCurrent = item.Login == _service.CurrentChannel;
            }

            if (state != _lastState)
            {
                if (state == TwitchDropsState.Watching) _watchedThisRun = true;
                if (state == TwitchDropsState.Stopped) _watchedThisRun = false;
                if (state == TwitchDropsState.NeedsSignIn)
                    ToastService.Instance.Warning("Twitch Drops needs you to sign in to Twitch first");
                else if (state == TwitchDropsState.NoStreams && _watchedThisRun)
                    ToastService.Instance.Info("No Black Desert drops streams are live right now");
                _lastState = state;
            }
        }

        public static string FormatWatched(TimeSpan t)
        {
            int minutes = (int)t.TotalMinutes;
            return minutes >= 60 ? $"{minutes / 60} h {minutes % 60} min" : $"{minutes} min";
        }

        private void Fail(string what, Exception ex)
        {
            Logger?.LogWarning(ex, "Twitch Drops: {What} failed", what);
            ToastService.Instance.Error($"{what}: {ex.Message}");
        }

        [RelayCommand]
        private async Task StartStop()
        {
            if (IsDisposed) return;
            try
            {
                if (_service.IsRunning) await _service.StopAsync();
                else _service.Start();
            }
            catch (Exception ex) { Fail("Twitch Drops", ex); }
            Refresh();
        }

        [RelayCommand]
        private async Task SignIn()
        {
            if (IsDisposed) return;
            try { await _service.SignInAsync(); }
            catch (Exception ex) { Fail("Could not open the sign-in window", ex); }
        }

        [RelayCommand]
        private void Retry()
        {
            if (IsDisposed) return;
            try { _service.Retry(); }
            catch (Exception ex) { Fail("Twitch Drops", ex); }
        }

        [RelayCommand]
        private async Task OpenInventory()
        {
            if (IsDisposed) return;
            try { await _service.OpenInventoryAsync(); }
            catch (Exception ex) { Fail("Could not open the drops inventory", ex); }
        }

        [RelayCommand]
        private async Task OpenCampaigns()
        {
            if (IsDisposed) return;
            try { await _service.OpenCampaignsAsync(); }
            catch (Exception ex) { Fail("Could not open the campaigns", ex); }
        }

        [RelayCommand]
        private void TogglePlayer()
        {
            if (IsDisposed) return;
            try
            {
                if (_service.IsPlayerShown) _service.HidePlayer();
                else _service.ShowPlayer();
            }
            catch (Exception ex) { Fail("Twitch player", ex); }
            Refresh();
        }

        [RelayCommand]
        private void SelectChannel(TwitchChannelItem? item)
        {
            if (IsDisposed || item is null) return;
            try { _service.PreferChannel(item.Login); }
            catch (Exception ex) { Fail("Twitch Drops", ex); }
        }

        [RelayCommand]
        private void UseAutomatic()
        {
            if (IsDisposed) return;
            try { _service.PreferChannel(null); }
            catch (Exception ex) { Fail("Twitch Drops", ex); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _service.Changed -= OnServiceChanged;
            base.Dispose(disposing);
        }
    }
}
