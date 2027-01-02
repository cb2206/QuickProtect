using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.Services;
using QuickProtect.App.ViewModels;
using QuickProtect.App.Views;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App;

public partial class App : Application
{
    public static App Instance => (App)Current!;

    public AppSettings Settings { get; private set; } = null!;
    /// <summary>Every configured site's service, merged for the panel (see <see cref="ProtectHub"/>).</summary>
    public ProtectHub Hub { get; private set; } = null!;
    public CertificateTrust Trust { get; private set; } = null!;
    public PinnedWindowManager PinnedWindows { get; private set; } = null!;
    public UpdateChecker Updater { get; private set; } = null!;
    /// <summary>Shared per-camera stream clients (the macOS RTSPClientManager analog).</summary>
    public Video.VideoStreamCoordinator Streams { get; private set; } = null!;
    /// <summary>Sleep and waking of the computer; anything that holds a connection may subscribe.</summary>
    public IPowerSignal Power { get; private set; } = null!;

    private TrayIcon? _tray;
    private MainWindow? _mainWindow;
    /// <summary>Pending deferred stream teardown while the keep-alive grace period
    /// runs (see <see cref="PanelClosed"/>). Cancelled when the panel reopens in time.</summary>
    private DispatcherTimer? _streamTeardownTimer;
    private SettingsWindow? _settingsWindow;
    private IGlobalHotkey? _hotkey;
    /// <summary>The fullscreen grid on a display of its own.</summary>
    public WallMonitorController WallMonitor { get; private set; } = null!;
    /// <summary>Termination-signal handlers (Linux); see <see cref="LinuxTerminationSignal"/>.</summary>
    private IDisposable? _termination;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Build the dependency graph (the equivalent of AppDelegate's stored properties).
        var prefs = new JsonFilePreferences();
        var secrets = SecretStore.Create();
        Settings = AppSettings.Configure(prefs, secrets);
        Settings.LaunchManager = LaunchAtLoginFactory.Create();
        // Apply UI culture before any window/tray is built so localized strings resolve.
        Localization.Loc.ApplyCulture(Settings.LanguageOverride);
        ApplyAccent(Settings.AccentColorHex);
        ApplyAppearance(Settings.Appearance);
        Trust = new CertificateTrust(prefs);
        Hub = new ProtectHub(Settings, site => new ProtectService(site, Trust));
        // Custom FFmpeg video engine; rtsps rides the local TLS bridge with the
        // same TOFU trust as the API.
        Video.FfmpegEngine.Initialize();
        // The tunnel pins under the identity of the site the stream comes
        // from, not whatever host the URL names, so video and API share one pin.
        Video.FfmpegEngine.Tunnel = new RtspTlsTunnel(Trust, connectHost => Hub.PinKeyFor(connectHost));
        Streams = new Video.VideoStreamCoordinator(Hub) { IsHeld = Hub.IsHeld };
        Hub.SiteReconnected += (_, siteId) => Dispatcher.UIThread.Post(() => ResumeSite(siteId));
        // A rejected certificate (API or RTSPS tunnel) shows as the panel's
        // certificate card via Hub.PendingCertificateChange. Once the user trusts
        // the new key, every stream failure so far was the rejection — restart
        // them now rather than after their accumulated backoff.
        var hadCertificateChange = Hub.PendingCertificateChange != null;
        Hub.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ProtectHub.PendingCertificateChange)) return;
            var hasChange = Hub.PendingCertificateChange != null;
            if (hadCertificateChange && !hasChange) Dispatcher.UIThread.Post(Streams.RetryFailedNow);
            hadCertificateChange = hasChange;
        };
        Power = PowerSignalFactory.Create();
        Power.Suspending += SuspendStreamsForSleep;
        Power.Resumed += () =>
        {
            Log.Line("[Sleep] awake — reconnecting");
            Hub.ResumeAfterWake();
        };
        PinnedWindows = new PinnedWindowManager(Hub, Settings);
        Updater = new UpdateChecker(CurrentVersion());
        Updater.StartPeriodicChecks();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Menu-bar / tray agent: no main window at startup, app keeps running
            // when all windows close (mirrors LSUIElement on macOS).
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) => OnExit();
            // Before the windows close, which would otherwise end the wall monitor.
            desktop.ShutdownRequested += (_, _) =>
            {
                Log.Line("[Quit] asked by the system");
                WallMonitor.Quitting();
            };
            // A termination signal (logout, systemctl --user stop, the dev
            // scripts' pkill) has to leave through that same Exit, not through
            // the runtime's exit() — see LinuxTerminationSignal. Held for the
            // process's lifetime: the app answers signals until it is gone.
            if (OperatingSystem.IsLinux())
                _termination = LinuxTerminationSignal.Install(() => Dispatcher.UIThread.Post(RequestShutdown));
        }

        WallMonitor = new WallMonitorController(Settings, () => _mainWindow, OpenPanel);
        SetupAlerts();
        SetupTray();

        // Before the hotkey registers with the portal, which only accepts the
        // app id once a quickprotect.desktop is installed.
        if (OperatingSystem.IsLinux())
            LinuxDesktopEntries.EnsureUsable();

        // Global hotkey toggles the panel; re-applied whenever the binding changes.
        _hotkey = GlobalHotkeyFactory.Create(ToggleMainWindow);
        ApplyHotkey();
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "GlobalHotkey") Dispatcher.UIThread.Post(ApplyHotkey);
            if (e.PropertyName == nameof(AppSettings.Appearance))
                Dispatcher.UIThread.Post(() => ApplyAppearance(Settings.Appearance));
        };
        // A site's controller/API-key change invalidates live streams and any
        // pending keep-alive grace — stale clients would keep talking to the
        // old host. The site raises only on an actual value change.
        Hub.ConnectionChanged += (_, siteId) => Dispatcher.UIThread.Post(() => ReconnectController(siteId));

        // Kick off an initial fetch when any site has credentials.
        if (Settings.Sites.Any(s => s.IsConfigured))
            _ = Hub.FetchCamerasAsync();

        // A second app launch signals this instead of starting (see Program).
        StartShowPanelListener();

        if (!Settings.HasCompletedOnboarding)
            ShowOnboarding();
        else if (Program.AlertLink is { } link)
            // A notification was clicked while the app wasn't running.
            Dispatcher.UIThread.Post(() => OpenAlert(link));
        else if (Program.LaunchArgs.Contains("--open-panel"))
            // Debug/testing affordance: open the camera panel immediately.
            Dispatcher.UIThread.Post(ToggleMainWindow);
        else if (Program.LaunchArgs.Contains("--open-settings"))
            Dispatcher.UIThread.Post(ShowSettings);

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTray()
    {
        var menu = new NativeMenu();

        var open = new NativeMenuItem(Localization.Loc.Get("Open QuickProtect"));
        open.Click += (_, _) => ToggleMainWindow();
        menu.Add(open);

        var settings = new NativeMenuItem(Localization.Loc.Get("Settings…"));
        settings.Click += (_, _) => ShowSettings();
        menu.Add(settings);

        menu.Add(new NativeMenuItemSeparator());
        var wall = new NativeMenuItem(Localization.Loc.Get("Wall Monitor")) { Menu = new NativeMenu() };
        FillWallMonitorMenu(wall.Menu);
        WallMonitor.Changed += (_, _) => FillWallMonitorMenu(wall.Menu);
        menu.Add(wall);
        menu.Add(PauseAlertsItem());

        menu.Add(new NativeMenuItemSeparator());

        var quit = new NativeMenuItem(Localization.Loc.Get("Quit QuickProtect"));
        quit.Click += (_, _) => Shutdown();
        menu.Add(quit);

        _tray = new TrayIcon
        {
            Icon = ApertureIcon.Create(),
            ToolTipText = "QuickProtect",
            Menu = menu,
            IsVisible = true
        };
        // Left-click opens the camera panel (right-click shows the menu natively).
        _tray.Clicked += (_, _) =>
        {
            // A double-click opens the panel like a click; its second half doesn't close it again.
            if (_mainWindow is not { JustOpened: true }) ToggleMainWindow();
        };
        AttachTrayIcon(this, _tray);
    }

    /// <summary>"Wall Monitor ▸ display…", kept up to date with the connected displays.</summary>
    private void FillWallMonitorMenu(NativeMenu menu)
    {
        menu.Items.Clear();
        foreach (var display in WallMonitor.Displays())
        {
            var item = new NativeMenuItem(display.Name)
            {
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = Settings.WallMonitorDisplay == display.Id
            };
            var id = display.Id;
            item.Click += (_, _) => WallMonitor.Toggle(id);
            menu.Add(item);
        }
        // Also the way out while its display is unplugged and not listed.
        if (Settings.WallMonitorDisplay == null) return;
        menu.Add(new NativeMenuItemSeparator());
        var off = new NativeMenuItem(Localization.Loc.Get("Turn Off"));
        off.Click += (_, _) => WallMonitor.TurnOff();
        menu.Add(off);
    }

    /// <summary>
    /// Registers <paramref name="icon"/> with the application. Since Avalonia
    /// 12.1.3 a <see cref="TrayIcon"/> is only a managed object until then: the
    /// native icon is created when it joins the Application's
    /// <c>TrayIcon.Icons</c>, so merely constructing and holding it shows nothing.
    /// </summary>
    internal static void AttachTrayIcon(Application app, TrayIcon icon)
    {
        if (TrayIcon.GetIcons(app) is { } icons) icons.Add(icon);
        else TrayIcon.SetIcons(app, [icon]);
    }

    /// <summary>Waits for the single-instance "show panel" signal from duplicate launches.</summary>
    private void StartShowPanelListener() =>
        Program.SingleInstance?.OnRaiseRequested(() => Dispatcher.UIThread.Post(ShowMainWindow));

    /// <summary>Show (never hide) the camera panel — used by external activation.</summary>
    private void ShowMainWindow()
    {
        if (_mainWindow is { IsVisible: true })
        {
            if (_mainWindow.IsOnAnotherDisplay) ReopenOnFocusedDisplay(_mainWindow);
            else _mainWindow.BringForward();
            return;
        }
        ToggleMainWindow();
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow is { IsVisible: true })
        {
            if (_mainWindow.IsOnAnotherDisplay) ReopenOnFocusedDisplay(_mainWindow);
            // Covered by other windows: closing it would look like nothing happened.
            else if (_mainWindow.IsOutOfSight) _mainWindow.BringForward();
            else _mainWindow.Hide();
            return;
        }
        // A tray click first deactivates the panel (outside-click dismiss fires),
        // then lands here — reopening would make the tray icon impossible to
        // use as a toggle. Treat a click right after an auto-hide as "close".
        if (_mainWindow != null && (DateTime.UtcNow - _mainWindow.LastAutoHide).TotalMilliseconds < 400)
            return;
        OpenPanel();
    }

    /// <summary>
    /// Hyprland: the panel comes to the user instead of closing where they aren't.
    /// It opens anew once Hyprland has let go of the old window, which would
    /// otherwise be taken for the new one.
    /// </summary>
    private void ReopenOnFocusedDisplay(MainWindow panel)
    {
        panel.Hide();
        var attempts = 0;
        DispatcherTimer.Run(() =>
        {
            if (panel.IsVisible) return false; // opened again meanwhile
            if (Hyprland.OwnWindow(panel.Title ?? "") != null && ++attempts < 40) return true;
            OpenPanel();
            return false;
        }, TimeSpan.FromMilliseconds(25));
    }

    /// <param name="quietly">Nobody asked for it just now (a wall monitor coming
    /// back): the user is typing somewhere else, and Esc or F would end it.</param>
    private MainWindow OpenPanel(bool quietly = false)
    {
        EnsureMainWindow();
        _mainWindow!.OpensQuietly = quietly;
        _mainWindow.ShowActivated = !quietly;
        _mainWindow.Show();
        _mainWindow.OpenedAsWindow();
        if (!quietly) _mainWindow.BringForward();
        _ = Hub.FetchCamerasAsync();
        return _mainWindow;
    }

    private MainWindow EnsureMainWindow()
    {
        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow { DataContext = new MainViewModel(Hub, Settings) };
            _mainWindow.Closing += (_, e) =>
            {
                // Hide instead of destroy so streams can be torn down on hide.
                e.Cancel = OnlyHides(e.CloseReason);
                if (e.Cancel && !e.IsProgrammatic)
                {
                    Log.Line("[Panel] close requested by the window manager; hiding");
                    WallMonitor.ClosedByWindowManager();
                }
                _mainWindow!.Hide();
            };
        }
        return _mainWindow;
    }

    /// <summary>
    /// Closing the panel or the settings only hides them, except when the whole
    /// app is to end: a refusal there is the app's answer to Windows, which then
    /// can't update it, sign the user out or shut down. An X11 session manager
    /// asks the same way.
    /// </summary>
    internal static bool OnlyHides(WindowCloseReason reason)
        => reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    private void ShowOnboarding()
    {
        var vm = new OnboardingViewModel(Hub, Settings);
        var window = new OnboardingWindow { DataContext = vm };
        vm.Finished += (_, _) =>
        {
            window.Close();
            ToggleMainWindow(); // open the grid right after setup
        };
        window.Show();
        window.Activate();
    }

    public void ShowSettings()
    {
        // Settings needs a display of its own beside the wall monitor; with
        // only one, the wall monitor ends. Any other fullscreen would cover it.
        var beside = WallMonitor.IsActive ? WallMonitor.DisplayBeside : null;
        if (WallMonitor.IsActive && beside == null) _mainWindow?.Hide();
        else if (!WallMonitor.IsActive && _mainWindow is { IsVisible: true, WindowState: WindowState.FullScreen })
            _mainWindow.WindowState = WindowState.Normal;
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow { DataContext = new SettingsViewModel(Hub, Settings, Trust, Updater, Alerts.Notifier) };
            _settingsWindow.Closing += (_, e) => { e.Cancel = OnlyHides(e.CloseReason); _settingsWindow!.Hide(); };
        }
        // Hyprland opens a new window on the focused display, whatever place it asks for.
        if (beside != null && Hyprland.IsRunning) Hyprland.FocusMonitor(beside.Id);
        if (!_settingsWindow.IsVisible && MainWindow.MiddleOfDisplay(_settingsWindow, beside?.Id) is { } middle)
            _settingsWindow.Position = middle;
        KeepSettingsAbovePanel();
        _settingsWindow.Show();
        if (beside != null)
            _settingsWindow.Position = new PixelPoint(
                beside.Bounds.X + Math.Max(0, (beside.Bounds.Width - (int)(_settingsWindow.Width * _settingsWindow.RenderScaling)) / 2),
                beside.Bounds.Y + Math.Max(0, (beside.Bounds.Height - (int)(_settingsWindow.Height * _settingsWindow.RenderScaling)) / 2));
        _settingsWindow.Activate();
    }

    /// <summary>
    /// A panel that stays on top would hide Settings, so Settings is on top too
    /// while that panel is up. Not for the wall monitor, which has its own display.
    /// </summary>
    public void KeepSettingsAbovePanel()
    {
        if (_settingsWindow != null)
            _settingsWindow.Topmost = _mainWindow is { IsVisible: true, Topmost: true } && !WallMonitor.IsActive;
    }

    private static string CurrentVersion()
    {
        var v = typeof(App).Assembly.GetName().Version;
        return v == null ? "0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    /// <summary>
    /// Apply the user's accent color to the Fluent theme (accent buttons, checkboxes,
    /// combo selection). Mirrors the macOS app's customizable accent.
    /// </summary>
    public void ApplyAccent(string hex)
    {
        var value = hex.StartsWith('#') ? hex : "#" + hex;
        if (!Color.TryParse(value, out var c)) return;
        // Set the base accent and its tint/shade variants Fluent derives states from.
        foreach (var key in new[]
                 {
                     "SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2",
                     "SystemAccentColorLight3", "SystemAccentColorDark1", "SystemAccentColorDark2",
                     "SystemAccentColorDark3"
                 })
            Resources[key] = c;

        // Aurora accent-derived brushes (referenced via DynamicResource in views so
        // an accent change repaints live).
        Resources["QpAccent"] = new SolidColorBrush(c);
        Resources["QpAccentText"] = new SolidColorBrush(c);
        Resources["QpAccentSurface"] = new SolidColorBrush(Color.FromArgb(59, c.R, c.G, c.B));   // 23%
        Resources["QpAccentStrong"] = new SolidColorBrush(Color.FromArgb(204, c.R, c.G, c.B));   // 80%
    }

    /// <summary>
    /// Map the persisted appearance setting onto Avalonia's theme variant.
    /// Auto follows the OS; the video subtrees stay pinned dark via ThemeVariantScope.
    /// </summary>
    public void ApplyAppearance(AppSettings.AppearanceMode mode)
        => RequestedThemeVariant = mode switch
        {
            AppSettings.AppearanceMode.Light => ThemeVariant.Light,
            AppSettings.AppearanceMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

    /// <summary>Raised after each hotkey (re)registration with whether the OS accepted it.</summary>
    public event Action<bool>? HotkeyApplied;

    private void ApplyHotkey()
    {
        var hk = Settings.GlobalHotkey();
        var ok = _hotkey?.Update(hk?.keyCode, hk?.modifiers) ?? true;
        // Hyprland registers the portal shortcut but never gives it a key.
        if (OperatingSystem.IsLinux() && Hyprland.IsRunning) HyprlandShortcutConfig.Apply(hk?.keyCode, hk?.modifiers);
        HotkeyApplied?.Invoke(ok);
    }

    // MARK: - Stream keep-alive (the macOS scheduleStreamTeardown / teardownStreamsNow)

    /// <summary>
    /// Panel reopened: cancel any pending grace teardown so the still-connected
    /// streams are reused (the fresh tiles re-attach via the coordinator), and
    /// resume decode — each client burst-replays its buffered GOP so the picture
    /// is live immediately (no-op when nothing was paused).
    /// </summary>
    public void PanelOpened()
    {
        KeepSettingsAbovePanel();
        CancelStreamTeardown();
        Streams.SetRenderPaused(false);
    }

    /// <summary>
    /// Panel hidden: tear streams down after the configured grace period instead
    /// of at close, so a quick reopen shows video instantly and skips the fetch +
    /// per-camera POST/DELETE churn that can trip the controller's 10 req/s
    /// limit. A grace of 0 keeps the previous close-immediately behavior.
    /// </summary>
    public void PanelClosed(MainViewModel vm)
    {
        WallMonitor.PanelHidden();
        KeepSettingsAbovePanel();
        CancelStreamTeardown();
        var grace = Settings.StreamKeepAliveSeconds;
        if (grace <= 0)
        {
            TeardownStreamsNow();
            return;
        }
        // Motion and audio stop at close (macOS destroys the view tree here);
        // the streams and tile claims survive for the deferred teardown.
        vm.QuiesceForHide();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(grace) };
        timer.Tick += (_, _) => TeardownStreamsNow();
        _streamTeardownTimer = timer;
        timer.Start();
        // The streams survive but nobody sees them — stop decoding until the
        // panel reopens (each client buffers its current GOP for instant
        // resume), unless the user opted out in Settings.
        if (Settings.PauseDecodeWhileClosed)
            Streams.SetRenderPaused(true);
    }

    /// <summary>
    /// Opens the certificate review dialog over <paramref name="owner"/> and
    /// trusts the new key if the user confirms. No-op when nothing is pending.
    /// </summary>
    public async Task ReviewCertificateAsync(Window owner)
    {
        await ReviewCertificateAsync(owner, Hub.PendingCertificateChange);
    }

    /// <summary>Reviews one site's pending change (a pinned window passes its camera's).</summary>
    public async Task ReviewCertificateAsync(Window owner, CertificateChange? change)
    {
        if (change is null) return;
        if (await Views.CertificateReviewWindow.ShowAsync(owner, change))
            Hub.TrustPendingCertificate(change.Host);
    }

    /// <summary>
    /// A site's address or API key changed: drop the panel's streams (they may
    /// address the old controller), fetch that site again (clearing its old
    /// error), reconnect its pinned windows, and restart the tiles if the
    /// panel is showing.
    /// </summary>
    private async void ReconnectController(string siteId)
    {
        // The service decides which in-flight fetch is stale (see RefetchForNewConnectionAsync).
        TeardownStreamsNow(cancelFetch: false);
        PinnedWindows.SuspendForConnectionChange(siteId);
        Alerts.Live.CloseSite(siteId);
        await Hub.RefetchForNewConnectionAsync(siteId);
        PinnedWindows.ResumeAfterConnectionChange(siteId);
        if (_mainWindow is { IsVisible: true, DataContext: MainViewModel vm }
            && Hub.ServiceForSite(siteId)?.ErrorMessage == null)
            vm.StartAll();
    }

    /// <summary>
    /// Immediate stream teardown: the in-flight camera fetch (unless
    /// <paramref name="cancelFetch"/> is false), all tile streams, and the
    /// server-side allocations (DELETE per stream). Runs on grace expiry, app
    /// quit, and connection-settings changes.
    /// </summary>
    public void TeardownStreamsNow() => TeardownStreamsNow(cancelFetch: true);

    private void TeardownStreamsNow(bool cancelFetch)
    {
        CancelStreamTeardown();
        if (cancelFetch) Hub.CancelFetch();
        // Reset the pause flag so a client that restarts later decodes again.
        Streams.SetRenderPaused(false);
        if (_mainWindow?.DataContext is MainViewModel vm)
        {
            vm.StopAll();
        }
        else
        {
            Streams.ReleaseAllExceptPinned();
            Hub.CleanupStreams();
        }
    }

    // MARK: - Sleep

    /// <summary>
    /// The connections wouldn't survive sleep, and the consoles would stream to
    /// nobody until they notice. An open panel keeps its tiles.
    /// </summary>
    private void SuspendStreamsForSleep()
    {
        Log.Line("[Sleep] going to sleep — ending streams");
        Alerts.Live.CloseAll();
        Hub.SuspendForSleep();
        // A camera must not go on turning because the key was never released.
        (_mainWindow?.DataContext as MainViewModel)?.FocusTile?.PtzStopAll();
        // Kept alive for a quick reopening, which sleep rules out.
        if (_mainWindow is not { IsVisible: true }) TeardownStreamsNow();
        Streams.EndHeldStreams();
        // The releases get a moment to reach the consoles; sleep waits only
        // about two seconds for all of this.
        try { Hub.ReleasesSettled().Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException ex) { Log.Line($"[Sleep] releasing streams: {ex.InnerException?.Message}"); }
    }

    /// <summary>A console answered after sleep: its grid, focus and pinned streams start again.</summary>
    private void ResumeSite(string siteId)
    {
        Log.Line("[Sleep] console answered — starting its streams");
        Streams.Resume(siteId);
        // Cameras that were offline before have no stream to resume.
        if (_mainWindow is { IsVisible: true, DataContext: MainViewModel vm }) vm.StartAll();
    }

    private void CancelStreamTeardown()
    {
        _streamTeardownTimer?.Stop();
        _streamTeardownTimer = null;
    }

    /// <summary>Quit the app (tray menu and the panel header's power button).</summary>
    public void RequestShutdown() => Shutdown();

    private void Shutdown()
    {
        WallMonitor.Quitting();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void OnExit()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Release server-side stream allocations before the process dies. The
        // keep-alive grace doesn't apply on quit — flush it immediately.
        CloseAlerts();
        Power.Dispose();
        CancelStreamTeardown();
        Hub.CancelFetch();
        _hotkey?.Dispose();
        WallMonitor.Dispose();
        Updater.Dispose();
        PinnedWindows.CloseAll();
        Streams.Dispose();
        // Give the DELETEs a moment to reach the controller before the
        // HttpClient goes away with them; bounded so quit never hangs. Closing
        // the pinned windows and disposing the coordinator above already sent
        // most of them fire-and-forget, so wait on everything in flight, not
        // just what the cleanup calls still found.
        Hub.CleanupStreams();
        Hub.CleanupPinnedStreams();
        var released = Hub.ReleasesSettled();
        try { released.Wait(TimeSpan.FromSeconds(2)); } catch { /* best effort on exit */ }
        Hub.Dispose();
        Video.FfmpegEngine.Tunnel?.Dispose();
        // Last: the quit these handlers exist to run is this one. From here the
        // renderer is already stopped, so a further signal has nothing left to
        // race with and the runtime's own exit() is safe again.
        _termination?.Dispose();
        Log.Line($"[Quit] cleaned up in {clock.ElapsedMilliseconds} ms");
    }
}
