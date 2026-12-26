using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;

namespace QuickProtect.App.Views;

// Fullscreen, for the grid and for a single camera: what shows over the video
// goes away after a few idle seconds, and so does the pointer. Everything here
// follows the window's state, whoever changed it (F, a button, or the window
// manager's own fullscreen shortcut).
public partial class MainWindow
{
    private void EnterFullscreen()
    {
        if (WindowState == WindowState.FullScreen) return;
        var position = PanelIsMoving ? PanelTarget : Position;
        FinishPanelMotion();
        _positionBeforeFullscreen = position;
        WindowState = WindowState.FullScreen;
    }

    private PixelPoint? _positionBeforeFullscreen;

    /// <summary>Back to the window; the wall monitor has none and closes.</summary>
    private void LeaveFullscreen()
    {
        if (Vm is { IsWallMonitor: true }) Hide();
        else if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
    }

    /// <summary>
    /// The panel always opens as a window. On Windows, one that was hidden while
    /// fullscreen reports fullscreen once more as it shows, although it has its
    /// normal size: the header would hide, the edges wouldn't resize, a click
    /// outside wouldn't close it, and a wall monitor would believe it fills its display.
    /// </summary>
    internal void OpenedAsWindow()
    {
        if (!OperatingSystem.IsWindows() || WindowState != WindowState.FullScreen) return;
        WindowState = WindowState.Normal;
        // Windows put it back where it was before fullscreen, for a wall monitor
        // on that display; and it wasn't shaped while it claimed to be fullscreen.
        ShapeBeforeShowing();
        PlaceAsWindow();
    }

    private void OnWindowStateChanged(WindowState before, WindowState now)
    {
        if (Vm is not { } vm) return;
        if (now == WindowState.FullScreen)
        {
            if (PanelIsMoving)
            {
                // By the window manager's shortcut: this is the size to go back to.
                StopPanelMotion();
                _applied = new GridSize(_panelTo.Width, _panelTo.Height);
            }
            vm.FullscreenStartedFromGrid = !vm.IsFocusMode;
            vm.IsFullscreen = true;
            // Over the cameras from here on, and gone until the pointer moves.
            Grid.SetRow(HeaderLayer, 2);
            if (!vm.HeaderVisible) Fade.HideNow(HeaderBar);
            RestartHudTimer();
            StartCursorPoll();
            return;
        }
        if (before == WindowState.FullScreen)
        {
            vm.FullscreenStartedFromGrid = false;
            vm.IsFullscreen = false;
            Grid.SetRow(HeaderLayer, 0);
            _cursorPoll?.Stop();
            ShowHud(stopTimer: true);
            CheckWallMonitorFullscreen();
            if (IsOverlay && now == WindowState.Normal && _positionBeforeFullscreen is { } position)
            {
                ExpectPosition(position);
                CorrectPosition();
            }
            _positionBeforeFullscreen = null;
        }
        if (now == WindowState.Normal)
        {
            _returningToNormal = true;
            ScheduleShape(ShapeDelay);
        }
    }

    // MARK: - Header of the fullscreen grid, HUD of a fullscreen camera
    //
    // Pointer wake-up uses a global cursor poll on Windows (GetCursorPos) so the
    // chrome resurfaces on any mouse movement, including over children that
    // handle the pointer themselves; elsewhere the window's own events do it.

    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);

    private DispatcherTimer? _hudTimer;
    private DispatcherTimer? _cursorPoll;
    private (int X, int Y) _lastCursor;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point p);

    private void StartCursorPoll()
    {
        if (!OperatingSystem.IsWindows()) return;
        _cursorPoll ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _cursorPoll.Tick -= CursorPoll_Tick;
        _cursorPoll.Tick += CursorPoll_Tick;
        GetCursorPos(out var p);
        _lastCursor = (p.X, p.Y);
        _cursorPoll.Start();
    }

    private void CursorPoll_Tick(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.FullScreen) { _cursorPoll?.Stop(); return; }
        GetCursorPos(out var p);
        var moved = Math.Abs(p.X - _lastCursor.X) > 4 || Math.Abs(p.Y - _lastCursor.Y) > 4;
        _lastCursor = (p.X, p.Y);
        if (moved) PointerWoke();
    }

    private void RestartHudTimer()
    {
        if (_hudTimer == null)
        {
            _hudTimer = new DispatcherTimer { Interval = IdleDelay };
            _hudTimer.Tick += HudTimer_Tick;
        }
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void HudTimer_Tick(object? sender, EventArgs e)
    {
        _hudTimer?.Stop();
        if (WindowState != WindowState.FullScreen || !IsVisible || Vm is not { } vm) return;
        if (vm.IsFocusMode)
        {
            vm.ChromeVisible = false;
        }
        else if (HeaderInUse)
        {
            RestartHudTimer(); // looks again in a moment
            return;
        }
        else
        {
            vm.FullscreenHeaderVisible = false;
        }
        Cursor = HiddenCursor;
    }

    private static readonly Cursor HiddenCursor = new(StandardCursorType.None);

    /// <summary>The header stays under the pointer, while one of its menus is open, and while typing a search.</summary>
    private bool HeaderInUse => HeaderBar.IsPointerOver || _menuOpen || ProfileBox.IsDropDownOpen || SearchBox.IsFocused;

    private void ShowPointer() => Cursor = null;

    /// <summary>The pointer moved: whatever hides in fullscreen comes back for a moment.</summary>
    private void PointerWoke()
    {
        if (WindowState != WindowState.FullScreen || Vm is not { } vm) return;
        if (vm.IsGridMode) vm.FullscreenHeaderVisible = true;
        ShowHud();
    }

    private void ShowHud(bool stopTimer = false)
    {
        ShowPointer();
        if (Vm is { } vm) vm.ChromeVisible = true;
        if (stopTimer) _hudTimer?.Stop();
        else if (WindowState == WindowState.FullScreen) RestartHudTimer();
    }

    private Point? _lastPointer;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        // A tile appearing under a resting pointer also counts as a move.
        var at = e.GetPosition(this);
        if (_lastPointer is { } last && Math.Abs(last.X - at.X) < 1 && Math.Abs(last.Y - at.Y) < 1) return;
        _lastPointer = at;
        PointerWoke();
    }

    /// <summary>The pointer left for another display: the header has done its job, unless a menu is open.</summary>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (WindowState != WindowState.FullScreen || Vm is not { IsGridMode: true } vm) return;
        if (_menuOpen || ProfileBox.IsDropDownOpen || SearchBox.IsFocused) return;
        vm.FullscreenHeaderVisible = false;
        ShowPointer();
    }

    // MARK: - Layout menu

    private bool _menuOpen;

    private void TrackMenu(MenuFlyout flyout)
    {
        flyout.Opened += (_, _) => _menuOpen = true;
        flyout.Closed += (_, _) =>
        {
            _menuOpen = false;
            if (WindowState == WindowState.FullScreen) RestartHudTimer();
        };
    }

    /// <summary>How the cameras are arranged, and where: this panel or a wall monitor.</summary>
    private void Header_Layout(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var mode in MainViewModel.GridModes)
        {
            var item = new MenuItem
            {
                Header = Check(mode == vm.GridMode) + MainViewModel.LayoutName(mode),
                Icon = new PathIcon { Data = Icons.Find(MainViewModel.LayoutIconKey(mode)) }
            };
            var chosen = mode;
            item.Click += (_, _) => vm.SetGridMode(chosen);
            flyout.Items.Add(item);
        }
        flyout.Items.Add(new Separator());
        var wall = new MenuItem { Header = Localization.Loc.Get("Wall Monitor") };
        foreach (var display in App.Instance.WallMonitor.Displays())
        {
            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = Check(App.Instance.WallMonitor.IsActiveOn(display.Id)) + display.Name
                }
            };
            var id = display.Id;
            item.Click += (_, _) => App.Instance.WallMonitor.Toggle(id);
            wall.Items.Add(item);
        }
        flyout.Items.Add(wall);
        TrackMenu(flyout);
        flyout.ShowAt(LayoutButton);
    }

    private static string Check(bool on) => on ? "✓ " : "   ";

    private void Header_Fullscreen(object? sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.FullScreen) LeaveFullscreen(); else EnterFullscreen();
        GridRoot.Focus();
    }

    // MARK: - Keys of the grid (a focused camera has its own)

    private readonly KeyRepeatFilter _shortcutKeys = new();

    /// <summary>
    /// F and Space show the grid fullscreen and back, Esc goes back one step.
    /// Runs before the controls see the key: a header button that was clicked
    /// keeps the keyboard focus, and Space would press it again.
    /// </summary>
    private bool HandleGridKeyDown(KeyEventArgs e)
    {
        if (Vm is not { IsGridMode: true }) return false;
        // Esc puts a dragged camera down, and does nothing else.
        if (e.Key == Key.Escape && (_dragging || _dragCancelled))
        {
            EndDrag();
            _dragCancelled = true;
            return true;
        }
        var focused = FocusManager?.GetFocusedElement();
        if (e.Key is not (Key.F or Key.Space)
            || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return false;
        // Typing in the search field, or in an open menu.
        if (focused is TextBox || _menuOpen || ProfileBox.IsDropDownOpen) return false;
        // Someone using the keyboard to get around presses the focused button.
        if (e.Key == Key.Space && focused is (Button or ComboBox)
            && ((Control)focused).Classes.Contains(":focus-visible")) return false;
        GridRoot.Focus();
        if (!_shortcutKeys.Press(e.Key, Environment.TickCount64)) return true;
        if (WindowState == WindowState.FullScreen) LeaveFullscreen(); else EnterFullscreen();
        return true;
    }
}

/// <summary>
/// Tells a key press from the repeats of a held key. An X11 server reports a
/// held key as releases and presses in quick succession, so a press right
/// after a release of the same key is one too.
/// </summary>
internal sealed class KeyRepeatFilter
{
    private const long RepeatGapMs = 25;
    private readonly HashSet<Key> _held = new();
    private readonly Dictionary<Key, long> _released = new();

    /// <summary>True for a new press; false for a repeat.</summary>
    public bool Press(Key key, long nowMs)
    {
        var fresh = _held.Add(key);
        return fresh && !(_released.TryGetValue(key, out var at) && nowMs - at < RepeatGapMs);
    }

    public void Release(Key key, long nowMs)
    {
        if (_held.Remove(key)) _released[key] = nowMs;
    }

    /// <summary>The window lost the keyboard; releases go elsewhere from now on.</summary>
    public void Clear() => _held.Clear();
}
