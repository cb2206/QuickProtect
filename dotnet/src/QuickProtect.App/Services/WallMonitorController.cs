using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.ViewModels;
using QuickProtect.App.Views;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Services;

/// <summary>
/// Wall monitor: the fullscreen grid on a display of its own. It stays while
/// other apps are used, keeps the display awake, waits for the display to come
/// back when it is unplugged, and resumes at the next launch. Port of the macOS
/// <c>AppDelegate+WallMonitor</c>.
/// </summary>
public sealed class WallMonitorController : IDisposable
{
    /// <param name="Id">Identifies the display across restarts and reconnects. On
    /// Linux its connector (<c>DP-1</c>), the one name both X11 and Hyprland know
    /// it by; on Windows its device path (see <see cref="WindowsDisplays"/>).</param>
    /// <param name="Name">What the menus call it.</param>
    public sealed record Display(string Id, string Name, PixelRect Bounds);

    /// <summary>What to do about the panel, given the setting and the connected displays.</summary>
    internal enum Step { Nothing, Open, Move, Suspend }

    /// <param name="current">Where the wall monitor fills the display right now; null when it isn't up.</param>
    internal static (Step Step, Display? Display) Next(string? setting, IReadOnlyList<Display> displays,
        bool active, PixelRect? current)
    {
        if (setting == null) return (Step.Nothing, null);
        if (displays.FirstOrDefault(d => d.Id == setting) is not { } display)
            return (active ? Step.Suspend : Step.Nothing, null);
        if (!active) return (Step.Open, display);
        return current == display.Bounds ? (Step.Nothing, display) : (Step.Move, display);
    }

    /// <summary>
    /// How long a wall monitor closed through the window manager is remembered.
    /// Some desktops (Omarchy) close every window right before they log out or
    /// shut down, which must not end the mode; SUPER+W must.
    /// </summary>
    private static readonly TimeSpan ClosedByWindowManagerGrace = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Windows couldn't identify a display, which can happen while displays
    /// change, and the wall monitor's isn't among the others: it may be that one.
    /// </summary>
    internal static bool MayBeUnidentified(string? setting, IReadOnlyList<Display> displays)
        => setting != null && displays.All(d => d.Id != setting) && displays.Any(d => d.Id == d.Name);

    private const int MostLooks = 10;
    private int _looks;

    private readonly AppSettings _settings;
    private readonly Func<MainWindow?> _panel;
    private readonly Func<bool, MainWindow> _openPanel;
    private readonly DisplaySleepInhibitor _awake = new();
    /// <summary>Never shown; Avalonia only lists displays through a window.</summary>
    private readonly Window _probe = new();
    private readonly IDisposable? _hyprlandEvents;
    private DispatcherTimer? _reconcile;
    private DispatcherTimer? _forget;
    private DispatcherTimer? _stillRunning;
    private bool _active;
    private bool _keepSetting;
    private bool _closedByWindowManager;
    private bool _quitting;
    private long _displaysChangedAt;

    /// <summary>
    /// A display came or went a moment ago. That takes a window out of
    /// fullscreen just like the window manager's own shortcut does.
    /// </summary>
    public bool DisplaysJustChanged => Environment.TickCount64 - _displaysChangedAt < 3000;

    /// <summary>The setting, the displays or the state changed (menus).</summary>
    public event EventHandler? Changed;

    /// <param name="openPanel">Shows the panel (creating it if need be) and returns
    /// it; true leaves the keyboard focus where it is.</param>
    public WallMonitorController(AppSettings settings, Func<MainWindow?> panel, Func<bool, MainWindow> openPanel)
    {
        _settings = settings;
        _panel = panel;
        _openPanel = openPanel;
        _probe.Screens.Changed += (_, _) => ScheduleReconcile();
        _hyprlandEvents = Hyprland.Subscribe((name, _) =>
        {
            if (name is "monitoraddedv2" or "monitorremovedv2") Dispatcher.UIThread.Post(ScheduleReconcile);
        });
        // After launch has settled, like --open-panel.
        ScheduleReconcile();
    }

    public bool IsActive => _active;
    public bool IsActiveOn(string display) => _active && _settings.WallMonitorDisplay == display;

    public IReadOnlyList<Display> Displays()
    {
        var paths = OperatingSystem.IsWindows() ? WindowsDisplays.DevicePaths() : null;
        return Name(_probe.Screens.All.Select(s => (s.DisplayName, s.Bounds,
            paths != null && s.TryGetPlatformHandle() is { } monitor ? WindowsDisplays.DevicePath(monitor.Handle, paths) : null)));
    }

    /// <summary>
    /// Two displays of the same name get a number, in the desktop's order. The
    /// name is also the id where there is no better one (<c>StableId</c> null).
    /// </summary>
    internal static IReadOnlyList<Display> Name(IEnumerable<(string? Name, PixelRect Bounds, string? StableId)> screens)
    {
        var seen = new Dictionary<string, int>();
        var result = new List<Display>();
        foreach (var (name, bounds, stableId) in screens)
        {
            var label = string.IsNullOrWhiteSpace(name) ? $"{bounds.Width} × {bounds.Height}" : name;
            seen[label] = seen.GetValueOrDefault(label) + 1;
            if (seen[label] > 1) label = $"{label} ({seen[label]})";
            result.Add(new Display(stableId ?? label, label, bounds));
        }
        return result;
    }

    /// <summary>A display that isn't the wall monitor's, for windows opened meanwhile.</summary>
    public Display? DisplayBeside => Displays().FirstOrDefault(d => d.Id != _settings.WallMonitorDisplay);

    /// <summary>Starts the wall monitor on a display, or ends it when it is there already.</summary>
    public void Toggle(string display)
    {
        StopForgetting();
        NotQuitting();
        if (IsActiveOn(display))
        {
            _panel()?.Hide();
            return;
        }
        Suspend();
        _settings.WallMonitorDisplay = display;
        Reconcile(asked: true);
    }

    public void TurnOff()
    {
        StopForgetting();
        _settings.WallMonitorDisplay = null;
        if (_active) _panel()?.Hide();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The app is quitting: windows closing from here on don't end the mode.
    /// A shutdown the desktop asks for could still be called off by a window
    /// that refuses to close, so an app that is still there a while later
    /// carries on.
    /// </summary>
    public void Quitting()
    {
        NotQuitting();
        _quitting = true;
        StopForgetting();
        _stillRunning = new DispatcherTimer { Interval = ClosedByWindowManagerGrace };
        _stillRunning.Tick += (_, _) =>
        {
            NotQuitting();
            Reconcile();
        };
        _stillRunning.Start();
    }

    private void NotQuitting()
    {
        _stillRunning?.Stop();
        _stillRunning = null;
        _quitting = false;
    }

    /// <summary>The window manager asked the panel to close; <see cref="PanelHidden"/> follows.</summary>
    public void ClosedByWindowManager() => _closedByWindowManager = _active;

    /// <summary>The panel is gone, whoever closed it. That ends the mode, unless it only waits for its display.</summary>
    public void PanelHidden()
    {
        var graceful = _closedByWindowManager;
        _closedByWindowManager = false;
        if (!_active) return;
        _active = false;
        if (_panel()?.DataContext is MainViewModel vm) vm.IsWallMonitor = false;
        _awake.Stop();
        if (!_keepSetting && !_quitting)
        {
            if (graceful) ForgetLater();
            else _settings.WallMonitorDisplay = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Suspend()
    {
        _keepSetting = true;
        _panel()?.Hide();
        _keepSetting = false;
    }

    private void ForgetLater()
    {
        _forget = new DispatcherTimer { Interval = ClosedByWindowManagerGrace };
        _forget.Tick += (_, _) =>
        {
            StopForgetting();
            _settings.WallMonitorDisplay = null;
            Changed?.Invoke(this, EventArgs.Empty);
        };
        _forget.Start();
    }

    private void StopForgetting()
    {
        _forget?.Stop();
        _forget = null;
    }

    /// <summary>Displays come and go in bursts; look once they have settled.</summary>
    private void ScheduleReconcile()
    {
        _displaysChangedAt = Environment.TickCount64;
        if (_reconcile == null)
        {
            _reconcile = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _reconcile.Tick += (_, _) =>
            {
                _reconcile.Stop();
                Reconcile();
            };
        }
        _reconcile.Stop();
        _reconcile.Start();
    }

    /// <summary>Brings the wall monitor in line with the setting and the connected displays.</summary>
    /// <param name="asked">The user just chose the display.</param>
    private void Reconcile(bool asked = false)
    {
        if (_quitting || _forget != null || !_settings.HasCompletedOnboarding) return;
        var displays = Displays();
        if (OperatingSystem.IsWindows() && MayBeUnidentified(_settings.WallMonitorDisplay, displays) && _looks++ < MostLooks)
        {
            // No further change may announce itself: look again in a moment.
            Log.Line("[WallMonitor] Windows can't identify every display yet; looking again");
            ScheduleReconcile();
            return;
        }
        _looks = 0;
        var (step, display) = Next(_settings.WallMonitorDisplay, displays, _active, _panel()?.WallMonitorBounds);
        switch (step)
        {
            case Step.Suspend:
                Log.Line("[WallMonitor] its display is gone; waiting for it to come back");
                Suspend();
                break;
            case Step.Move:
                _panel()?.FillDisplay(display!);
                break;
            case Step.Open:
                Log.Line($"[WallMonitor] showing the cameras on {display!.Name}");
                _panel()?.Hide(); // an open panel starts over on that display
                _active = true;
                // Opened there at once: a panel shown before, then mapped on one
                // display and moved to another, was seen to get no keys (Escape).
                if (asked) Hyprland.FocusMonitor(display.Id);
                var panel = _openPanel(!asked);
                if (panel.DataContext is MainViewModel vm)
                {
                    // Once the panel shows: a tile takes over the camera's stream.
                    // It has nothing to shrink into on a display it is new to.
                    vm.ExitFocus();
                    panel.EndFocusMotion();
                    vm.IsWallMonitor = true;
                }
                panel.FillDisplay(display, takeKeyboard: asked);
                _awake.Start();
                break;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _reconcile?.Stop();
        _stillRunning?.Stop();
        StopForgetting();
        _hyprlandEvents?.Dispose();
        _awake.Dispose();
        // Not left to Windows: an installer that ends the app also closes this
        // window, by then without the renderer it waits for. The app hung there
        // until it was killed.
        _probe.Close();
    }
}
