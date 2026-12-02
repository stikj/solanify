using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SpotLite.Services;
using Forms = System.Windows.Forms;

namespace SpotLite;

public partial class MainWindow : Window
{
    private readonly PlayerSettings _settings;
    private readonly LibraryCacheDb _db = new();
    private readonly SpotifyAuthService _auth = new();
    private readonly SpotifyApiClient _spotify;
    private readonly AudioResolverService _resolver;
    private readonly EqualizerAudioPlayer _player = new();
    private readonly DiscordRpcClient _discord = new();
    private readonly GlobalMediaKeys _mediaKeys = new();
    private readonly AutoUpdaterService _updater = new();
    private UpdateInfo? _pendingUpdate;
    private bool _isUpdating;

    private sealed record SearchSuggestionItem(string Text, string SourceBadge, TrackItem? LocalTrack);

    private readonly ObservableCollection<TrackItem> _displayedTracks = new();
    private readonly ObservableCollection<PlaylistItem> _playlists = new();
    private readonly ObservableCollection<SearchSuggestionItem> _searchSuggestions = new();
    private readonly ObservableCollection<PlaylistItem> _searchPlaylists = new();
    private List<TrackItem> _searchTracks = new();
    private string _searchQuery = "";
    private string _searchTab = "All";
    private string _searchSourceLabel = "";
    private int _searchTrackOffset;
    private int _searchPlaylistOffset;
    private bool _searchHasMoreTracks;
    private bool _searchHasMorePlaylists;
    private bool _isLoadingMoreSearch;
    private PlaylistItem? _activeSearchPlaylist;
    private List<TrackItem> _forYouTracks = new();
    private List<TrackItem> _playQueue = new();
    private int _queueIndex = -1;
    private TrackItem? _currentTrack;

    // Accurate listening stats (excludes paused duration)
    private DateTimeOffset? _statsActiveStartUtc;
    private double _statsAccumulatedSec;

    private bool _isSeeking;
    private DateTimeOffset _seekHoldUntilUtc = DateTimeOffset.MinValue;
    private string _lastElapsedText = "";
    private string _lastTotalText = "";
    private bool _isSyncing;
    private bool _suppressPlaylistSelection;
    private bool _isClosingReal;
    private bool _isTrackLoading;
    private int _consecutivePlayErrors;
    private bool _showRemainingTime = true;
    private double _preMuteVolume = 0.8;
    private string _activePlaylistId = "FORYOU";
    private string _activeNavKey = "foryou";
    private string _viewMode = "Studio";
    private bool _vinylSpinning;
    private bool _isVideoActive;
    private string _activeVideoTrackId = "";
    private bool _syncingUi = true;
    private bool _suppressSuggest;
    private bool _prefetchedNext;
    private Color _dynamicCoverColor = ThemeColorHelper.DefaultPink;
    private BitmapSource? _currentCoverBmp;
    private BitmapSource? _currentBlurredBmp;

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _syncTimer;
    private readonly DispatcherTimer _volSaveTimer;
    private readonly DispatcherTimer _eqSaveTimer;
    private readonly DispatcherTimer _rpcRetryTimer;
    private readonly DispatcherTimer _suggestTimer;
    private readonly DispatcherTimer _updatePollTimer;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _loginCts;
    private CancellationTokenSource? _suggestCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _stageCts;
    private int _plannedNextIndex = -1;
    private TrackItem? _stagedTrack;
    private string _stagedKey = "";
    private int _stagedQueueIndex = -1;
    private string _stagedEngine = "Cached";
    private (BitmapSource? Cover, BitmapSource? Blurred, Color Accent)? _stagedArtwork;
    private bool _isStagingNext;
    private Forms.NotifyIcon? _trayIcon;

    public MainWindow()
    {
        InitializeComponent();

        _settings = PlayerSettings.Load();
        _spotify = new SpotifyApiClient(_auth);
        _resolver = new AudioResolverService(_db);

        TrackListBox.ItemsSource = _displayedTracks;
        PlaylistListBox.ItemsSource = _playlists;
        SearchSuggestList.ItemsSource = _searchSuggestions;
        SearchPlaylistsShelfItems.ItemsSource = _searchPlaylists;
        SearchPlaylistsGridItems.ItemsSource = _searchPlaylists;

        _player.Volume = (float)_settings.Volume;
        _player.SpeedRatio = _settings.PlaybackSpeed;
        _player.CrossfadeSeconds = _settings.GaplessEnabled ? _settings.CrossfadeSeconds : 0.0;
        _player.SetEqBands(_settings.EqBands);
        _player.PlaybackEnded += (_, _) => Dispatcher.Invoke(() =>
        {
            if (!_isTrackLoading)
                _ = PlayNextTrackAsync(isAutoAdvance: true);
        });
        _player.PlaybackFailed += (_, err) => Dispatcher.Invoke(() =>
        {
            if (!_isTrackLoading)
                _ = HandlePlaybackFailedAsync(err);
        });
        _player.GaplessSwitched += (_, stageKey) => Dispatcher.BeginInvoke(() => OnGaplessTrackSwitched(stageKey));

        _suggestTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _suggestTimer.Tick += async (_, _) => await PopulateSearchSuggestionsAsync();

        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!SearchSuggestList.IsKeyboardFocusWithin && SearchSuggestPopup != null)
                SearchSuggestPopup.IsOpen = false;
        });

        VolumeSlider.Value = _settings.Volume;
        SingleVolumeSlider.Value = _settings.Volume;
        _preMuteVolume = _settings.Volume > 0.05 ? _settings.Volume : 0.8;
        Topmost = _settings.AlwaysOnTop;
        Opacity = _settings.WindowOpacity;
        SpotifyClientIdBox.Text = _settings.SpotifyClientId;
        DiscordRpcCheck.IsChecked = _settings.DiscordRpcEnabled;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        PinkWhiteGradientCheck.IsChecked = _settings.PinkWhiteGradient;
        StudioBlurredCoverCheck.IsChecked = _settings.StudioBlurredCoverBg;
        AutoRadioCheck.IsChecked = _settings.AutoRadioEnabled;
        GaplessCheck.IsChecked = _settings.GaplessEnabled;
        CrossfadeSlider.Value = _settings.CrossfadeSeconds;
        UpdateCrossfadeLabel();
        CustomHexBox.Text = _settings.CustomAccentHex;
        if (AppVersionText != null) AppVersionText.Text = $"Solanify v{AutoUpdaterService.CurrentVersion}";
        SyncVisualSlidersToUi();
        ApplyEqSlidersToUi(_settings.EqBands);
        UpdateShuffleRepeatUi();
        UpdateCacheStatsUi();
        UpdatePinVisual();
        ApplySingleArtStyle(_settings.SingleCoverStyle, save: false);
        ApplyViewMode(_settings.ViewMode, save: false);
        ApplyThemeAndGradient();
        _syncingUi = false;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += UiTimer_Tick;

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(20, _settings.SyncIntervalSeconds)) };
        _syncTimer.Tick += async (_, _) =>
        {
            if (_auth.HasSavedSession && !_isSyncing)
                await SyncSpotifyLibraryAsync(silent: true);
        };
        _syncTimer.Start();

        _volSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _volSaveTimer.Tick += (_, _) => { _volSaveTimer.Stop(); _settings.Save(); };

        _eqSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _eqSaveTimer.Tick += (_, _) => { _eqSaveTimer.Stop(); _settings.Save(); };

        _rpcRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _rpcRetryTimer.Tick += async (_, _) =>
        {
            if (_settings.DiscordRpcEnabled && !_discord.IsConnected && !string.IsNullOrWhiteSpace(_settings.DiscordClientId))
                await UpdateDiscordPresenceAsync();
        };
        _rpcRetryTimer.Start();

        _updatePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        _updatePollTimer.Tick += async (_, _) =>
        {
            if (_pendingUpdate == null && !_isUpdating)
                await CheckForUpdatesAsync(userInitiated: false);
        };
        _updatePollTimer.Start();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _mediaKeys.Attach(this);
        _mediaKeys.PlayPausePressed += () => Dispatcher.Invoke(TogglePlayPause);
        _mediaKeys.NextPressed += () => Dispatcher.Invoke(() => _ = PlayNextTrackAsync());
        _mediaKeys.PreviousPressed += () => Dispatcher.Invoke(() => _ = PlayPreviousTrackAsync());
        _mediaKeys.StopPressed += () => Dispatcher.Invoke(() => _player.Stop());

        SetupSystemTray();
        ApplyAppIcon();
        LoadCachedPlaylistsIntoSidebar();
        UpdateNavHighlight();

        if (_settings.DiscordRpcEnabled && !string.IsNullOrWhiteSpace(_settings.DiscordClientId))
            _ = ReconnectDiscordInternalAsync();

        // Load randomized personalized For You on startup
        _ = LoadForYouAsync(forceRefresh: false, switchToTab: true);

        // Silent GitHub Releases auto-update check (2.5s after launch)
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);
            await Dispatcher.InvokeAsync(() => _ = CheckForUpdatesAsync(userInitiated: false));
        });

        if (_auth.HasSavedSession)
            await SyncSpotifyLibraryAsync(silent: true);
    }

    private async void CheckUpdatesBtn_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(userInitiated: true);

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (_isUpdating) return;
        if (userInitiated)
        {
            if (CheckUpdatesBtn != null) CheckUpdatesBtn.IsEnabled = false;
            SetStatus("Checking GitHub for updates...");
        }

        var info = await _updater.CheckForUpdateAsync(useEtag: !userInitiated);
        if (CheckUpdatesBtn != null) CheckUpdatesBtn.IsEnabled = true;

        if (info != null)
        {
            _pendingUpdate = info;
            _updatePollTimer.Stop();
            UpdateBannerText.Text = $"✨ Solanify {info.TagName} is available!";
            UpdateNowBtn.Content = "Update Now";
            UpdateNowBtn.IsEnabled = true;
            UpdateBanner.Visibility = Visibility.Visible;
            SetStatus($"Update available: {info.TagName}");
        }
        else if (userInitiated)
        {
            SetStatus($"You're up to date (v{AutoUpdaterService.CurrentVersion})");
        }
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null || _isUpdating) return;
        _isUpdating = true;
        UpdateNowBtn.IsEnabled = false;
        UpdateNowBtn.Content = "Downloading...";
        SetStatus($"Downloading Solanify {_pendingUpdate.TagName}...");

        var progress = new Progress<int>(pct =>
        {
            UpdateBannerText.Text = $"Downloading {_pendingUpdate.TagName}... {pct}%";
        });

        bool launched = await _updater.DownloadAndApplyUpdateAsync(_pendingUpdate, progress);
        if (launched)
        {
            UpdateBannerText.Text = "Installing update & restarting...";
            _isClosingReal = true;
            Close();
        }
        else
        {
            _isUpdating = false;
            UpdateNowBtn.IsEnabled = true;
            UpdateNowBtn.Content = "Retry";
            UpdateBannerText.Text = "Update download failed — try again";
            SetStatus("Update failed");
        }
    }

    private void DismissUpdateBanner_Click(object sender, RoutedEventArgs e) =>
        UpdateBanner.Visibility = Visibility.Collapsed;

    // ==================== WINDOW CHROME ====================

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settings.AlwaysOnTop = Topmost;
        _settings.Save();
        UpdatePinVisual();
        SetStatus(Topmost ? "Pinned on top" : "Unpinned");
    }

    private void UpdatePinVisual()
    {
        if (PinBtn == null) return;
        PinBtn.Foreground = Topmost
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : new SolidColorBrush(Color.FromRgb(156, 165, 184));
    }

    private void SwitchViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode)
            ApplyViewMode(mode, save: true);
    }

    private void OpenSingleMode_Click(object sender, MouseButtonEventArgs e) => ApplyViewMode("Single", save: true);

    private void ApplyViewMode(string mode, bool save = true)
    {
        _viewMode = mode == "Single" ? "Single" : "Studio";
        if (save) { _settings.ViewMode = _viewMode; _settings.Save(); }

        if (_viewMode == "Single")
        {
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;
            StudioWorkspace.Visibility = Visibility.Collapsed;
            StudioBottomBar.Visibility = Visibility.Collapsed;
            SearchHostBorder.Visibility = Visibility.Collapsed;
            if (SearchSuggestPopup != null) SearchSuggestPopup.IsOpen = false;
            BrandTitleText.Visibility = Visibility.Collapsed;
            TopStatusText.Visibility = Visibility.Collapsed;
            MaxRestoreBtn.Visibility = Visibility.Collapsed;
            SingleView.Visibility = Visibility.Visible;

            MinWidth = 396;
            MinHeight = 560;
            Width = 396;
            Height = 595;
            if (_currentTrack != null && _settings.SingleVideoMode != "Off" && !_isTrackLoading)
                _ = TryLoadSingleVideoAsync(_currentTrack, _playCts?.Token ?? CancellationToken.None);
        }
        else
        {
            StopSingleVideo();
            SingleView.Visibility = Visibility.Collapsed;
            StudioWorkspace.Visibility = Visibility.Visible;
            StudioBottomBar.Visibility = Visibility.Visible;
            SearchHostBorder.Visibility = Visibility.Visible;
            BrandTitleText.Visibility = Visibility.Visible;
            TopStatusText.Visibility = Visibility.Visible;
            MaxRestoreBtn.Visibility = Visibility.Visible;

            MinWidth = 880;
            MinHeight = 560;
            if (WindowState == WindowState.Normal)
            {
                Width = 1120;
                Height = 700;
            }
        }

        EnsureWindowOnWorkArea();
        UpdateModeButtons();
        UpdateVinylAnimation();
        ApplyThemeAndGradient();
        SyncSliderUiFromPlayer();
        GC.Collect(1, GCCollectionMode.Optimized);
    }

    private void EnsureWindowOnWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (Left + Width > wa.Right) Left = Math.Max(wa.Left + 12, wa.Right - Width - 16);
        if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top + 12, (wa.Height - Height) / 2.0 + wa.Top);
        if (Left < wa.Left) Left = wa.Left + 12;
        if (Top < wa.Top) Top = wa.Top + 12;
    }

    private void UpdateModeButtons()
    {
        if (ModeStudioBtn == null || ModeSingleBtn == null) return;
        var soft = (Brush)Application.Current.Resources["AccentSoftBrush"];
        var muted = new SolidColorBrush(Color.FromRgb(160, 168, 186));

        ModeStudioBtn.Background = _viewMode == "Studio" ? soft : Brushes.Transparent;
        ModeStudioBtn.Foreground = _viewMode == "Studio" ? Brushes.White : muted;
        ModeSingleBtn.Background = _viewMode == "Single" ? soft : Brushes.Transparent;
        ModeSingleBtn.Foreground = _viewMode == "Single" ? Brushes.White : muted;
    }

    private void SingleArtStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string style)
            ApplySingleArtStyle(style, save: true);
    }

    private void SingleVideoMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string vmode) return;
        _settings.SingleVideoMode = vmode is "Off" or "AutoFrame" or "AutoBackdrop" ? vmode : "AutoFrame";
        _settings.Save();
        StopSingleVideo();
        if (_viewMode == "Single" && _currentTrack != null && _settings.SingleVideoMode != "Off" && !_isTrackLoading)
            _ = TryLoadSingleVideoAsync(_currentTrack, _playCts?.Token ?? CancellationToken.None);
        UpdateThemeControlsUi();
        ApplyThemeAndGradient();
        SetStatus($"Single Video: {_settings.SingleVideoMode}");
    }

    private void ApplySingleArtStyle(string style, bool save)
    {
        _settings.SingleCoverStyle = style == "Cover" ? "Cover" : "Vinyl";
        if (save) _settings.Save();
        UpdateSingleArtVisibility();
        UpdateThemeControlsUi();
        UpdateVinylAnimation();
    }

    private void UpdateSingleArtVisibility()
    {
        bool frameVideo = _isVideoActive && _settings.SingleVideoMode == "AutoFrame";
        bool isVinyl = _settings.SingleCoverStyle == "Vinyl";
        if (SingleVideoFrame != null) SingleVideoFrame.Visibility = frameVideo ? Visibility.Visible : Visibility.Collapsed;
        if (SingleCoverArt != null) SingleCoverArt.Visibility = (!frameVideo && !isVinyl) ? Visibility.Visible : Visibility.Collapsed;
        if (SingleVinylArt != null) SingleVinylArt.Visibility = (!frameVideo && isVinyl) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateVinylAnimation()
    {
        try
        {
            if (FindResource("VinylSpinStoryboard") is not System.Windows.Media.Animation.Storyboard sb) return;
            bool shouldSpin = _viewMode == "Single"
                && _settings.SingleCoverStyle == "Vinyl"
                && !(_isVideoActive && _settings.SingleVideoMode == "AutoFrame")
                && _player.IsPlaying;
            if (shouldSpin)
            {
                if (!_vinylSpinning) { sb.Begin(this, true); _vinylSpinning = true; }
                else sb.Resume(this);
            }
            else if (_vinylSpinning)
            {
                sb.Pause(this);
            }
        }
        catch { }
    }

    private void SetupSystemTray()
    {
        try
        {
            var (_, trayIco) = IconHelper.LoadAppIcons(_settings.CustomIconPath);

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = trayIco ?? System.Drawing.SystemIcons.Application,
                Text = "Solanify",
                Visible = _settings.MinimizeToTray
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show Solanify", null, (_, _) => Dispatcher.BeginInvoke(RestoreFromTray));
            menu.Items.Add("Play / Pause", null, (_, _) => Dispatcher.BeginInvoke(TogglePlayPause));
            menu.Items.Add("Next Track", null, (_, _) => Dispatcher.BeginInvoke(() => _ = PlayNextTrackAsync()));
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => Dispatcher.BeginInvoke(() => { _isClosingReal = true; Close(); }));
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
        }
        catch (Exception ex) { AppLogger.Log("Tray.Init", ex); }
    }

    private void ApplyAppIcon()
    {
        try
        {
            var (wpfImg, trayIco) = IconHelper.LoadAppIcons(_settings.CustomIconPath);
            if (wpfImg != null)
            {
                Icon = wpfImg;
                if (BrandLogoImage != null) BrandLogoImage.Source = wpfImg;
                if (SettingsIconPreview != null) SettingsIconPreview.Source = wpfImg;
            }
            if (_trayIcon != null && trayIco != null)
                _trayIcon.Icon = trayIco;
        }
        catch (Exception ex) { AppLogger.Log("AppIcon.Apply", ex); }
    }

    private void ChooseCustomIcon_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose Custom App Icon Image",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.ico)|*.png;*.jpg;*.jpeg;*.bmp;*.ico|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var (pngPath, _) = IconHelper.SaveCustomIcon(dlg.FileName);
            _settings.CustomIconPath = pngPath;
            _settings.Save();
            ApplyAppIcon();
            SetStatus("Custom app icon updated!");
        }
        catch (Exception ex)
        {
            AppLogger.Log("CustomIcon.Choose", ex);
            SetStatus("Could not load that image file");
        }
    }

    private void ResetCustomIcon_Click(object sender, RoutedEventArgs e)
    {
        IconHelper.ClearCustomIcon();
        _settings.CustomIconPath = "";
        _settings.Save();
        ApplyAppIcon();
        SetStatus("Restored default Solanify icon");
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isClosingReal && _settings.MinimizeToTray)
        {
            if (_trayIcon != null) _trayIcon.Visible = true;
            e.Cancel = true;
            Hide();
            return;
        }

        try { _playCts?.Cancel(); } catch { }
        try { _loginCts?.Cancel(); } catch { }
        try { _suggestCts?.Cancel(); } catch { }
        ClearStagedNextTrack();

        RecordCurrentTrackStats();
        _volSaveTimer.Stop();
        _eqSaveTimer.Stop();
        _rpcRetryTimer.Stop();
        _uiTimer.Stop();
        _syncTimer.Stop();
        _suggestTimer.Stop();
        _updatePollTimer.Stop();
        _settings.Save();
        StopSingleVideo();
        _mediaKeys.Dispose();
        _player.Dispose();
        _discord.Dispose();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Application.Current.Shutdown();
    }

    // ==================== THEME, DYNAMIC COLOR & PINK/WHITE GRADIENT ====================

    private void ApplyThemeAndGradient()
    {
        Color accent = _settings.ThemeMode switch
        {
            "Pink" => ThemeColorHelper.DefaultPink,
            "Custom" => ThemeColorHelper.ParseHex(_settings.CustomAccentHex, ThemeColorHelper.DefaultPink),
            _ => _dynamicCoverColor
        };

        Application.Current.Resources["AccentBrush"] = new SolidColorBrush(accent);
        Application.Current.Resources["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb(44, accent.R, accent.G, accent.B));
        Application.Current.Resources["AccentHoverBrush"] = new SolidColorBrush(Color.FromRgb(
            (byte)Math.Min(255, accent.R + 24),
            (byte)Math.Min(255, accent.G + 24),
            (byte)Math.Min(255, accent.B + 24)));

        bool singlePinkWhite = _viewMode == "Single" && _settings.SingleBgMode == "PinkWhite";
        bool usePinkWhite = _settings.PinkWhiteGradient || singlePinkWhite;
        if (_viewMode == "Single" && _settings.SingleBgMode == "PinkWhite")
            accent = ThemeColorHelper.DefaultPink;

        if (RootBackdrop != null)
            RootBackdrop.Background = ThemeColorHelper.BuildAmbientGradient(accent, usePinkWhite, _settings.GradientDirection, _settings.GradientIntensity);

        bool showStudioBlur = false;
        if (SingleBlurBgLayer != null)
        {
            bool showBgVideo = _viewMode == "Single" && _isVideoActive && _settings.SingleVideoMode == "AutoBackdrop";
            bool showSingleBlur = _viewMode == "Single" && !showBgVideo && _settings.SingleBgMode == "BlurredArt" && _currentBlurredBmp != null;
            showStudioBlur = _viewMode == "Studio" && _settings.StudioBlurredCoverBg && _currentBlurredBmp != null;
            bool showBlurImg = showSingleBlur || showStudioBlur;
            SingleBlurBgLayer.Visibility = (showBlurImg || showBgVideo) ? Visibility.Visible : Visibility.Collapsed;
            if (SingleBlurBgImage != null)
            {
                SingleBlurBgImage.Visibility = showBlurImg ? Visibility.Visible : Visibility.Collapsed;
                SingleBlurBgImage.Opacity = _settings.BlurBgBrightness;
            }
            if (SingleBgVideoPlayer != null)
            {
                SingleBgVideoPlayer.Visibility = showBgVideo ? Visibility.Visible : Visibility.Collapsed;
                SingleBgVideoPlayer.Opacity = _settings.BlurBgBrightness;
            }
            if (SingleBlurScrim != null)
                SingleBlurScrim.Background = ThemeColorHelper.BuildCoverMatchedScrim(_dynamicCoverColor, _settings.BlurBgBrightness);
        }

        Application.Current.Resources["SurfaceDark"] = new SolidColorBrush(showStudioBlur ? Color.FromArgb(0x5C, 0x0F, 0x12, 0x1A) : Color.FromArgb(0x9E, 0x10, 0x13, 0x1B));
        Application.Current.Resources["SurfaceCard"] = new SolidColorBrush(showStudioBlur ? Color.FromArgb(0x6E, 0x14, 0x18, 0x22) : Color.FromArgb(0xAA, 0x18, 0x1C, 0x24));
        Application.Current.Resources["BorderSubtle"] = new SolidColorBrush(showStudioBlur ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        if (TopBarBorder != null)
            TopBarBorder.Background = new SolidColorBrush(showStudioBlur ? Color.FromArgb(0x52, 0x0D, 0x0F, 0x15) : Color.FromArgb(0x66, 0x0D, 0x0F, 0x15));
        if (StudioBottomBar != null)
            StudioBottomBar.Background = new SolidColorBrush(showStudioBlur ? Color.FromArgb(0x64, 0x0D, 0x0F, 0x15) : Color.FromArgb(0x80, 0x0D, 0x0F, 0x15));

        Opacity = _settings.WindowOpacity;
        UpdateThemeControlsUi();
        UpdateModeButtons();
        UpdatePinVisual();
        UpdateNavHighlight();
        UpdateShuffleRepeatUi();
    }

    private void SyncVisualSlidersToUi()
    {
        bool prev = _syncingUi;
        _syncingUi = true;
        if (IntensitySlider != null) IntensitySlider.Value = _settings.GradientIntensity;
        if (IntensityLabel != null) IntensityLabel.Text = $"{Math.Round(_settings.GradientIntensity * 100):0}%";

        if (BlurSlider != null) BlurSlider.Value = _settings.BlurBgBrightness;
        if (BlurLabel != null) BlurLabel.Text = $"{Math.Round(_settings.BlurBgBrightness * 100):0}%";

        if (OpacitySlider != null) OpacitySlider.Value = _settings.WindowOpacity;
        if (OpacityLabel != null) OpacityLabel.Text = $"{Math.Round(_settings.WindowOpacity * 100):0}%";
        _syncingUi = prev;
    }

    private void UpdateThemeControlsUi()
    {
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var soft = (Brush)Application.Current.Resources["AccentSoftBrush"];
        var ghostBg = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
        var ghostBd = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));

        void MarkBtn(Button? b, bool on)
        {
            if (b == null) return;
            b.Background = on ? soft : ghostBg;
            b.BorderBrush = on ? accent : ghostBd;
        }

        MarkBtn(ThemeDynamicBtn, _settings.ThemeMode == "Dynamic");
        MarkBtn(ThemePinkBtn, _settings.ThemeMode == "Pink");
        MarkBtn(ThemeCustomBtn, _settings.ThemeMode == "Custom");

        MarkBtn(GradDiagBtn, _settings.GradientDirection == "Diagonal");
        MarkBtn(GradSpotBtn, _settings.GradientDirection == "Spotlight");
        MarkBtn(GradVertBtn, _settings.GradientDirection == "Vertical");
        MarkBtn(GradSolidBtn, _settings.GradientDirection == "Solid");

        MarkBtn(SettingsArtCoverBtn, _settings.SingleCoverStyle == "Cover");
        MarkBtn(SettingsArtVinylBtn, _settings.SingleCoverStyle == "Vinyl");

        MarkBtn(SettingsVidOffBtn, _settings.SingleVideoMode == "Off");
        MarkBtn(SettingsVidFrameBtn, _settings.SingleVideoMode == "AutoFrame");
        MarkBtn(SettingsVidBackdropBtn, _settings.SingleVideoMode == "AutoBackdrop");

        MarkBtn(SettingsBgBlurBtn, _settings.SingleBgMode == "BlurredArt");
        MarkBtn(SettingsBgMusicBtn, _settings.SingleBgMode == "MusicColor");
        MarkBtn(SettingsBgPinkWhiteBtn, _settings.SingleBgMode == "PinkWhite");
        MarkBtn(SettingsBgCustomBtn, _settings.SingleBgMode == "Custom");
    }

    private void SingleBgMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string bgMode) return;
        _settings.SingleBgMode = bgMode;
        if (bgMode == "MusicColor") _settings.ThemeMode = "Dynamic";
        else if (bgMode == "Custom") _settings.ThemeMode = "Custom";
        _settings.Save();
        ApplyThemeAndGradient();
    }

    private void GradDir_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string dir) return;
        _settings.GradientDirection = dir;
        _settings.Save();
        ApplyThemeAndGradient();
    }

    private void IntensitySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi) return;
        _settings.GradientIntensity = Math.Clamp(e.NewValue, 0.0, 1.0);
        SyncVisualSlidersToUi();
        ApplyThemeAndGradient();
        _volSaveTimer.Stop();
        _volSaveTimer.Start();
    }

    private void BlurSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi) return;
        _settings.BlurBgBrightness = Math.Clamp(e.NewValue, 0.25, 0.95);
        SyncVisualSlidersToUi();
        ApplyThemeAndGradient();
        _volSaveTimer.Stop();
        _volSaveTimer.Start();
    }

    private void OpacitySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi) return;
        _settings.WindowOpacity = Math.Clamp(e.NewValue, 0.78, 1.0);
        SyncVisualSlidersToUi();
        ApplyThemeAndGradient();
        _volSaveTimer.Stop();
        _volSaveTimer.Start();
    }

    private void QuickTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _settings.ThemeMode = mode is "Pink" or "Custom" ? mode : "Dynamic";
        _settings.Save();
        ApplyThemeAndGradient();
        SetStatus($"Theme: {_settings.ThemeMode}");
    }

    private void QuickColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _settings.CustomAccentHex = hex;
        _settings.ThemeMode = "Custom";
        if (CustomHexBox != null) CustomHexBox.Text = hex;
        _settings.Save();
        ApplyThemeAndGradient();
        SetStatus($"Accent: {hex}");
    }

    private void PinkWhiteGradientCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.PinkWhiteGradient = PinkWhiteGradientCheck.IsChecked == true;
        _settings.Save();
        ApplyThemeAndGradient();
    }

    private void StudioBlurredCoverCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.StudioBlurredCoverBg = StudioBlurredCoverCheck.IsChecked == true;
        _settings.Save();
        ApplyThemeAndGradient();
    }

    private void ApplyCustomHex_Click(object sender, RoutedEventArgs e)
    {
        string hex = CustomHexBox.Text.Trim();
        Color parsed = ThemeColorHelper.ParseHex(hex, ThemeColorHelper.DefaultPink);
        _settings.CustomAccentHex = $"#{parsed.R:X2}{parsed.G:X2}{parsed.B:X2}";
        CustomHexBox.Text = _settings.CustomAccentHex;
        _settings.ThemeMode = "Custom";
        _settings.Save();
        ApplyThemeAndGradient();
        SetStatus($"Custom color: {_settings.CustomAccentHex}");
    }

    // ==================== FOR YOU & RADIO ====================

    private async Task LoadForYouAsync(bool forceRefresh, bool switchToTab)
    {
        if (!forceRefresh && _forYouTracks.Count > 0)
        {
            if (switchToTab)
            {
                _activePlaylistId = "FORYOU";
                SwitchPanel(TracksPanel, "foryou");
                MarkTrackFlags(_forYouTracks);
                ShowTracksInUi("For You", "Personalized randomized mix", _forYouTracks);
            }
            return;
        }

        if (switchToTab)
        {
            _activePlaylistId = "FORYOU";
            SwitchPanel(TracksPanel, "foryou");
            ShowTracksInUi("For You", "Building randomized mix...", new List<TrackItem>());
        }
        SetStatus("Personalizing For You...");

        try
        {
            var seeds = _db.GetPersonalizedSeeds(20);
            var generated = await _spotify.GetSmartForYouTracksAsync(seeds, _resolver, 24);
            if (generated.Count == 0)
                generated = await _resolver.GenerateForYouTracksAsync(seeds, 20);
            if (generated.Count > 0)
            {
                _forYouTracks = generated;
                MarkTrackFlags(_forYouTracks);
                if (_activePlaylistId == "FORYOU")
                {
                    string sub = seeds.Count > 0
                        ? $"Learned from your Liked Songs & plays • {_forYouTracks.Count} tracks"
                        : $"Spotify randomized mix • {_forYouTracks.Count} tracks";
                    ShowTracksInUi("For You", sub, _forYouTracks);
                }
                SetStatus($"For You ready ({_forYouTracks.Count} tracks)");
            }
            else
            {
                if (_activePlaylistId == "FORYOU")
                    ShowTracksInUi("For You", "Search or paste a Spotify URL to start", new List<TrackItem>());
                SetStatus("Ready");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("ForYou.Load", ex);
            SetStatus("Ready");
        }
    }

    private async void NavForYou_Click(object sender, RoutedEventArgs e)
    {
        PlaylistListBox.SelectedItem = null;
        await LoadForYouAsync(forceRefresh: false, switchToTab: true);
    }

    private async void RefreshForYou_Click(object sender, RoutedEventArgs e) =>
        await LoadForYouAsync(forceRefresh: true, switchToTab: true);

    private async void StartRadio_Click(object sender, RoutedEventArgs e)
    {
        TrackItem? seed = _currentTrack
            ?? (TrackListBox.SelectedItem as TrackItem)
            ?? (_displayedTracks.Count > 0 ? _displayedTracks[Random.Shared.Next(_displayedTracks.Count)] : null)
            ?? (_forYouTracks.Count > 0 ? _forYouTracks[Random.Shared.Next(_forYouTracks.Count)] : null);

        if (seed == null)
        {
            SetStatus("Play or load a song first to start Radio");
            return;
        }
        await StartRadioFromTrackAsync(seed);
    }

    private async Task StartRadioFromTrackAsync(TrackItem seed)
    {
        SetStatus($"Starting Radio from '{seed.Title}'...");
        var related = _auth.HasSavedSession
            ? await _spotify.SearchTracksAsync(seed.Artist, 18)
            : new List<TrackItem>();
        if (related.Count < 8)
        {
            var spMix = await _spotify.GetSpotifyForYouTracksAsync(new List<(string, string)> { (seed.Title, seed.Artist) }, 16);
            related.AddRange(spMix);
        }
        if (related.Count == 0)
            related = await _resolver.SearchRelatedTracksAsync(seed, 16);
        var radioQueue = new List<TrackItem> { seed };
        foreach (var r in related)
        {
            if (!radioQueue.Any(x => x.Id == r.Id))
                radioQueue.Add(r);
        }

        MarkTrackFlags(radioQueue);
        _activePlaylistId = "RADIO";
        SwitchPanel(TracksPanel, "foryou");
        ShowTracksInUi($"Radio • {seed.Title}", $"{radioQueue.Count} tracks • Based on {seed.Artist}", radioQueue);
        await PlayTrackAsync(radioQueue[0], radioQueue);
    }

    // ==================== LIBRARY & REAL-TIME SYNC ====================

    private void LoadCachedPlaylistsIntoSidebar()
    {
        var playlists = _db.GetPlaylists();
        _playlists.Clear();
        foreach (var p in playlists) _playlists.Add(p);
    }

    private async Task SyncSpotifyLibraryAsync(bool silent)
    {
        if (_isSyncing || !_auth.HasSavedSession) return;
        _isSyncing = true;
        if (!silent) SetStatus("Syncing Spotify library...");

        try
        {
            var profile = await _spotify.GetCurrentUserAsync();
            if (profile != null)
                AuthStatusText.Text = $"Connected as {profile.DisplayName} — Real-time sync active";

            var likedTask = _spotify.GetLikedSongsAsync(2000);
            var playlistsTask = _spotify.GetUserPlaylistsAsync();
            await Task.WhenAll(likedTask, playlistsTask);
            bool likedOk = _spotify.LastApiOk;

            var liked = likedTask.Result;
            var playlists = playlistsTask.Result;

            if (liked.Count > 0 || likedOk) _db.ReplaceLikedTracks(liked);
            if (playlists.Count > 0) _db.ReplaceRemotePlaylists(playlists);

            var mergedPlaylists = _db.GetPlaylists();
            string selectedId = (PlaylistListBox.SelectedItem as PlaylistItem)?.Id ?? "";
            _suppressPlaylistSelection = true;
            try
            {
                _playlists.Clear();
                foreach (var p in mergedPlaylists) _playlists.Add(p);
                if (!string.IsNullOrEmpty(selectedId))
                {
                    var match = _playlists.FirstOrDefault(p => p.Id == selectedId);
                    if (match != null) PlaylistListBox.SelectedItem = match;
                }
            }
            finally
            {
                _suppressPlaylistSelection = false;
            }

            if (_activePlaylistId == "LIKED" && (liked.Count > 0 || likedOk))
            {
                MarkTrackFlags(liked);
                ShowTracksInUi("Liked Songs", $"{liked.Count} songs • Synced {DateTime.Now:HH:mm}", liked);
            }
            else if (!string.IsNullOrEmpty(_activePlaylistId) && _activePlaylistId is not ("SEARCH" or "LIKED" or "DOWNLOADS" or "FORYOU" or "RADIO"))
            {
                var currentPl = _playlists.FirstOrDefault(x => x.Id == _activePlaylistId);
                if (currentPl != null && !currentPl.IsLocalOnly)
                {
                    var plTracks = await _spotify.GetPlaylistTracksAsync(_activePlaylistId);
                    if (plTracks.Count > 0)
                    {
                        MarkTrackFlags(plTracks);
                        _db.SavePlaylistTracks(_activePlaylistId, plTracks);
                        ShowTracksInUi(currentPl.Name, $"{plTracks.Count} songs • Synced {DateTime.Now:HH:mm}", plTracks);
                    }
                }
            }

            if (!silent)
            {
                if (liked.Count == 0 && playlists.Count == 0 && !string.IsNullOrWhiteSpace(_spotify.LastError))
                    SetStatus($"Spotify sync error ({_spotify.LastError}) — check Premium / Dev Mode allowlist");
                else
                    SetStatus($"Synced {liked.Count} liked, {playlists.Count} playlists");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Sync.Library", ex);
            if (!silent) SetStatus("Sync failed — check connection");
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void MarkTrackFlags(List<TrackItem> tracks)
    {
        var likedIds = _db.GetLikedTrackIds();
        foreach (var t in tracks)
        {
            t.IsLiked = likedIds.Contains(t.Id);
            t.IsDownloaded = AudioResolverService.IsTrackDownloaded(t, _settings.DownloadDirectory);
        }
    }

    private void ShowTracksInUi(string title, string subtitle, List<TrackItem> tracks)
    {
        ViewHeaderTitle.Text = title;
        ViewHeaderSubtitle.Text = subtitle;
        _displayedTracks.Clear();
        foreach (var t in tracks)
        {
            t.IsPlaying = _currentTrack != null && t.Id == _currentTrack.Id;
            _displayedTracks.Add(t);
        }
        RefreshForYouBtn.Visibility = _activePlaylistId == "FORYOU" ? Visibility.Visible : Visibility.Collapsed;
        OpenDownloadsFolderHeaderBtn.Visibility = _activePlaylistId == "DOWNLOADS" ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchChromeVisibility();
    }

    private void UpdateSearchChromeVisibility()
    {
        bool isSearch = _activePlaylistId == "SEARCH";
        bool isSearchPl = _activePlaylistId == "SEARCH_PL";

        if (SearchBackBtn != null)
            SearchBackBtn.Visibility = isSearchPl ? Visibility.Visible : Visibility.Collapsed;
        if (SaveSearchPlaylistBtn != null)
            SaveSearchPlaylistBtn.Visibility = isSearchPl && _activeSearchPlaylist != null ? Visibility.Visible : Visibility.Collapsed;

        if (SearchControlsBar != null)
            SearchControlsBar.Visibility = isSearch ? Visibility.Visible : Visibility.Collapsed;

        if (!isSearch)
        {
            if (SearchPlaylistsShelf != null) SearchPlaylistsShelf.Visibility = Visibility.Collapsed;
            if (SearchPlaylistsGridScroll != null) SearchPlaylistsGridScroll.Visibility = Visibility.Collapsed;
            if (TrackListBox != null) TrackListBox.Visibility = Visibility.Visible;
            if (SearchLoadMoreBar != null) SearchLoadMoreBar.Visibility = Visibility.Collapsed;
            return;
        }

        if (SearchTabAllBtn != null) SearchTabAllBtn.Content = "All";
        if (SearchTabSongsBtn != null) SearchTabSongsBtn.Content = $"Songs ({_searchTracks.Count})";
        if (SearchTabPlaylistsBtn != null) SearchTabPlaylistsBtn.Content = $"Playlists ({_searchPlaylists.Count})";
        if (SearchSourceBadge != null)
            SearchSourceBadge.Text = string.IsNullOrWhiteSpace(_searchSourceLabel) ? "SEARCH" : _searchSourceLabel.ToUpperInvariant();

        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var soft = (Brush)Application.Current.Resources["AccentSoftBrush"];
        var normalBorder = (Brush)Application.Current.Resources["BorderSubtle"];
        void StyleTab(Button? btn, bool active)
        {
            if (btn == null) return;
            btn.Background = active ? soft : Brushes.Transparent;
            btn.BorderBrush = active ? accent : normalBorder;
            btn.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(180, 190, 206));
        }
        StyleTab(SearchTabAllBtn, _searchTab == "All");
        StyleTab(SearchTabSongsBtn, _searchTab == "Songs");
        StyleTab(SearchTabPlaylistsBtn, _searchTab == "Playlists");

        bool showShelf = _searchTab == "All" && _searchPlaylists.Count > 0;
        bool showGrid = _searchTab == "Playlists";

        if (SearchPlaylistsShelf != null) SearchPlaylistsShelf.Visibility = showShelf ? Visibility.Visible : Visibility.Collapsed;
        if (SearchPlaylistsGridScroll != null) SearchPlaylistsGridScroll.Visibility = showGrid ? Visibility.Visible : Visibility.Collapsed;
        if (TrackListBox != null) TrackListBox.Visibility = showGrid ? Visibility.Collapsed : Visibility.Visible;

        bool canLoadMore = _searchTab == "Playlists" ? _searchHasMorePlaylists : _searchHasMoreTracks;
        if (SearchLoadMoreBar != null)
            SearchLoadMoreBar.Visibility = canLoadMore ? Visibility.Visible : Visibility.Collapsed;
        if (LoadMoreSearchBtn != null)
        {
            LoadMoreSearchBtn.IsEnabled = !_isLoadingMoreSearch;
            LoadMoreSearchBtn.Content = _isLoadingMoreSearch
                ? "Loading more..."
                : (_searchTab == "Playlists" ? "Load More Playlists" : "Load More Songs");
        }
    }

    // ==================== OPTIMIZED STREAM-FIRST PLAYBACK ENGINE ====================

    private async Task PlayTrackAsync(TrackItem track, List<TrackItem>? newQueue = null, bool isAutoAdvance = false)
    {
        RecordCurrentTrackStats();

        _playCts?.Cancel();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;

        ClearStagedNextTrack();
        _plannedNextIndex = -1;

        _uiTimer.Stop();
        _player.Stop();
        StopSingleVideo();
        _isTrackLoading = true;
        _isSeeking = false;
        _seekHoldUntilUtc = DateTimeOffset.MinValue;
        _lastElapsedText = "";
        _lastTotalText = "";
        var estDur = track.DurationMs > 0 ? TimeSpan.FromMilliseconds(track.DurationMs) : TimeSpan.Zero;
        if (SeekSlider != null) { SeekSlider.Value = 0; SeekSlider.TotalDuration = estDur; SeekSlider.SetTrackSeed(track.Id); SeekSlider.UpdateLiveAudio(0f, false); }
        if (SingleSeekSlider != null) { SingleSeekSlider.Value = 0; SingleSeekSlider.TotalDuration = estDur; SingleSeekSlider.SetTrackSeed(track.Id); SingleSeekSlider.UpdateLiveAudio(0f, false); }
        SetLoadingOverlay(true, track.Title);

        if (newQueue != null && newQueue.Count > 0)
        {
            _consecutivePlayErrors = 0;
            _playQueue = new List<TrackItem>(newQueue);
            _queueIndex = _playQueue.FindIndex(t => t.Id == track.Id);
            if (_queueIndex < 0) _queueIndex = 0;
        }

        if (_currentTrack != null) _currentTrack.IsPlaying = false;
        _currentTrack = track;
        _currentTrack.IsPlaying = true;
        foreach (var item in _displayedTracks)
            item.IsPlaying = item.Id == track.Id;

        _prefetchedNext = false;
        UpdateNowPlayingUi(track);
        UpdatePlayPauseGlyph(false);
        UpdateVinylAnimation();
        ElapsedTimeText.Text = "0:00";
        SingleElapsedText.Text = "0:00";
        TotalTimeText.Text = track.DurationText;
        SingleTotalTimeText.Text = track.DurationText;
        AudioEngineBadge.Text = "LOADING";
        SetStatus($"Loading '{track.Title}'...");

        _ = LoadArtworkBundleAndApplyAsync(track.ThumbnailUrl, track.Id);

        var resolved = await _resolver.ResolveAudioAsync(track, ct, forceLocalFile: false, downloadFolder: _settings.DownloadDirectory);
        if (ct.IsCancellationRequested) return;

        if (resolved == null)
        {
            _isTrackLoading = false;
            SetLoadingOverlay(false);
            AudioEngineBadge.Text = "UNAVAILABLE";
            UpdatePlayPauseGlyph(false);
            _consecutivePlayErrors++;
            if (isAutoAdvance && _consecutivePlayErrors < 4 && _playQueue.Count > 1)
            {
                SetStatus($"Unavailable on YouTube/SoundCloud: '{track.Title}' — skipping...");
                await Task.Delay(500, ct);
                if (!ct.IsCancellationRequested) await PlayNextTrackAsync(isAutoAdvance: true);
            }
            else
            {
                SetStatus($"Unavailable on YouTube/SoundCloud: '{track.Title}'");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(resolved.VideoId))
            track.YouTubeVideoId = resolved.VideoId;

        var fallbackDur = track.DurationMs > 0 ? TimeSpan.FromMilliseconds(track.DurationMs) : (TimeSpan?)null;
        bool ok = await Task.Run(() => _player.OpenAndPlay(resolved.StreamUri, null, ct, fallbackDur), ct);
        if (ct.IsCancellationRequested) return;

        if (!ok)
        {
            // Evict any bad memoized URL or corrupted cache file before retrying with a fresh verified MP4 download
            _resolver.InvalidateTrackCache(track.Id, deleteDiskCache: resolved.IsLocalFile);
            SetStatus("Retrying with verified audio...");
            var localResolved = await _resolver.ResolveAudioAsync(track, ct, forceLocalFile: true, downloadFolder: _settings.DownloadDirectory);
            if (ct.IsCancellationRequested) return;
            if (localResolved != null)
            {
                resolved = localResolved;
                ok = await Task.Run(() => _player.OpenAndPlay(resolved.StreamUri, null, ct, fallbackDur), ct);
            }
        }

        if (ct.IsCancellationRequested) return;
        _isTrackLoading = false;
        SetLoadingOverlay(false);

        if (!ok)
        {
            _resolver.InvalidateTrackCache(track.Id, deleteDiskCache: true);
            AudioEngineBadge.Text = "ERROR";
            UpdatePlayPauseGlyph(false);
            _consecutivePlayErrors++;
            if (isAutoAdvance && _consecutivePlayErrors < 4 && _playQueue.Count > 1)
            {
                SetStatus($"Playback failed for '{track.Title}' — skipping...");
                await Task.Delay(500, ct);
                if (!ct.IsCancellationRequested) await PlayNextTrackAsync(isAutoAdvance: true);
            }
            else
            {
                SetStatus($"Unavailable on YouTube/SoundCloud: '{track.Title}'");
            }
            return;
        }

        _consecutivePlayErrors = 0;

        AudioEngineBadge.Text = resolved.SourceEngine switch
        {
            "Saved" => "SAVED",
            "Cached" => "CACHED",
            "Stream" => "STREAM",
            "SoundCloud" => "SC",
            "Preview" => "PREVIEW",
            _ => "FAST"
        };

        _statsAccumulatedSec = 0;
        _statsActiveStartUtc = DateTimeOffset.UtcNow;
        var actualDur = _player.Duration;
        if (actualDur.TotalSeconds <= 0.5 && track.DurationMs > 500)
            actualDur = TimeSpan.FromMilliseconds(track.DurationMs);
        if (SeekSlider != null) { SeekSlider.TotalDuration = actualDur; SeekSlider.Value = 0; }
        if (SingleSeekSlider != null) { SingleSeekSlider.TotalDuration = actualDur; SingleSeekSlider.Value = 0; }
        _uiTimer.Start();
        UpdatePlayPauseGlyph(true);
        UpdateVinylAnimation();
        SetStatus(resolved.SourceEngine == "Preview"
            ? $"Playing Spotify Preview (30s) • {track.Title}"
            : $"Playing • {track.Title}");
        UpdateCacheStatsUi();
        _ = UpdateDiscordPresenceAsync();

        if (_viewMode == "Single" && _settings.SingleVideoMode != "Off")
            _ = TryLoadSingleVideoAsync(track, ct);

        _plannedNextIndex = ComputeNextQueueIndex();
        PrefetchUpcomingTracks(2);
        if (_settings.GaplessEnabled && actualDur.TotalSeconds > 2 && actualDur.TotalSeconds <= 35)
            _ = StageNextTrackForGaplessAsync();
    }

    private void SetLoadingOverlay(bool loading, string? trackTitle = null)
    {
        if (TopLoadingBar != null)
            TopLoadingBar.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (SingleLoadingOverlay != null)
            SingleLoadingOverlay.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (SingleLoadingTrackText != null && !string.IsNullOrWhiteSpace(trackTitle))
            SingleLoadingTrackText.Text = trackTitle;
    }

    private async Task TryLoadSingleVideoAsync(TrackItem track, CancellationToken ct)
    {
        if (_viewMode != "Single" || _settings.SingleVideoMode == "Off") return;
        string vid = track.YouTubeVideoId ?? "";
        if (string.IsNullOrWhiteSpace(vid) && track.Id.StartsWith("yt:", StringComparison.OrdinalIgnoreCase))
            vid = track.Id[3..];
        if (string.IsNullOrWhiteSpace(vid))
            vid = _db.GetCachedYouTubeId(track.Id) ?? "";
        if (string.IsNullOrWhiteSpace(vid)) return;

        var videoUri = await _resolver.ResolveVideoStreamAsync(vid, ct);
        if (ct.IsCancellationRequested || videoUri == null || _currentTrack?.Id != track.Id || _viewMode != "Single")
            return;

        Dispatcher.Invoke(() =>
        {
            if (ct.IsCancellationRequested || _currentTrack?.Id != track.Id || _viewMode != "Single") return;

            var player = _settings.SingleVideoMode == "AutoBackdrop" ? SingleBgVideoPlayer : SingleFrameVideoPlayer;
            var other = _settings.SingleVideoMode == "AutoBackdrop" ? SingleFrameVideoPlayer : SingleBgVideoPlayer;
            try
            {
                other?.Stop();
                if (other != null) other.Source = null;

                if (player != null)
                {
                    player.IsMuted = true;
                    player.Volume = 0;
                    player.Source = videoUri;
                    var pos = _player.Position;
                    if (pos > TimeSpan.FromSeconds(0.5))
                        player.Position = pos;
                    if (_player.IsPlaying) player.Play();
                    else player.Pause();

                    _isVideoActive = true;
                    _activeVideoTrackId = track.Id;
                    UpdateSingleArtVisibility();
                    UpdateVinylAnimation();
                    ApplyThemeAndGradient();
                }
            }
            catch
            {
                StopSingleVideo();
            }
        });
    }

    private void StopSingleVideo()
    {
        _isVideoActive = false;
        _activeVideoTrackId = "";
        try
        {
            if (SingleFrameVideoPlayer != null)
            {
                SingleFrameVideoPlayer.Stop();
                SingleFrameVideoPlayer.Source = null;
            }
            if (SingleBgVideoPlayer != null)
            {
                SingleBgVideoPlayer.Stop();
                SingleBgVideoPlayer.Source = null;
            }
        }
        catch { }
        UpdateSingleArtVisibility();
        UpdateVinylAnimation();
        if (SingleBlurBgLayer != null) ApplyThemeAndGradient();
    }

    private void SyncVideoPlaybackState(bool playing)
    {
        if (!_isVideoActive || _viewMode != "Single") return;
        var player = _settings.SingleVideoMode == "AutoBackdrop" ? SingleBgVideoPlayer : SingleFrameVideoPlayer;
        if (player == null) return;
        try
        {
            if (playing) player.Play();
            else player.Pause();
        }
        catch { }
    }

    private void SyncVideoPosition(TimeSpan pos)
    {
        if (!_isVideoActive || _viewMode != "Single") return;
        var player = _settings.SingleVideoMode == "AutoBackdrop" ? SingleBgVideoPlayer : SingleFrameVideoPlayer;
        if (player == null) return;
        try { player.Position = pos; } catch { }
    }

    private void SingleVideo_MediaEnded(object? sender, RoutedEventArgs e)
    {
        if (!_isVideoActive || sender is not MediaElement me) return;
        try
        {
            me.Position = TimeSpan.Zero;
            if (_player.IsPlaying) me.Play();
        }
        catch { }
    }

    private void SingleVideo_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        StopSingleVideo();
    }

    private async Task LoadArtworkBundleAndApplyAsync(string? thumbUrl, string trackId)
    {
        var (cover, blurred, accent) = await ThemeColorHelper.LoadArtworkBundleAsync(thumbUrl);
        Dispatcher.Invoke(() =>
        {
            if (_currentTrack?.Id != trackId) return;
            _currentCoverBmp = cover;
            _currentBlurredBmp = blurred;
            _dynamicCoverColor = accent;

            if (NowPlayingCover != null) NowPlayingCover.Source = cover;
            if (SingleCoverBrush != null) SingleCoverBrush.ImageSource = cover;
            if (SingleVinylBrush != null) SingleVinylBrush.ImageSource = cover;
            if (SingleBlurBgImage != null) SingleBlurBgImage.Source = blurred;

            ApplyThemeAndGradient();
        });
    }

    private int ComputeNextQueueIndex()
    {
        if (_playQueue.Count == 0) return -1;
        if (_settings.RepeatMode == 2) return _queueIndex;
        if (_settings.ShuffleEnabled && _playQueue.Count > 1)
        {
            int nextIdx = Random.Shared.Next(_playQueue.Count);
            if (nextIdx == _queueIndex) nextIdx = (nextIdx + 1) % _playQueue.Count;
            return nextIdx;
        }
        int next = _queueIndex + 1;
        if (next >= _playQueue.Count)
            return _settings.RepeatMode == 1 ? 0 : -1;
        return next;
    }

    private void ClearStagedNextTrack()
    {
        try { _stageCts?.Cancel(); } catch { }
        try { _stageCts?.Dispose(); } catch { }
        _stageCts = null;
        _isStagingNext = false;
        _stagedTrack = null;
        _stagedKey = "";
        _stagedQueueIndex = -1;
        _stagedArtwork = null;
        _player.ClearQueuedGapless();
    }

    private void PrefetchUpcomingTracks(int count)
    {
        if (_playQueue.Count == 0) return;
        if (_plannedNextIndex >= 0 && _plannedNextIndex < _playQueue.Count)
            _resolver.PrefetchInBackground(_playQueue[_plannedNextIndex], _settings.DownloadDirectory);

        if (_playQueue.Count <= 1 || _settings.ShuffleEnabled || _settings.RepeatMode == 2) return;
        for (int i = 1; i <= count; i++)
        {
            int idx = _queueIndex + i;
            if (idx >= _playQueue.Count)
            {
                if (_settings.RepeatMode == 1) idx %= _playQueue.Count;
                else break;
            }
            if (idx >= 0 && idx < _playQueue.Count)
                _resolver.PrefetchInBackground(_playQueue[idx], _settings.DownloadDirectory);
        }
    }

    private async Task StageNextTrackForGaplessAsync()
    {
        if (_isStagingNext || _stagedTrack != null || !_settings.GaplessEnabled || _currentTrack == null)
            return;

        _isStagingNext = true;
        _stageCts?.Cancel();
        _stageCts = new CancellationTokenSource();
        var ct = _stageCts.Token;
        string currentId = _currentTrack.Id;

        try
        {
            if (_plannedNextIndex < 0)
            {
                if (_settings.AutoRadioEnabled && _playQueue.Count > 0)
                {
                    var more = await _resolver.SearchRelatedTracksAsync(_currentTrack, 12, ct);
                    if (ct.IsCancellationRequested || _currentTrack?.Id != currentId) return;
                    var fresh = more.Where(m => !_playQueue.Any(q => q.Id == m.Id)).ToList();
                    if (fresh.Count > 0)
                    {
                        MarkTrackFlags(fresh);
                        int startIdx = _playQueue.Count;
                        _playQueue.AddRange(fresh);
                        _plannedNextIndex = startIdx;
                    }
                }
                else if (_settings.RepeatMode == 2)
                {
                    _plannedNextIndex = _queueIndex;
                }
            }

            if (_plannedNextIndex < 0 || _plannedNextIndex >= _playQueue.Count)
                return;

            var candidateIndices = new List<int> { _plannedNextIndex };
            if (!_settings.ShuffleEnabled && _settings.RepeatMode != 2)
            {
                for (int step = 1; step <= 2; step++)
                {
                    int alt = _plannedNextIndex + step;
                    if (alt >= _playQueue.Count)
                    {
                        if (_settings.RepeatMode == 1) alt %= _playQueue.Count;
                        else break;
                    }
                    if (!candidateIndices.Contains(alt)) candidateIndices.Add(alt);
                }
            }

            foreach (int idx in candidateIndices)
            {
                if (ct.IsCancellationRequested || _currentTrack?.Id != currentId) return;
                var candidateTrack = _playQueue[idx];
                var artTask = ThemeColorHelper.LoadArtworkBundleAsync(candidateTrack.ThumbnailUrl);
                var resolved = await _resolver.ResolveAudioAsync(candidateTrack, ct, forceLocalFile: true, downloadFolder: _settings.DownloadDirectory);
                if (ct.IsCancellationRequested || _currentTrack?.Id != currentId) return;
                if (resolved == null) continue;

                if (!string.IsNullOrWhiteSpace(resolved.VideoId))
                    candidateTrack.YouTubeVideoId = resolved.VideoId;

                var fallbackDur = candidateTrack.DurationMs > 0 ? TimeSpan.FromMilliseconds(candidateTrack.DurationMs) : (TimeSpan?)null;
                string stageKey = Guid.NewGuid().ToString("N");
                bool queued = await Task.Run(() => _player.QueueGaplessNext(resolved.StreamUri, stageKey, fallbackDur), ct);
                if (!queued) continue;

                var art = await artTask;
                if (ct.IsCancellationRequested || _currentTrack?.Id != currentId)
                {
                    _player.ClearQueuedGapless();
                    return;
                }

                _stagedTrack = candidateTrack;
                _stagedKey = stageKey;
                _stagedQueueIndex = idx;
                _stagedEngine = resolved.SourceEngine;
                _stagedArtwork = art;
                _plannedNextIndex = idx;
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Log("Gapless.StageNext", ex);
        }
        finally
        {
            _isStagingNext = false;
        }
    }

    private void OnGaplessTrackSwitched(string stageKey)
    {
        if (string.IsNullOrEmpty(stageKey) || stageKey != _stagedKey || _stagedTrack == null)
            return;

        var nextTrack = _stagedTrack;
        int nextIdx = _stagedQueueIndex;
        string nextEngine = _stagedEngine;
        var preloadedArt = _stagedArtwork;

        _stagedTrack = null;
        _stagedKey = "";
        _stagedQueueIndex = -1;
        _stagedArtwork = null;
        _isStagingNext = false;

        RecordCurrentTrackStats();

        _queueIndex = nextIdx >= 0 ? nextIdx : _queueIndex;
        if (_currentTrack != null) _currentTrack.IsPlaying = false;
        _currentTrack = nextTrack;
        _currentTrack.IsPlaying = true;
        foreach (var item in _displayedTracks)
            item.IsPlaying = item.Id == nextTrack.Id;

        _consecutivePlayErrors = 0;
        _prefetchedNext = false;
        _isTrackLoading = false;
        _isSeeking = false;
        _seekHoldUntilUtc = DateTimeOffset.MinValue;
        _lastElapsedText = "";
        _lastTotalText = "";
        SetLoadingOverlay(false);

        UpdateNowPlayingUi(nextTrack);
        AudioEngineBadge.Text = nextEngine switch
        {
            "Saved" => "SAVED",
            "Cached" => "CACHED",
            "Stream" => "STREAM",
            "SoundCloud" => "SC",
            "Preview" => "PREVIEW",
            _ => "CACHED"
        };

        _statsAccumulatedSec = 0;
        _statsActiveStartUtc = DateTimeOffset.UtcNow;
        var actualDur = _player.Duration;
        if (actualDur.TotalSeconds <= 0.5 && nextTrack.DurationMs > 500)
            actualDur = TimeSpan.FromMilliseconds(nextTrack.DurationMs);

        if (SeekSlider != null)
        {
            SeekSlider.TotalDuration = actualDur;
            SeekSlider.SetTrackSeed(nextTrack.Id);
            SeekSlider.Value = 0;
        }
        if (SingleSeekSlider != null)
        {
            SingleSeekSlider.TotalDuration = actualDur;
            SingleSeekSlider.SetTrackSeed(nextTrack.Id);
            SingleSeekSlider.Value = 0;
        }
        SyncSliderUiFromPlayer();
        UpdatePlayPauseGlyph(true);
        UpdateVinylAnimation();
        SetStatus(nextEngine == "Preview"
            ? $"Playing Spotify Preview (30s) • {nextTrack.Title}"
            : $"Playing • {nextTrack.Title}");
        UpdateCacheStatsUi();

        if (preloadedArt.HasValue)
        {
            var (cover, blurred, accent) = preloadedArt.Value;
            _currentCoverBmp = cover;
            _currentBlurredBmp = blurred;
            _dynamicCoverColor = accent;
            if (NowPlayingCover != null) NowPlayingCover.Source = cover;
            if (SingleCoverBrush != null) SingleCoverBrush.ImageSource = cover;
            if (SingleVinylBrush != null) SingleVinylBrush.ImageSource = cover;
            if (SingleBlurBgImage != null) SingleBlurBgImage.Source = blurred;
            ApplyThemeAndGradient();
        }
        else
        {
            _ = LoadArtworkBundleAndApplyAsync(nextTrack.ThumbnailUrl, nextTrack.Id);
        }

        StopSingleVideo();
        if (_viewMode == "Single" && _settings.SingleVideoMode != "Off")
            _ = TryLoadSingleVideoAsync(nextTrack, _playCts?.Token ?? CancellationToken.None);

        _ = UpdateDiscordPresenceAsync();
        _plannedNextIndex = ComputeNextQueueIndex();
        PrefetchUpcomingTracks(2);
        if (_settings.GaplessEnabled && actualDur.TotalSeconds > 2 && actualDur.TotalSeconds <= 35)
            _ = StageNextTrackForGaplessAsync();
    }

    private void LoadCoverArtAsync(string url, string trackId)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            NowPlayingCover.Source = null;
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(url, UriKind.Absolute);
            bmp.DecodePixelWidth = 120;
            bmp.CacheOption = BitmapCacheOption.OnDemand;
            bmp.EndInit();
            if (_currentTrack?.Id == trackId)
                NowPlayingCover.Source = bmp;
        }
        catch { }
    }

    private async Task PlayNextTrackAsync(bool isAutoAdvance = false)
    {
        if (_playQueue.Count == 0) return;

        if (_settings.RepeatMode == 2 && _currentTrack != null)
        {
            await PlayTrackAsync(_currentTrack, isAutoAdvance: isAutoAdvance);
            return;
        }

        int nextIdx;
        if (_settings.ShuffleEnabled && _playQueue.Count > 1)
        {
            if (_plannedNextIndex >= 0 && _plannedNextIndex < _playQueue.Count && _plannedNextIndex != _queueIndex)
            {
                nextIdx = _plannedNextIndex;
            }
            else
            {
                nextIdx = Random.Shared.Next(_playQueue.Count);
                if (nextIdx == _queueIndex) nextIdx = (nextIdx + 1) % _playQueue.Count;
            }
        }
        else
        {
            nextIdx = _queueIndex + 1;
            if (nextIdx >= _playQueue.Count)
            {
                if (_settings.RepeatMode == 1)
                {
                    nextIdx = 0;
                }
                else if (_settings.AutoRadioEnabled && _currentTrack != null)
                {
                    SetStatus("Radio: finding next track...");
                    var more = await _resolver.SearchRelatedTracksAsync(_currentTrack, 12);
                    var fresh = more.Where(m => !_playQueue.Any(q => q.Id == m.Id)).ToList();
                    if (fresh.Count > 0)
                    {
                        MarkTrackFlags(fresh);
                        int startIdx = _playQueue.Count;
                        _playQueue.AddRange(fresh);
                        _queueIndex = startIdx;
                        await PlayTrackAsync(_playQueue[startIdx], isAutoAdvance: isAutoAdvance);
                        return;
                    }
                    UpdatePlayPauseGlyph(false);
                    SetStatus("Queue finished");
                    return;
                }
                else
                {
                    UpdatePlayPauseGlyph(false);
                    SetStatus("Queue finished");
                    return;
                }
            }
        }

        _queueIndex = nextIdx;
        await PlayTrackAsync(_playQueue[_queueIndex], isAutoAdvance: isAutoAdvance);
    }

    private async Task PlayPreviousTrackAsync()
    {
        if (_playQueue.Count == 0) return;
        if (_player.Position.TotalSeconds > 4)
        {
            _seekHoldUntilUtc = DateTimeOffset.UtcNow.AddSeconds(2);
            _lastElapsedText = "";
            _lastTotalText = "";
            if (SeekSlider != null) SeekSlider.Value = 0;
            if (SingleSeekSlider != null) SingleSeekSlider.Value = 0;
            UpdateSeekPreviewUi(0);
            SyncVideoPosition(TimeSpan.Zero);
            await _player.SeekAsync(TimeSpan.Zero);
            _seekHoldUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(180);
            _ = UpdateDiscordPresenceAsync();
            return;
        }

        _queueIndex = _queueIndex <= 0 ? _playQueue.Count - 1 : _queueIndex - 1;
        await PlayTrackAsync(_playQueue[_queueIndex]);
    }

    private void TogglePlayPause()
    {
        if (_player.IsPlaying)
        {
            if (_statsActiveStartUtc.HasValue)
            {
                _statsAccumulatedSec += (DateTimeOffset.UtcNow - _statsActiveStartUtc.Value).TotalSeconds;
                _statsActiveStartUtc = null;
            }
            _player.Pause();
            _uiTimer.Stop();
            SeekSlider?.UpdateLiveAudio(0f, false);
            SingleSeekSlider?.UpdateLiveAudio(0f, false);
            SyncVideoPlaybackState(false);
            UpdatePlayPauseGlyph(false);
            UpdateVinylAnimation();
            SetStatus("Paused");
            _ = UpdateDiscordPresenceAsync();
        }
        else if (_player.TryResume())
        {
            _statsActiveStartUtc = DateTimeOffset.UtcNow;
            _uiTimer.Start();
            SyncVideoPlaybackState(true);
            UpdatePlayPauseGlyph(true);
            UpdateVinylAnimation();
            SetStatus(_currentTrack != null ? $"Playing • {_currentTrack.Title}" : "Playing");
            _ = UpdateDiscordPresenceAsync();
        }
        else if (_currentTrack != null)
        {
            _ = PlayTrackAsync(_currentTrack);
        }
        else if (_displayedTracks.Count > 0)
        {
            _ = PlayTrackAsync(_displayedTracks[0], _displayedTracks.ToList());
        }
    }

    private async Task HandlePlaybackFailedAsync(string err)
    {
        AppLogger.Log("PlaybackFailed.Recovery", new Exception(err));
        var track = _currentTrack;
        if (track != null)
        {
            var dur = _player.Duration;
            var pos = _player.Position;
            // If we were already near the end, skip cleanly to the next track
            if (dur.TotalSeconds > 5 && (pos.TotalSeconds >= dur.TotalSeconds - 10 || pos.TotalSeconds / dur.TotalSeconds >= 0.88))
            {
                await PlayNextTrackAsync(isAutoAdvance: true);
                return;
            }

            // Try seamless local-cache recovery at current position once
            try
            {
                _resolver.InvalidateTrackCache(track.Id, deleteDiskCache: false);
                SetStatus("Stream hiccup — recovering from cache...");
                var local = await _resolver.ResolveAudioAsync(track, CancellationToken.None, forceLocalFile: true, downloadFolder: _settings.DownloadDirectory);
                if (local != null && _currentTrack?.Id == track.Id)
                {
                    var fallbackDur = track.DurationMs > 0 ? TimeSpan.FromMilliseconds(track.DurationMs) : (TimeSpan?)null;
                    bool ok = await Task.Run(() => _player.OpenAndPlay(local.StreamUri, pos > TimeSpan.FromSeconds(1) ? pos : null, CancellationToken.None, fallbackDur));
                    if (ok && _currentTrack?.Id == track.Id)
                    {
                        AudioEngineBadge.Text = "CACHED";
                        _uiTimer.Start();
                        UpdatePlayPauseGlyph(true);
                        SetStatus($"Playing • {track.Title}");
                        return;
                    }
                }
            }
            catch { }
        }

        // If recovery failed, auto-skip cleanly (capped so broken queues never infinite-loop)
        _consecutivePlayErrors++;
        if (_consecutivePlayErrors < 4 && _playQueue.Count > 1)
        {
            SetStatus("Stream error — skipping to next...");
            await Task.Delay(500);
            await PlayNextTrackAsync(isAutoAdvance: true);
        }
        else
        {
            UpdatePlayPauseGlyph(false);
            SetStatus("Playback stopped (stream error)");
        }
    }

    private void WaveformSeek_ScrubPreview(object? sender, double pct)
    {
        _isSeeking = true;
        if (SeekSlider != null && !ReferenceEquals(sender, SeekSlider)) SeekSlider.Value = pct;
        if (SingleSeekSlider != null && !ReferenceEquals(sender, SingleSeekSlider)) SingleSeekSlider.Value = pct;
        UpdateSeekPreviewUi(pct);
    }

    private async void WaveformSeek_SeekCommitted(object? sender, double pct)
    {
        _isSeeking = false;
        var dur = _player.Duration;
        if (dur.TotalSeconds <= 0.5 && _currentTrack != null && _currentTrack.DurationMs > 500)
            dur = TimeSpan.FromMilliseconds(_currentTrack.DurationMs);
        if (dur.TotalSeconds <= 0.5) return;

        pct = Math.Clamp(pct, 0.0, 100.0);
        var target = TimeSpan.FromSeconds(dur.TotalSeconds * (pct / 100.0));
        _seekHoldUntilUtc = DateTimeOffset.UtcNow.AddSeconds(3);
        _lastElapsedText = "";
        _lastTotalText = "";

        if (SeekSlider != null) SeekSlider.Value = pct;
        if (SingleSeekSlider != null) SingleSeekSlider.Value = pct;
        UpdateSeekPreviewUi(pct);
        SyncVideoPosition(target);

        await _player.SeekAsync(target);
        _seekHoldUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(180);
        _ = UpdateDiscordPresenceAsync();
    }

    private void UpdateSeekPreviewUi(double pct)
    {
        var dur = _player.Duration;
        if (dur.TotalSeconds <= 0.5 && _currentTrack != null && _currentTrack.DurationMs > 500)
            dur = TimeSpan.FromMilliseconds(_currentTrack.DurationMs);
        if (dur.TotalSeconds <= 0.5) return;
        var previewPos = TimeSpan.FromSeconds(dur.TotalSeconds * (Math.Clamp(pct, 0.0, 100.0) / 100.0));
        string el = FormatTime(previewPos);
        string tot = _showRemainingTime
            ? "-" + FormatTime(dur > previewPos ? dur - previewPos : TimeSpan.Zero)
            : FormatTime(dur);
        if (ElapsedTimeText != null) ElapsedTimeText.Text = el;
        if (TotalTimeText != null) TotalTimeText.Text = tot;
        if (SingleElapsedText != null) SingleElapsedText.Text = el;
        if (SingleTotalTimeText != null) SingleTotalTimeText.Text = tot;
    }

    private void SyncSliderUiFromPlayer()
    {
        var dur = _player.Duration;
        if (dur.TotalSeconds <= 0.5 && _currentTrack != null && _currentTrack.DurationMs > 500)
            dur = TimeSpan.FromMilliseconds(_currentTrack.DurationMs);
        if (dur.TotalSeconds <= 0.5) return;
        var pos = _player.Position;
        double pct = Math.Clamp((pos.TotalSeconds / dur.TotalSeconds) * 100.0, 0.0, 100.0);
        if (SeekSlider != null) { SeekSlider.TotalDuration = dur; SeekSlider.Value = pct; }
        if (SingleSeekSlider != null) { SingleSeekSlider.TotalDuration = dur; SingleSeekSlider.Value = pct; }
        UpdateSeekPreviewUi(pct);
    }

    private void TotalTimeText_Click(object sender, MouseButtonEventArgs e)
    {
        _showRemainingTime = !_showRemainingTime;
        _lastTotalText = "";
        UiTimer_Tick(null, EventArgs.Empty);
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (!_player.IsPlaying || _isSeeking || _isTrackLoading) return;
        if (DateTimeOffset.UtcNow < _seekHoldUntilUtc) return;

        var pos = _player.Position;
        var dur = _player.Duration;
        if (dur.TotalSeconds <= 0.5 && _currentTrack != null && _currentTrack.DurationMs > 500)
            dur = TimeSpan.FromMilliseconds(_currentTrack.DurationMs);

        float lvl = _player.LiveLevel;

        if (dur.TotalSeconds > 0.5)
        {
            double pct = Math.Clamp((pos.TotalSeconds / dur.TotalSeconds) * 100.0, 0, 100);
            string el = FormatTime(pos);
            string tot = _showRemainingTime
                ? "-" + FormatTime(dur > pos ? dur - pos : TimeSpan.Zero)
                : FormatTime(dur);

            if (_viewMode == "Single")
            {
                SingleSeekSlider.TotalDuration = dur;
                SingleSeekSlider.Value = pct;
                SingleSeekSlider.UpdateLiveAudio(lvl, true);
                if (el != _lastElapsedText) { SingleElapsedText.Text = el; _lastElapsedText = el; }
                if (tot != _lastTotalText) { SingleTotalTimeText.Text = tot; _lastTotalText = tot; }
            }
            else
            {
                SeekSlider.TotalDuration = dur;
                SeekSlider.Value = pct;
                SeekSlider.UpdateLiveAudio(lvl, true);
                if (el != _lastElapsedText) { ElapsedTimeText.Text = el; _lastElapsedText = el; }
                if (tot != _lastTotalText) { TotalTimeText.Text = tot; _lastTotalText = tot; }
            }

            if (!_prefetchedNext && (dur - pos).TotalSeconds <= 22)
            {
                _prefetchedNext = true;
                PrefetchUpcomingTracks(2);
            }

            if (_settings.GaplessEnabled && !_isStagingNext && _stagedTrack == null &&
                (dur - pos).TotalSeconds <= Math.Max(22.0, _settings.CrossfadeSeconds + 15.0))
            {
                _ = StageNextTrackForGaplessAsync();
            }
        }
    }

    private void RecordCurrentTrackStats()
    {
        if (_statsActiveStartUtc.HasValue)
        {
            _statsAccumulatedSec += (DateTimeOffset.UtcNow - _statsActiveStartUtc.Value).TotalSeconds;
            _statsActiveStartUtc = null;
        }
        if (_currentTrack != null && _statsAccumulatedSec >= 10)
        {
            _db.RecordPlay(_currentTrack, Math.Min((int)_statsAccumulatedSec, 900));
        }
        _statsAccumulatedSec = 0;
    }

    // ==================== DISCORD RICH PRESENCE ====================

    private async Task ReconnectDiscordInternalAsync()
    {
        if (!_settings.DiscordRpcEnabled || string.IsNullOrWhiteSpace(_settings.DiscordClientId))
        {
            UpdateDiscordStatusLabel(connected: false, disabled: true);
            return;
        }
        bool ok = await _discord.ConnectAsync(_settings.DiscordClientId);
        UpdateDiscordStatusLabel(connected: ok, disabled: false);
        if (ok && _currentTrack != null)
            await UpdateDiscordPresenceAsync();
    }

    private async Task UpdateDiscordPresenceAsync()
    {
        if (!_settings.DiscordRpcEnabled || string.IsNullOrWhiteSpace(_settings.DiscordClientId))
        {
            UpdateDiscordStatusLabel(connected: false, disabled: true);
            return;
        }
        await _discord.UpdatePresenceAsync(
            _settings.DiscordClientId,
            _currentTrack,
            _player.IsPlaying,
            _player.Position,
            _player.Duration);
        UpdateDiscordStatusLabel(connected: _discord.IsConnected, disabled: false);
    }

    private void UpdateDiscordStatusLabel(bool connected, bool disabled)
    {
        if (DiscordRpcStatusText == null) return;
        if (disabled)
        {
            DiscordRpcStatusText.Text = "OFF";
            DiscordRpcStatusText.Foreground = new SolidColorBrush(Color.FromRgb(136, 146, 166));
        }
        else if (connected)
        {
            DiscordRpcStatusText.Text = "● CONNECTED";
            DiscordRpcStatusText.Foreground = (Brush)Application.Current.Resources["AccentBrush"];
        }
        else
        {
            DiscordRpcStatusText.Text = "WAITING FOR DISCORD";
            DiscordRpcStatusText.Foreground = new SolidColorBrush(Color.FromRgb(136, 146, 166));
        }
    }

    // ==================== SAVE / DOWNLOAD TRACKS ====================

    private async void TrackDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TrackItem track)
            await DownloadTrackAsync(track);
    }

    private async void NowPlayingDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack != null)
            await DownloadTrackAsync(_currentTrack);
    }

    private async Task DownloadTrackAsync(TrackItem track)
    {
        SetStatus($"Saving '{track.Title}'...");
        string? saved = await _resolver.DownloadTrackToFolderAsync(track, _settings.DownloadDirectory);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            track.IsDownloaded = true;
            if (_currentTrack?.Id == track.Id)
            {
                _currentTrack.IsDownloaded = true;
                NowPlayingDownloadBtn.Content = "✓";
                if (SingleDownloadBtn != null) SingleDownloadBtn.Content = "✓";
            }
            SetStatus($"Saved to Music\\Solanify: {Path.GetFileName(saved)}");
        }
        else
        {
            SetStatus($"Download failed for '{track.Title}'");
        }
    }

    private void OpenDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(_settings.DownloadDirectory)
                ? AudioResolverService.DefaultDownloadDirectory
                : _settings.DownloadDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { }
    }

    // ==================== UI NAVIGATION & PLAYLISTS ====================

    private void SwitchPanel(UIElement target, string navKey)
    {
        _activeNavKey = navKey;
        TracksPanel.Visibility = target == TracksPanel ? Visibility.Visible : Visibility.Collapsed;
        StatsPanel.Visibility = target == StatsPanel ? Visibility.Visible : Visibility.Collapsed;
        EqPanel.Visibility = target == EqPanel ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = target == SettingsPanel ? Visibility.Visible : Visibility.Collapsed;
        UpdateNavHighlight();
    }

    private void UpdateNavHighlight()
    {
        if (NavForYouBtn == null) return;
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var soft = (Brush)Application.Current.Resources["AccentSoftBrush"];
        var muted = new SolidColorBrush(Color.FromRgb(160, 168, 186));

        var map = new (Button Btn, string Key)[]
        {
            (NavForYouBtn, "foryou"),
            (NavLikedBtn, "liked"),
            (NavDownloadsBtn, "downloads"),
            (NavStatsBtn, "stats"),
            (NavEqBtn, "eq"),
            (NavSettingsBtn, "settings")
        };

        foreach (var (btn, key) in map)
        {
            bool active = _activeNavKey == key;
            btn.Background = active ? soft : Brushes.Transparent;
            btn.BorderBrush = active ? accent : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : muted;
        }
    }

    private void NavLiked_Click(object sender, RoutedEventArgs e) => OpenLikedView(triggerSync: true);

    private void OpenLikedView(bool triggerSync)
    {
        _activePlaylistId = "LIKED";
        PlaylistListBox.SelectedItem = null;
        SwitchPanel(TracksPanel, "liked");
        var liked = _db.GetLikedTracks();
        MarkTrackFlags(liked);
        ShowTracksInUi("Liked Songs", $"{liked.Count} songs", liked);
        if (triggerSync && _auth.HasSavedSession && !_isSyncing) _ = SyncSpotifyLibraryAsync(silent: true);
    }

    private void NavDownloads_Click(object sender, RoutedEventArgs e)
    {
        _activePlaylistId = "DOWNLOADS";
        PlaylistListBox.SelectedItem = null;
        SwitchPanel(TracksPanel, "downloads");

        var list = new List<TrackItem>();
        try
        {
            string dir = string.IsNullOrWhiteSpace(_settings.DownloadDirectory)
                ? AudioResolverService.DefaultDownloadDirectory
                : _settings.DownloadDirectory;
            if (Directory.Exists(dir))
            {
                var files = new DirectoryInfo(dir).GetFiles("*.m4a")
                    .OrderByDescending(f => f.LastWriteTimeUtc);
                foreach (var f in files)
                {
                    string stem = Path.GetFileNameWithoutExtension(f.Name);
                    string artist = "Saved Audio";
                    string title = stem;
                    int dash = stem.IndexOf(" - ", StringComparison.Ordinal);
                    if (dash > 0)
                    {
                        artist = stem[..dash].Trim();
                        title = stem[(dash + 3)..].Trim();
                    }
                    string album = "Downloads";
                    int durMs = 0;
                    try
                    {
                        using var tf = TagLib.File.Create(f.FullName);
                        if (!string.IsNullOrWhiteSpace(tf.Tag.Title)) title = tf.Tag.Title;
                        if (tf.Tag.Performers != null && tf.Tag.Performers.Length > 0 && !string.IsNullOrWhiteSpace(tf.Tag.Performers[0]))
                            artist = string.Join(", ", tf.Tag.Performers);
                        if (!string.IsNullOrWhiteSpace(tf.Tag.Album)) album = tf.Tag.Album;
                        durMs = (int)tf.Properties.Duration.TotalMilliseconds;
                    }
                    catch { }
                    list.Add(new TrackItem
                    {
                        Id = $"dl:{f.Name}",
                        Title = title,
                        Artist = artist,
                        Album = album,
                        ThumbnailUrl = $"localart:{f.FullName}",
                        SpotifyUrl = f.FullName,
                        DurationMs = durMs,
                        IsDownloaded = true
                    });
                }
            }
        }
        catch { }

        ShowTracksInUi("Downloads", $"{list.Count} saved file{(list.Count == 1 ? "" : "s")}", list);
    }

    private void NavStats_Click(object sender, RoutedEventArgs e)
    {
        SwitchPanel(StatsPanel, "stats");
        var (plays, mins, topTracks, topArtists) = _db.GetStatsSummary();
        StatsTotalPlaysText.Text = plays.ToString();
        StatsTotalMinText.Text = $"{mins} min";
        TopTracksItems.ItemsSource = topTracks;
        TopArtistsItems.ItemsSource = topArtists;
    }

    private void NavEq_Click(object sender, RoutedEventArgs e) => SwitchPanel(EqPanel, "eq");

    private void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        UpdateCacheStatsUi();
        UpdateThemeControlsUi();
        UpdateDiscordStatusLabel(_discord.IsConnected, !_settings.DiscordRpcEnabled);
        SwitchPanel(SettingsPanel, "settings");
    }

    private void UpdateCacheStatsUi()
    {
        if (CacheStatsText != null)
        {
            var (files, mb) = _resolver.GetCacheStats();
            CacheStatsText.Text = $"Stream Cache: {files} files ({mb:0.0} MB)";
        }
        if (DownloadFolderText != null)
            DownloadFolderText.Text = $"Downloads: {_settings.DownloadDirectory}";
    }

    private void BrowserOAuthLoginBtn_Click(object sender, RoutedEventArgs e) =>
        _ = TriggerBrowserOAuthLoginAsync();

    private async Task TriggerBrowserOAuthLoginAsync()
    {
        if (_loginCts != null)
        {
            _loginCts.Cancel();
            return;
        }

        _settings.SpotifyClientId = SpotifyClientIdBox.Text.Trim();
        _settings.Save();

        string clientId = _auth.ResolveClientId(_settings.SpotifyClientId);
        if (string.IsNullOrWhiteSpace(clientId))
        {
            NavSettings_Click(this, new RoutedEventArgs());
            SpotifyClientIdBox.Focus();
            AuthStatusText.Text = "Paste your Spotify Client ID above first, then click Log in with Spotify (or use '+ Import' in Playlists with zero login).";
            SetStatus("Client ID required for OAuth login");
            return;
        }

        _loginCts = new CancellationTokenSource();
        BrowserOAuthLoginBtn.Content = "Cancel Login";
        SetStatus("Opening browser for Spotify login...");
        AuthStatusText.Text = "Waiting for Spotify approval in your browser...";

        var (ok, msg) = await _auth.LoginInDefaultBrowserAsync(clientId, _loginCts.Token);
        _loginCts.Dispose();
        _loginCts = null;
        BrowserOAuthLoginBtn.Content = "Log in with Spotify";
        AuthStatusText.Text = msg;
        Activate();

        if (ok)
        {
            SetStatus("Connected! Syncing...");
            await SyncSpotifyLibraryAsync(silent: false);
            OpenLikedView(triggerSync: false);
        }
        else
        {
            SetStatus(msg);
        }
    }

    private async void ImportPlaylistSidebarBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string clip = Clipboard.GetText().Trim();
                if (SpotifyApiClient.LooksLikeSpotifyUrl(clip))
                {
                    InlinePlaylistImportBar.Visibility = Visibility.Collapsed;
                    SetStatus("Importing copied Spotify link...");
                    await ImportPublicUrlAsync(clip, intoLiked: false);
                    return;
                }
            }
        }
        catch { }

        bool open = InlinePlaylistImportBar.Visibility != Visibility.Visible;
        InlinePlaylistImportBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            InlinePlaylistUrlBox.Text = "";
            InlinePlaylistUrlBox.Focus();
            SetStatus("Copy a Spotify playlist link & click + Import, or paste URL here");
        }
    }

    private async void InlinePlaylistGo_Click(object sender, RoutedEventArgs e)
    {
        string url = InlinePlaylistUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        InlinePlaylistImportBar.Visibility = Visibility.Collapsed;
        await ImportPublicUrlAsync(url, intoLiked: false);
    }

    private void InlinePlaylistClose_Click(object sender, RoutedEventArgs e) =>
        InlinePlaylistImportBar.Visibility = Visibility.Collapsed;

    private async void InlinePlaylistUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string url = InlinePlaylistUrlBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(url))
            {
                InlinePlaylistImportBar.Visibility = Visibility.Collapsed;
                await ImportPublicUrlAsync(url, intoLiked: false);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            InlinePlaylistImportBar.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void ImportCsvToLiked_Click(object sender, RoutedEventArgs e) => ImportCsvFile(intoLiked: true);
    private void ImportCsvToPlaylist_Click(object sender, RoutedEventArgs e) => ImportCsvFile(intoLiked: false);

    private void ImportCsvFile(bool intoLiked)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = intoLiked ? "Select Exportify CSV to import into Liked Songs" : "Select Exportify CSV to import as Playlist",
            Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var tracks = SpotifyApiClient.ParseExportifyCsv(dlg.FileName);
        if (tracks.Count == 0)
        {
            SetStatus("No tracks found in CSV file");
            return;
        }

        if (intoLiked)
        {
            int added = _db.MergeLikedTracks(tracks);
            var liked = _db.GetLikedTracks();
            MarkTrackFlags(liked);
            _activePlaylistId = "LIKED";
            SwitchPanel(TracksPanel, "liked");
            ShowTracksInUi("Liked Songs", $"{liked.Count} songs • +{added} from CSV", liked);
            SetStatus($"Imported {added} new songs into Liked Songs ({liked.Count} total)");
        }
        else
        {
            string name = Path.GetFileNameWithoutExtension(dlg.FileName);
            string plId = "csv_" + RegexSafeId(name);
            var pl = new PlaylistItem
            {
                Id = plId,
                Name = string.IsNullOrWhiteSpace(name) ? "Imported CSV" : name,
                Owner = "CSV Import",
                ThumbnailUrl = tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ThumbnailUrl))?.ThumbnailUrl ?? "",
                TrackCount = tracks.Count,
                IsLocalOnly = true
            };
            SaveAndOpenLocalPlaylist(pl, tracks);
        }
    }

    private static string RegexSafeId(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s ?? "pl", @"[^A-Za-z0-9_]", "_");

    private async Task ImportPublicUrlAsync(string rawUrl, bool intoLiked)
    {
        SetStatus("Importing Spotify URL...");
        string resolvedUrl = await _spotify.ResolveSpotifyShortLinkAsync(rawUrl);
        var parsedUrl = SpotifyApiClient.ParseSpotifyUrl(resolvedUrl);
        var (title, tracks) = await _spotify.ImportSpotifyUrlAsync(resolvedUrl);

        if (tracks.Count == 0)
        {
            SetStatus("No tracks found — ensure the playlist/album is Public");
            return;
        }

        MarkTrackFlags(tracks);
        if (intoLiked)
        {
            int added = _db.MergeLikedTracks(tracks);
            var liked = _db.GetLikedTracks();
            MarkTrackFlags(liked);
            _activePlaylistId = "LIKED";
            SwitchPanel(TracksPanel, "liked");
            ShowTracksInUi("Liked Songs", $"{liked.Count} songs • +{added} imported", liked);
            SetStatus($"Added {added} tracks to Liked Songs ({liked.Count} total)");
            return;
        }

        string displayTitle = string.IsNullOrWhiteSpace(title) ? "Spotify Import" : title;
        if (parsedUrl != null && parsedUrl.Value.Kind is "playlist" or "album")
        {
            string plId = parsedUrl.Value.Kind == "album"
                ? $"pub_alb:{parsedUrl.Value.Id}"
                : $"pub_pl:{parsedUrl.Value.Id}";
            string cover = tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ThumbnailUrl))?.ThumbnailUrl ?? "";
            var pl = new PlaylistItem
            {
                Id = plId,
                Name = displayTitle,
                Owner = "Imported Playlist",
                ThumbnailUrl = cover,
                TrackCount = tracks.Count,
                SnapshotId = resolvedUrl,
                IsLocalOnly = true
            };
            SaveAndOpenLocalPlaylist(pl, tracks);
        }
        else
        {
            _activePlaylistId = "SEARCH";
            _searchQuery = displayTitle;
            _searchTab = "Songs";
            _activeSearchPlaylist = null;
            _searchTracks = tracks;
            _searchPlaylists.Clear();
            _searchTrackOffset = tracks.Count;
            _searchPlaylistOffset = 0;
            _searchHasMoreTracks = false;
            _searchHasMorePlaylists = false;
            _searchSourceLabel = "Spotify";
            PlaylistListBox.SelectedItem = null;
            SwitchPanel(TracksPanel, "search");
            ShowTracksInUi(displayTitle, $"{tracks.Count} tracks imported", tracks);
            SetStatus($"Imported {tracks.Count} tracks");
        }
    }

    private void SaveAndOpenLocalPlaylist(PlaylistItem pl, List<TrackItem> tracks)
    {
        _db.UpsertLocalPlaylist(pl);
        _db.SavePlaylistTracks(pl.Id, tracks);

        _suppressPlaylistSelection = true;
        try
        {
            var existing = _playlists.FirstOrDefault(p => p.Id == pl.Id);
            if (existing != null) _playlists.Remove(existing);
            _playlists.Insert(0, pl);
            PlaylistListBox.SelectedItem = pl;
        }
        finally
        {
            _suppressPlaylistSelection = false;
        }

        _activePlaylistId = pl.Id;
        SwitchPanel(TracksPanel, "playlist");
        MarkTrackFlags(tracks);
        ShowTracksInUi(pl.Name, $"{tracks.Count} tracks • Saved to Playlists", tracks);
        SetStatus($"Saved '{pl.Name}' ({tracks.Count} tracks) to Playlists");
        GC.Collect(1, GCCollectionMode.Optimized);
    }

    private void OpenSpotifyDashboard_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://developer.spotify.com/dashboard") { UseShellExecute = true });

    private void CopyRedirectUri_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(SpotifyAuthService.RedirectUri);
        SetStatus("Copied Redirect URI");
    }

    private void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        _auth.Logout();
        AuthStatusText.Text = "Not connected to Spotify (public URLs & For You work without login)";
        SetStatus("Logged out");
    }

    private async void SyncNowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_auth.HasSavedSession)
        {
            await TriggerBrowserOAuthLoginAsync();
            return;
        }
        await SyncSpotifyLibraryAsync(silent: false);
    }

    private async void PlaylistListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPlaylistSelection) return;
        if (PlaylistListBox.SelectedItem is not PlaylistItem pl) return;
        _activePlaylistId = pl.Id;
        SwitchPanel(TracksPanel, "playlist");

        var cached = _db.GetPlaylistTracks(pl.Id);
        if (cached.Count > 0)
        {
            MarkTrackFlags(cached);
            ShowTracksInUi(pl.Name, $"{cached.Count} songs", cached);
        }
        else
        {
            ShowTracksInUi(pl.Name, "Loading tracks...", new List<TrackItem>());
        }

        if (_auth.HasSavedSession && !pl.IsLocalOnly)
        {
            var fresh = await _spotify.GetPlaylistTracksAsync(pl.Id);
            if (fresh.Count > 0)
            {
                MarkTrackFlags(fresh);
                _db.SavePlaylistTracks(pl.Id, fresh);
                if (_activePlaylistId == pl.Id)
                    ShowTracksInUi(pl.Name, $"{fresh.Count} songs • Live", fresh);
            }
            else if (cached.Count == 0 && _activePlaylistId == pl.Id)
            {
                string note = string.IsNullOrWhiteSpace(_spotify.LastError)
                    ? "0 songs (or restricted by Spotify Dev Mode)"
                    : $"0 songs ({_spotify.LastError})";
                ShowTracksInUi(pl.Name, note, new List<TrackItem>());
            }
        }
        else if (cached.Count == 0 && _activePlaylistId == pl.Id)
        {
            ShowTracksInUi(pl.Name, "0 songs", new List<TrackItem>());
        }
    }

    private void PlaylistListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        PlaylistContextMenu.Items.Clear();
        if (PlaylistListBox.SelectedItem is not PlaylistItem pl)
        {
            e.Handled = true;
            return;
        }

        var playPl = new MenuItem { Header = "▶ Play Playlist" };
        playPl.Click += (_, _) =>
        {
            if (_displayedTracks.Count > 0)
                _ = PlayTrackAsync(_displayedTracks[0], _displayedTracks.ToList());
        };
        PlaylistContextMenu.Items.Add(playPl);

        if (pl.IsLocalOnly)
        {
            if (pl.Id.StartsWith("pub_pl:", StringComparison.Ordinal) || pl.Id.StartsWith("pub_alb:", StringComparison.Ordinal))
            {
                var refreshPl = new MenuItem { Header = "↻ Refresh from Spotify" };
                refreshPl.Click += async (_, _) =>
                {
                    string kind = pl.Id.StartsWith("pub_alb:", StringComparison.Ordinal) ? "album" : "playlist";
                    string spId = pl.Id[(pl.Id.IndexOf(':') + 1)..];
                    await ImportPublicUrlAsync($"https://open.spotify.com/{kind}/{spId}", intoLiked: false);
                };
                PlaylistContextMenu.Items.Add(refreshPl);
            }

            var toLikedPl = new MenuItem { Header = "♥ Copy All Tracks to Liked Songs" };
            toLikedPl.Click += (_, _) =>
            {
                var trs = _db.GetPlaylistTracks(pl.Id);
                int added = _db.MergeLikedTracks(trs);
                SetStatus($"Added {added} songs from '{pl.Name}' to Liked Songs");
            };
            PlaylistContextMenu.Items.Add(toLikedPl);

            var removePl = new MenuItem { Header = "✕ Remove Saved Playlist" };
            removePl.Click += (_, _) =>
            {
                _db.DeleteLocalPlaylist(pl.Id);
                _playlists.Remove(pl);
                SetStatus($"Removed '{pl.Name}'");
            };
            PlaylistContextMenu.Items.Add(removePl);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string txt = SearchBox.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(txt) ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressSuggest) return;

        string trimmed = txt.Trim();
        if (trimmed.Length < 2 || SpotifyApiClient.LooksLikeSpotifyUrl(trimmed))
        {
            _suggestTimer.Stop();
            _suggestCts?.Cancel();
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        _suggestTimer.Stop();
        _suggestTimer.Start();
    }

    private async Task PopulateSearchSuggestionsAsync()
    {
        _suggestTimer.Stop();
        _suggestCts?.Cancel();
        _suggestCts = new CancellationTokenSource();
        var ct = _suggestCts.Token;

        string q = SearchBox.Text.Trim();
        if (q.Length < 2 || SpotifyApiClient.LooksLikeSpotifyUrl(q))
        {
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        var items = new List<SearchSuggestionItem>();
        var seenText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Instant local matches from Liked Songs & For You
        var localPool = _db.GetLikedTracks().Concat(_forYouTracks).Concat(_displayedTracks);
        foreach (var tr in localPool)
        {
            if (tr.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                tr.Artist.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                string label = $"{tr.Title} — {tr.Artist}";
                if (seenText.Add(label))
                {
                    items.Add(new SearchSuggestionItem(label, "LIBRARY", tr));
                    if (items.Count >= 3) break;
                }
            }
        }

        // 2. Fast live autocomplete suggestions
        var remote = await _resolver.GetSearchSuggestionsAsync(q, ct);
        if (ct.IsCancellationRequested) return;

        foreach (string s in remote)
        {
            if (seenText.Add(s))
            {
                items.Add(new SearchSuggestionItem(s, "SUGGEST", null));
                if (items.Count >= 7) break;
            }
        }

        _searchSuggestions.Clear();
        foreach (var it in items) _searchSuggestions.Add(it);
        SearchSuggestList.SelectedIndex = -1;
        SearchSuggestPopup.IsOpen = _searchSuggestions.Count > 0 && SearchBox.IsKeyboardFocused;
    }

    private void SearchBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) && !e.DataObject.GetDataPresent(DataFormats.Text))
            return;

        string? raw = (e.DataObject.GetData(DataFormats.UnicodeText) ?? e.DataObject.GetData(DataFormats.Text)) as string;
        if (string.IsNullOrEmpty(raw)) return;

        string clean = raw.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        e.CancelCommand();
        SearchSuggestPopup.IsOpen = false;
        SearchBox.SelectedText = clean;
        SearchBox.CaretIndex = SearchBox.SelectionStart + SearchBox.SelectionLength;
        SearchBox.SelectionLength = 0;
    }

    private void SearchMenuPaste_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.Paste();
    }

    private void SearchMenuCopy_Click(object sender, RoutedEventArgs e) => SearchBox.Copy();
    private void SearchMenuCut_Click(object sender, RoutedEventArgs e) => SearchBox.Cut();
    private void SearchMenuSelectAll_Click(object sender, RoutedEventArgs e) { SearchBox.Focus(); SearchBox.SelectAll(); }
    private void SearchMenuClear_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchSuggestPopup.IsOpen = false; SearchBox.Focus(); }

    private async void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        if (!SearchSuggestPopup.IsOpen) return;

        if (e.Key == Key.Down)
        {
            if (_searchSuggestions.Count > 0)
                SearchSuggestList.SelectedIndex = (SearchSuggestList.SelectedIndex + 1) % _searchSuggestions.Count;
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            if (_searchSuggestions.Count > 0)
            {
                int prev = SearchSuggestList.SelectedIndex <= 0 ? _searchSuggestions.Count - 1 : SearchSuggestList.SelectedIndex - 1;
                SearchSuggestList.SelectedIndex = prev;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchSuggestPopup.IsOpen = false;
            SearchSuggestList.SelectedIndex = -1;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SearchSuggestList.SelectedItem is SearchSuggestionItem chosen)
        {
            e.Handled = true;
            await ApplySearchSuggestionAsync(chosen);
        }
    }

    private async void SearchSuggestList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (SearchSuggestList.SelectedItem is SearchSuggestionItem chosen)
            await ApplySearchSuggestionAsync(chosen);
    }

    private async Task ApplySearchSuggestionAsync(SearchSuggestionItem chosen)
    {
        SearchSuggestPopup.IsOpen = false;
        _suggestTimer.Stop();
        _suggestCts?.Cancel();

        if (chosen.LocalTrack != null)
        {
            _suppressSuggest = true;
            SearchBox.Text = chosen.LocalTrack.Title;
            _suppressSuggest = false;
            await PlayTrackAsync(chosen.LocalTrack);
            return;
        }

        _suppressSuggest = true;
        SearchBox.Text = chosen.Text;
        SearchBox.CaretIndex = SearchBox.Text.Length;
        _suppressSuggest = false;
        await ExecuteSearchOrImportAsync();
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e) => await ExecuteSearchOrImportAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchSuggestPopup.IsOpen = false;
            await ExecuteSearchOrImportAsync();
        }
    }

    private async Task ExecuteSearchOrImportAsync()
    {
        SearchSuggestPopup.IsOpen = false;
        _suggestTimer.Stop();
        _suggestCts?.Cancel();
        string q = SearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(q)) return;

        if (SpotifyApiClient.LooksLikeSpotifyUrl(q))
        {
            _activePlaylistId = "SEARCH";
            PlaylistListBox.SelectedItem = null;
            SwitchPanel(TracksPanel, "search");
            await ImportPublicUrlAsync(q, intoLiked: false);
            return;
        }

        if (q.Contains("youtube.com/watch", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("youtu.be/", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("music.youtube.com/", StringComparison.OrdinalIgnoreCase))
        {
            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var ytCt = _searchCts.Token;

            _activePlaylistId = "SEARCH";
            _searchQuery = q;
            _searchTab = "Songs";
            _activeSearchPlaylist = null;
            _searchTracks = new List<TrackItem>();
            _searchPlaylists.Clear();
            _searchHasMoreTracks = false;
            _searchHasMorePlaylists = false;
            _searchSourceLabel = "YouTube";
            PlaylistListBox.SelectedItem = null;
            SwitchPanel(TracksPanel, "search");
            SetStatus("Loading YouTube link...");

            var ytTrack = await _resolver.ResolveYouTubeUrlTrackAsync(q, ytCt);
            if (ytTrack != null && !ytCt.IsCancellationRequested)
            {
                _searchTracks = new List<TrackItem> { ytTrack };
                MarkTrackFlags(_searchTracks);
                ShowTracksInUi(ytTrack.Title, "YouTube link", _searchTracks);
                await PlayTrackAsync(ytTrack, _searchTracks);
            }
            else if (!ytCt.IsCancellationRequested)
            {
                ShowTracksInUi("YouTube Link", "Could not load video link", new List<TrackItem>());
                SetStatus("Could not load YouTube link");
            }
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        _searchQuery = q;
        _searchTab = "All";
        _activeSearchPlaylist = null;
        _searchTracks = new List<TrackItem>();
        _searchPlaylists.Clear();
        _searchTrackOffset = 0;
        _searchPlaylistOffset = 0;
        _searchHasMoreTracks = false;
        _searchHasMorePlaylists = false;
        _searchSourceLabel = "";
        _isLoadingMoreSearch = false;

        _activePlaylistId = "SEARCH";
        PlaylistListBox.SelectedItem = null;
        SwitchPanel(TracksPanel, "search");
        ShowTracksInUi($"Search: {q}", "Searching songs & playlists...", new List<TrackItem>());
        SetStatus($"Searching '{q}'...");

        try
        {
            var page = await _spotify.SearchCombinedAsync(q, trackLimit: 100, trackOffset: 0, playlistLimit: 30, playlistOffset: 0, ct: ct);
            if (ct.IsCancellationRequested) return;

            var tracks = page.Tracks;
            var playlists = page.Playlists;
            string source = page.SourceLabel;
            bool moreTracks = page.HasMoreTracks;
            bool morePlaylists = page.HasMorePlaylists;

            if (tracks.Count == 0)
            {
                tracks = await _resolver.SearchTracksFallbackAsync(q, 80, 0, ct);
                if (ct.IsCancellationRequested) return;
                moreTracks = tracks.Count >= 50;
                if (string.IsNullOrWhiteSpace(source) && tracks.Count > 0) source = "YouTube";
            }

            MarkTrackFlags(tracks);
            _searchTracks = tracks;
            _searchPlaylists.Clear();
            foreach (var pl in playlists) _searchPlaylists.Add(pl);

            _searchTrackOffset = tracks.Count;
            _searchPlaylistOffset = playlists.Count;
            _searchHasMoreTracks = moreTracks;
            _searchHasMorePlaylists = morePlaylists;
            _searchSourceLabel = source;

            RenderSearchView();
            SetStatus($"Found {tracks.Count} songs & {playlists.Count} playlists");
            if (tracks.Count > 0) _resolver.WarmTrackStreamUrlInBackground(tracks[0]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Log("Search.Execute", ex);
            if (!ct.IsCancellationRequested)
                SetStatus("Search failed — check connection");
        }
    }

    private void RenderSearchView()
    {
        _activePlaylistId = "SEARCH";
        _activeSearchPlaylist = null;
        string sub = $"{_searchTracks.Count} songs • {_searchPlaylists.Count} playlists" +
                     (string.IsNullOrWhiteSpace(_searchSourceLabel) ? "" : $" • {_searchSourceLabel}");
        ShowTracksInUi($"Search: {_searchQuery}", sub, _searchTracks);
    }

    private void SearchTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tab) return;
        _searchTab = tab;
        UpdateSearchChromeVisibility();
    }

    private void TrackListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_activePlaylistId != "SEARCH" || _searchTab == "Playlists" || _isLoadingMoreSearch || !_searchHasMoreTracks)
            return;
        if (e.ExtentHeight > 0 && e.ViewportHeight > 0 && (e.VerticalOffset + e.ViewportHeight) >= (e.ExtentHeight - 120))
            _ = LoadMoreSearchResultsAsync(loadPlaylists: false);
    }

    private void SearchPlaylistsGridScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_activePlaylistId != "SEARCH" || _searchTab != "Playlists" || _isLoadingMoreSearch || !_searchHasMorePlaylists)
            return;
        if (e.ExtentHeight > 0 && e.ViewportHeight > 0 && (e.VerticalOffset + e.ViewportHeight) >= (e.ExtentHeight - 160))
            _ = LoadMoreSearchResultsAsync(loadPlaylists: true);
    }

    private async void LoadMoreSearchBtn_Click(object sender, RoutedEventArgs e) =>
        await LoadMoreSearchResultsAsync(loadPlaylists: _searchTab == "Playlists");

    private async Task LoadMoreSearchResultsAsync(bool loadPlaylists)
    {
        if (_isLoadingMoreSearch || string.IsNullOrWhiteSpace(_searchQuery)) return;
        _isLoadingMoreSearch = true;
        UpdateSearchChromeVisibility();

        var ct = _searchCts?.Token ?? CancellationToken.None;

        try
        {
            SetStatus(loadPlaylists ? $"Loading more playlists for '{_searchQuery}'..." : $"Loading more songs for '{_searchQuery}'...");
            var page = await _spotify.SearchCombinedAsync(
                _searchQuery,
                trackLimit: 60,
                trackOffset: _searchTrackOffset,
                playlistLimit: 25,
                playlistOffset: _searchPlaylistOffset,
                fetchTracks: !loadPlaylists,
                fetchPlaylists: loadPlaylists,
                ct: ct);
            if (ct.IsCancellationRequested) return;

            if (loadPlaylists)
            {
                var existing = new HashSet<string>(_searchPlaylists.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
                int added = 0;
                foreach (var pl in page.Playlists)
                {
                    if (existing.Add(pl.Id))
                    {
                        _searchPlaylists.Add(pl);
                        added++;
                    }
                }
                _searchPlaylistOffset += Math.Max(25, page.Playlists.Count);
                _searchHasMorePlaylists = page.HasMorePlaylists && added > 0;
                SetStatus(added > 0 ? $"Loaded {added} more playlists ({_searchPlaylists.Count} total)" : "No more playlists");
            }
            else
            {
                var incoming = page.Tracks;
                bool more = page.HasMoreTracks;
                if (incoming.Count == 0 && _searchSourceLabel == "YouTube")
                {
                    incoming = await _resolver.SearchTracksFallbackAsync(_searchQuery, 60, _searchTrackOffset, ct);
                    more = incoming.Count >= 30;
                }
                if (ct.IsCancellationRequested) return;

                MarkTrackFlags(incoming);
                var existing = new HashSet<string>(_searchTracks.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
                int added = 0;
                foreach (var tr in incoming)
                {
                    if (existing.Add(tr.Id))
                    {
                        tr.IsPlaying = _currentTrack != null && tr.Id == _currentTrack.Id;
                        _searchTracks.Add(tr);
                        _displayedTracks.Add(tr);
                        added++;
                    }
                }
                _searchTrackOffset += Math.Max(60, incoming.Count);
                _searchHasMoreTracks = more && added > 0;
                ViewHeaderSubtitle.Text = $"{_searchTracks.Count} songs • {_searchPlaylists.Count} playlists" +
                                          (string.IsNullOrWhiteSpace(_searchSourceLabel) ? "" : $" • {_searchSourceLabel}");
                SetStatus(added > 0 ? $"Loaded {added} more songs ({_searchTracks.Count} total)" : "No more songs");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Log("Search.LoadMore", ex);
            SetStatus("Could not load more results");
        }
        finally
        {
            _isLoadingMoreSearch = false;
            UpdateSearchChromeVisibility();
        }
    }

    private async void SearchPlaylistCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            // Ignore clicks on the '+' quick-save button inside the card
            var cur = dep;
            while (cur != null && cur != sender as DependencyObject)
            {
                if (cur is Button) return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }

        if (sender is not FrameworkElement fe || fe.Tag is not PlaylistItem pl) return;

        _activePlaylistId = "SEARCH_PL";
        _activeSearchPlaylist = pl;
        ShowTracksInUi(pl.Name, $"Loading tracks from {pl.Owner}...", new List<TrackItem>());
        SetStatus($"Opening playlist '{pl.Name}'...");

        try
        {
            var tracks = await _spotify.GetSearchPlaylistTracksAsync(pl, 200);
            if (_activePlaylistId != "SEARCH_PL" || _activeSearchPlaylist?.Id != pl.Id) return;

            MarkTrackFlags(tracks);
            pl.TrackCount = tracks.Count > 0 ? tracks.Count : pl.TrackCount;
            ShowTracksInUi(pl.Name, $"{tracks.Count} songs • {pl.Owner} ({pl.SourceBadge})", tracks);
            SetStatus($"Loaded '{pl.Name}' ({tracks.Count} songs)");
        }
        catch (Exception ex)
        {
            AppLogger.Log("Search.OpenPlaylist", ex);
            if (_activePlaylistId == "SEARCH_PL")
                ShowTracksInUi(pl.Name, "Could not load playlist tracks", new List<TrackItem>());
            SetStatus("Failed to load playlist");
        }
    }

    private void SearchBackBtn_Click(object sender, RoutedEventArgs e)
    {
        RenderSearchView();
    }

    private async void SaveSearchPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSearchPlaylist == null) return;
        var tracks = _displayedTracks.Count > 0
            ? _displayedTracks.ToList()
            : await _spotify.GetSearchPlaylistTracksAsync(_activeSearchPlaylist, 200);
        SaveSearchPlaylistToSidebar(_activeSearchPlaylist, tracks);
    }

    private async void SaveSearchPlaylistQuick_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || btn.Tag is not PlaylistItem pl) return;
        SetStatus($"Saving '{pl.Name}'...");
        var tracks = await _spotify.GetSearchPlaylistTracksAsync(pl, 200);
        SaveSearchPlaylistToSidebar(pl, tracks);
    }

    private void SaveSearchPlaylistToSidebar(PlaylistItem pl, List<TrackItem> tracks)
    {
        if (tracks.Count == 0)
        {
            SetStatus($"No tracks found in '{pl.Name}'");
            return;
        }

        string savedId = pl.Id.StartsWith("dz_pl:", StringComparison.OrdinalIgnoreCase)
            ? pl.Id
            : (pl.Id.StartsWith("pub_pl:", StringComparison.OrdinalIgnoreCase) ? pl.Id : $"pub_pl:{pl.Id}");

        var localPl = new PlaylistItem
        {
            Id = savedId,
            Name = pl.Name,
            Owner = pl.Owner,
            ThumbnailUrl = !string.IsNullOrWhiteSpace(pl.ThumbnailUrl) ? pl.ThumbnailUrl : (tracks.FirstOrDefault()?.ThumbnailUrl ?? ""),
            TrackCount = tracks.Count,
            IsLocalOnly = true,
            Source = pl.Source,
            ExternalUrl = pl.ExternalUrl
        };

        _db.UpsertLocalPlaylist(localPl);
        _db.SavePlaylistTracks(localPl.Id, tracks);
        var existing = _playlists.FirstOrDefault(p => p.Id == savedId);
        if (existing != null) _playlists.Remove(existing);
        _playlists.Insert(0, localPl);
        SetStatus($"Saved '{pl.Name}' ({tracks.Count} songs) to Playlists");
    }

    private void TrackListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackListBox.SelectedItem is TrackItem track)
            _ = PlayTrackAsync(track, _displayedTracks.ToList());
    }

    private void TrackRowPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TrackItem track)
            _ = PlayTrackAsync(track, _displayedTracks.ToList());
    }

    private void TrackListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        TrackContextMenu.Items.Clear();
        if (TrackListBox.SelectedItem is not TrackItem track)
        {
            e.Handled = true;
            return;
        }

        var playItem = new MenuItem { Header = "▶ Play Now" };
        playItem.Click += (_, _) => _ = PlayTrackAsync(track, _displayedTracks.ToList());
        TrackContextMenu.Items.Add(playItem);

        var radioItem = new MenuItem { Header = "Start Track Radio" };
        radioItem.Click += async (_, _) => await StartRadioFromTrackAsync(track);
        TrackContextMenu.Items.Add(radioItem);

        var dlItem = new MenuItem { Header = track.IsDownloaded ? "✓ Saved (Open Folder)" : "↓ Save / Download (.m4a)" };
        dlItem.Click += async (_, _) =>
        {
            if (track.IsDownloaded) OpenDownloadsFolder_Click(this, new RoutedEventArgs());
            else await DownloadTrackAsync(track);
        };
        TrackContextMenu.Items.Add(dlItem);

        var likeItem = new MenuItem { Header = track.IsLiked ? "♥ Remove from Liked" : "♡ Add to Liked" };
        likeItem.Click += async (_, _) => await ToggleLikeAsync(track);
        TrackContextMenu.Items.Add(likeItem);

        if (!string.IsNullOrWhiteSpace(track.SpotifyUrl) && track.SpotifyUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var copyItem = new MenuItem { Header = "Copy Link" };
            copyItem.Click += (_, _) =>
            {
                try { Clipboard.SetText(track.SpotifyUrl); SetStatus("Link copied"); } catch { }
            };
            TrackContextMenu.Items.Add(copyItem);
        }
    }

    private void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        _settings.ShuffleEnabled = false;
        UpdateShuffleRepeatUi();
        _ = PlayTrackAsync(_displayedTracks[0], _displayedTracks.ToList());
    }

    private void ShuffleAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        _settings.ShuffleEnabled = true;
        UpdateShuffleRepeatUi();
        int idx = Random.Shared.Next(_displayedTracks.Count);
        _ = PlayTrackAsync(_displayedTracks[idx], _displayedTracks.ToList());
    }

    private async void TrackHeartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TrackItem track)
            await ToggleLikeAsync(track);
    }

    private async void NowPlayingHeart_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack != null)
            await ToggleLikeAsync(_currentTrack);
    }

    private async Task ToggleLikeAsync(TrackItem track)
    {
        bool newState = !track.IsLiked;
        track.IsLiked = newState;
        _db.UpsertLikedTrack(track, newState);
        if (_currentTrack?.Id == track.Id)
        {
            NowPlayingHeartBtn.Content = newState ? "♥" : "♡";
            if (SingleHeartBtn != null) SingleHeartBtn.Content = newState ? "♥" : "♡";
        }

        if (_auth.HasSavedSession)
        {
            bool synced = await _spotify.SetTrackLikedAsync(track.Id, newState);
            SetStatus(synced ? (newState ? "Liked on Spotify" : "Removed from Liked") : "Saved locally");
        }
        else
        {
            SetStatus(newState ? "Saved to Liked Songs" : "Removed from Liked");
        }
    }

    private void ClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        _resolver.ClearDiskCache();
        UpdateCacheStatsUi();
        SetStatus("Stream cache cleared");
    }

    // ==================== TRANSPORT, EQ & SETTINGS ====================

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => _ = PlayNextTrackAsync();
    private void PrevBtn_Click(object sender, RoutedEventArgs e) => _ = PlayPreviousTrackAsync();

    private void TaskbarPlayPause_Click(object? sender, EventArgs e) => TogglePlayPause();
    private void TaskbarNext_Click(object? sender, EventArgs e) => _ = PlayNextTrackAsync();
    private void TaskbarPrev_Click(object? sender, EventArgs e) => _ = PlayPreviousTrackAsync();

    private void ShuffleBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShuffleEnabled = !_settings.ShuffleEnabled;
        _settings.Save();
        UpdateShuffleRepeatUi();
        ClearStagedNextTrack();
        _plannedNextIndex = ComputeNextQueueIndex();
        PrefetchUpcomingTracks(2);
    }

    private void RepeatBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.RepeatMode = (_settings.RepeatMode + 1) % 3;
        _settings.Save();
        UpdateShuffleRepeatUi();
        ClearStagedNextTrack();
        _plannedNextIndex = ComputeNextQueueIndex();
        PrefetchUpcomingTracks(2);
    }

    private void GaplessSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingUi) return;
        _settings.GaplessEnabled = GaplessCheck.IsChecked == true;
        _player.CrossfadeSeconds = _settings.GaplessEnabled ? _settings.CrossfadeSeconds : 0.0;
        UpdateCrossfadeLabel();
        _settings.Save();
        if (!_settings.GaplessEnabled)
            ClearStagedNextTrack();
    }

    private void CrossfadeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _syncingUi) return;
        _settings.CrossfadeSeconds = Math.Clamp(Math.Round(e.NewValue * 2.0) / 2.0, 0.0, 6.0);
        _player.CrossfadeSeconds = _settings.GaplessEnabled ? _settings.CrossfadeSeconds : 0.0;
        UpdateCrossfadeLabel();
        _volSaveTimer.Stop();
        _volSaveTimer.Start();
    }

    private void UpdateCrossfadeLabel()
    {
        if (CrossfadeValueText == null) return;
        if (!_settings.GaplessEnabled)
            CrossfadeValueText.Text = "Off";
        else if (_settings.CrossfadeSeconds < 0.25)
            CrossfadeValueText.Text = "0s (Gapless)";
        else
            CrossfadeValueText.Text = $"{_settings.CrossfadeSeconds:0.0}s";
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0.005)
        {
            _preMuteVolume = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _preMuteVolume > 0.05 ? _preMuteVolume : 0.8;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _syncingUi) return;
        _syncingUi = true;
        _player.Volume = (float)e.NewValue;
        _settings.Volume = e.NewValue;
        if (VolumeSlider != null && Math.Abs(VolumeSlider.Value - e.NewValue) > 0.001) VolumeSlider.Value = e.NewValue;
        if (SingleVolumeSlider != null && Math.Abs(SingleVolumeSlider.Value - e.NewValue) > 0.001) SingleVolumeSlider.Value = e.NewValue;
        Brush col = e.NewValue <= 0.005
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : new SolidColorBrush(Color.FromRgb(156, 165, 184));
        if (MuteBtn != null) MuteBtn.Foreground = col;
        if (SingleMuteBtn != null) SingleMuteBtn.Foreground = col;
        _syncingUi = false;
        _volSaveTimer.Stop();
        _volSaveTimer.Start();
    }

    private void EqPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset) return;
        var bands = EqualizerAudioPlayer.GetPresetBands(preset);
        _settings.EqPreset = preset;
        _settings.EqBands = bands;
        _settings.Save();
        ApplyEqSlidersToUi(bands);
        _player.SetEqBands(bands);
        SetStatus($"EQ: {preset}");
    }

    private void EqSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _syncingUi) return;
        float[] bands =
        {
            (float)EqSlider0.Value,
            (float)EqSlider1.Value,
            (float)EqSlider2.Value,
            (float)EqSlider3.Value,
            (float)EqSlider4.Value
        };
        ApplyEqSlidersToUi(bands);
        _player.SetEqBands(bands);
        _settings.EqBands = bands;
        _eqSaveTimer.Stop();
        _eqSaveTimer.Start();
    }

    private void SpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && double.TryParse(btn.Tag?.ToString(), out double spd))
        {
            _player.SpeedRatio = spd;
            _settings.PlaybackSpeed = spd;
            _settings.Save();
            SetStatus($"Speed: {spd:0.00}x");
        }
    }

    private void SettingsChanged_Save(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.DiscordRpcEnabled = DiscordRpcCheck.IsChecked == true;
        if (string.IsNullOrWhiteSpace(_settings.DiscordClientId))
            _settings.DiscordClientId = PlayerSettings.DefaultDiscordClientId;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.AutoRadioEnabled = AutoRadioCheck.IsChecked == true;
        _settings.Save();

        if (_trayIcon != null)
            _trayIcon.Visible = _settings.MinimizeToTray;

        if (_settings.DiscordRpcEnabled)
        {
            if (_discord.IsConnected) _ = UpdateDiscordPresenceAsync();
            else _ = ReconnectDiscordInternalAsync();
        }
        else
        {
            _ = _discord.ClearPresenceAsync();
            UpdateDiscordStatusLabel(connected: false, disabled: true);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox)
        {
            TogglePlayPause();
            e.Handled = true;
        }
    }

    // ==================== HELPERS ====================

    private void UpdateNowPlayingUi(TrackItem track)
    {
        NowPlayingTitle.Text = track.Title;
        NowPlayingArtist.Text = track.Artist;
        NowPlayingHeartBtn.Content = track.IsLiked ? "♥" : "♡";
        NowPlayingDownloadBtn.Content = track.IsDownloaded ? "✓" : "↓";
        if (SingleTitleText != null) SingleTitleText.Text = track.Title;
        if (SingleArtistText != null) SingleArtistText.Text = track.Artist;
        if (SingleHeartBtn != null) SingleHeartBtn.Content = track.IsLiked ? "♥" : "♡";
        if (SingleDownloadBtn != null) SingleDownloadBtn.Content = track.IsDownloaded ? "✓" : "↓";
        Title = $"{track.Title} — {track.Artist} | Solanify";
    }

    private void UpdatePlayPauseGlyph(bool playing)
    {
        var geo = _isTrackLoading
            ? Geometry.Parse("M1,6.5 A1.3,1.3 0 1,1 3.6,6.5 A1.3,1.3 0 1,1 1,6.5 M5.2,6.5 A1.3,1.3 0 1,1 7.8,6.5 A1.3,1.3 0 1,1 5.2,6.5 M9.4,6.5 A1.3,1.3 0 1,1 12,6.5 A1.3,1.3 0 1,1 9.4,6.5")
            : Geometry.Parse(playing
                ? "M2.5,1.5 L5.2,1.5 L5.2,11.5 L2.5,11.5 Z M7.8,1.5 L10.5,1.5 L10.5,11.5 L7.8,11.5 Z"
                : "M3,1.5 L11.5,6.5 L3,11.5 Z");
        if (PlayPauseIcon != null) PlayPauseIcon.Data = geo;
        if (SinglePlayIcon != null) SinglePlayIcon.Data = geo;
    }

    private void UpdateShuffleRepeatUi()
    {
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var muted = new SolidColorBrush(Color.FromRgb(156, 165, 184));

        if (ShuffleBtn != null) ShuffleBtn.Foreground = _settings.ShuffleEnabled ? accent : muted;
        if (SingleShuffleBtn != null) SingleShuffleBtn.Foreground = _settings.ShuffleEnabled ? accent : muted;

        string rep = _settings.RepeatMode == 2 ? "1" : "↻";
        if (RepeatGlyphText != null) RepeatGlyphText.Text = rep;
        if (SingleRepeatGlyphText != null) SingleRepeatGlyphText.Text = rep;
        if (RepeatBtn != null) RepeatBtn.Foreground = _settings.RepeatMode > 0 ? accent : muted;
        if (SingleRepeatBtn != null) SingleRepeatBtn.Foreground = _settings.RepeatMode > 0 ? accent : muted;
    }

    private void ApplyEqSlidersToUi(float[] bands)
    {
        if (bands.Length != 5) return;
        bool prev = _syncingUi;
        _syncingUi = true;
        if (EqSlider0 != null)
        {
            EqSlider0.Value = bands[0];
            EqSlider1.Value = bands[1];
            EqSlider2.Value = bands[2];
            EqSlider3.Value = bands[3];
            EqSlider4.Value = bands[4];
        }
        _syncingUi = prev;
        UpdateEqLabels(bands);
    }

    private void UpdateEqLabels(float[] bands)
    {
        string[] lbls =
        {
            $"{bands[0]:+0.0;-0.0;0} dB",
            $"{bands[1]:+0.0;-0.0;0} dB",
            $"{bands[2]:+0.0;-0.0;0} dB",
            $"{bands[3]:+0.0;-0.0;0} dB",
            $"{bands[4]:+0.0;-0.0;0} dB"
        };
        if (EqVal0 != null) { EqVal0.Text = lbls[0]; EqVal1.Text = lbls[1]; EqVal2.Text = lbls[2]; EqVal3.Text = lbls[3]; EqVal4.Text = lbls[4]; }
    }

    private void SetStatus(string text) => TopStatusText.Text = text;

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
}
