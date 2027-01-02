using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QuickProtect.App.Platform;

/// <summary>
/// Lets the app end when Windows asks it to. Avalonia (12.2) then stops its
/// message loop from within that very question, but the loop only notices at the
/// next message, and a sent question isn't one. An idle app stayed until Windows
/// killed it, half a minute later.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsMessageLoop
{
    /// <summary>On the UI thread: gives its loop one more, empty, message.</summary>
    public static void Wake() => PostThreadMessage(GetCurrentThreadId(), WmNull, IntPtr.Zero, IntPtr.Zero);

    private const uint WmNull = 0;

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
