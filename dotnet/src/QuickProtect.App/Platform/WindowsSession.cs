using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QuickProtect.App.Platform;

/// <summary>Whether the user's Windows session is locked, so nobody sees its windows.</summary>
internal static class WindowsSession
{
    /// <summary>False elsewhere, and when Windows doesn't say.</summary>
    public static bool IsLocked => OperatingSystem.IsWindows() && ReadLocked();

    [SupportedOSPlatform("windows")]
    private static bool ReadLocked()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInfoEx, out var info, out var size)) return false;
        try
        {
            // WTSINFOEX: the level (1), then from byte 8 the session's id, state and flags.
            return size >= 20 && Marshal.ReadInt32(info, 0) == 1 && Marshal.ReadInt32(info, 16) == SessionLocked;
        }
        finally
        {
            WTSFreeMemory(info);
        }
    }

    private const int CurrentSession = -1;
    private const int SessionInfoEx = 25;
    /// <summary><c>WTS_SESSIONSTATE_LOCK</c>.</summary>
    private const int SessionLocked = 0;

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int size);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
