using System.Runtime.InteropServices;
using Avalonia;

namespace QuickProtect.App.Platform;

/// <summary>
/// Whether other windows hide one of ours completely (macOS asks the window's
/// <c>occlusionState</c>). Only Windows can tell: see <c>MainWindow.IsOutOfSight</c>
/// for the rest.
/// </summary>
internal static class WindowsCover
{
    /// <summary>
    /// True when nothing of <paramref name="window"/> can be seen because of
    /// windows that would go behind it if it came forward. Always-on-top windows
    /// wouldn't, so they don't count: an invisible overlay over the whole screen
    /// would otherwise cover it for good.
    /// The taskbar is one of them, hence <paramref name="displays"/>: a strip of
    /// our window behind it isn't in sight either.
    /// </summary>
    /// <param name="displays">The displays' areas without the taskbar.</param>
    public static bool IsCovered(IntPtr window, IEnumerable<PixelRect> displays)
    {
        var above = new List<PixelRect>();
        // From the front to the back, as far as our window.
        EnumWindows((other, _) =>
        {
            if (other == window) return false;
            if (IsWindowVisible(other) && !IsIconic(other) && !IsCloaked(other)
                && (GetWindowLong(other, ExStyle) & (StyleTopmost | StyleTransparent)) == 0
                && Bounds(other) is { } bounds) above.Add(bounds);
            return true;
        }, IntPtr.Zero);
        return Bounds(window) is { } own && IsCovered(own, displays, above);
    }

    /// <summary>
    /// Only what lies on a display counts as visible. A window that is on none
    /// isn't covered: bringing it forward wouldn't show it either.
    /// </summary>
    internal static bool IsCovered(PixelRect window, IEnumerable<PixelRect> displays, IEnumerable<PixelRect> above)
    {
        var visible = displays.Select(d => d.Intersect(window)).Where(HasArea).ToList();
        if (visible.Count == 0) return false;
        foreach (var cover in above)
        {
            visible = visible.SelectMany(part => Without(part, cover)).ToList();
            if (visible.Count == 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Windows hides the windows of the other virtual desktops, always-on-top ones
    /// included, but to the app they stay visible.
    /// </summary>
    public static bool IsOnAnotherDesktop(IntPtr window) => IsCloaked(window);

    private static bool HasArea(PixelRect r) => r.Width > 0 && r.Height > 0;

    /// <summary>What <paramref name="cover"/> leaves of <paramref name="part"/>: strips above, below, left and right of it.</summary>
    private static IEnumerable<PixelRect> Without(PixelRect part, PixelRect cover)
    {
        var hidden = part.Intersect(cover);
        if (!HasArea(hidden)) return [part];
        return new[]
        {
            new PixelRect(part.X, part.Y, part.Width, hidden.Y - part.Y),
            new PixelRect(part.X, hidden.Bottom, part.Width, part.Bottom - hidden.Bottom),
            new PixelRect(part.X, hidden.Y, hidden.X - part.X, hidden.Height),
            new PixelRect(hidden.Right, hidden.Y, part.Right - hidden.Right, hidden.Height)
        }.Where(HasArea);
    }

    /// <summary>The window as it is drawn: <c>GetWindowRect</c> adds the invisible resize borders.</summary>
    private static PixelRect? Bounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, ExtendedFrameBounds, out Rect r, Marshal.SizeOf<Rect>()) != 0
            && !GetWindowRect(window, out r)) return null;
        return new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// <summary>On another virtual desktop, or a suspended store app: "visible", but not drawn.</summary>
    private static bool IsCloaked(IntPtr window)
        => DwmGetWindowAttribute(window, Cloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private const int ExStyle = -20;
    private const int StyleTopmost = 0x00000008;
    /// <summary>Lets clicks through, so it is see-through too.</summary>
    private const int StyleTransparent = 0x00000020;
    private const int ExtendedFrameBounds = 9;
    private const int Cloaked = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
