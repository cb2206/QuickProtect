using System.Runtime.InteropServices;

namespace QuickProtect.App.Platform;

/// <summary>
/// Whether a window is on the workspace the user is looking at, from the
/// properties X11 window managers keep (EWMH). GNOME and KDE also keep them for
/// XWayland's windows. Hyprland is asked directly instead
/// (<see cref="Hyprland.IsInSight"/>).
/// </summary>
internal static class X11Desktop
{
    private const uint AllDesktops = 0xFFFFFFFF;

    /// <summary>Null when the window manager doesn't say.</summary>
    public static bool? IsShown(IntPtr window)
    {
        // A connection of its own: Avalonia doesn't hand out the one it uses.
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            return IsShown(Number(display, window, "_NET_WM_DESKTOP"), Number(display, XDefaultRootWindow(display), "_NET_CURRENT_DESKTOP"));
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    internal static bool? IsShown(uint? windowsDesktop, uint? currentDesktop)
        => windowsDesktop == AllDesktops ? true
            : windowsDesktop is { } own && currentDesktop is { } current ? own == current
            : null;

    private static uint? Number(IntPtr display, IntPtr window, string property)
    {
        var atom = XInternAtom(display, property, onlyIfExists: 1);
        if (atom == IntPtr.Zero) return null;
        if (XGetWindowProperty(display, window, atom, IntPtr.Zero, 1, 0, Cardinal, out _, out var format, out var count, out _, out var data) != 0)
            return null;
        // 32-bit numbers arrive as C longs.
        uint? number = format == 32 && count > 0 && data != IntPtr.Zero ? unchecked((uint)Marshal.ReadIntPtr(data).ToInt64()) : null;
        if (data != IntPtr.Zero) _ = XFree(data);
        return number;
    }

    private const nint Cardinal = 6;
    private const string LibX11 = "libX11.so.6";

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(LibX11)]
    private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11, CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, int onlyIfExists);
    [DllImport(LibX11)]
    private static extern int XFree(IntPtr data);
    [DllImport(LibX11)]
    private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, nint offset, nint length,
        int delete, nint type, out IntPtr actualType, out int actualFormat, out nuint count, out nuint left, out IntPtr data);
}
