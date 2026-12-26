using System.Runtime.InteropServices;

namespace QuickProtect.App.Platform;

/// <summary>
/// Tells Windows displays apart for good. Their names don't: two equal monitors
/// share one, and some have none. The device path names the monitor model and
/// the connector it is on, so it is the same again after a reconnect or a restart.
/// </summary>
internal static class WindowsDisplays
{
    /// <summary>The device path of the monitor behind an <c>HMONITOR</c>; null when Windows can't say.</summary>
    /// <param name="paths">From <see cref="DevicePaths"/>.</param>
    public static string? DevicePath(IntPtr monitor, IReadOnlyDictionary<string, string> paths)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(monitor, ref info) ? paths.GetValueOrDefault(info.Device) : null;
    }

    /// <summary>Every active display's monitor device path, by its GDI name (<c>\\.\DISPLAY1</c>).</summary>
    public static IReadOnlyDictionary<string, string> DevicePaths()
    {
        var result = new Dictionary<string, string>();
        foreach (var path in ActivePaths())
        {
            var source = new SourceName { Type = GetSourceName, Size = Marshal.SizeOf<SourceName>(), Adapter = path.SourceAdapter, Id = path.SourceId };
            var target = new TargetName { Type = GetTargetName, Size = Marshal.SizeOf<TargetName>(), Adapter = path.TargetAdapter, Id = path.TargetId };
            if (DisplayConfigGetDeviceInfo(ref source) != 0 || DisplayConfigGetDeviceInfo(ref target) != 0) continue;
            // Mirrored displays share a source: the first one stands for both.
            if (!string.IsNullOrEmpty(target.DevicePath)) result.TryAdd(source.GdiName, target.DevicePath);
        }
        return result;
    }

    private static PathInfo[] ActivePaths()
    {
        // The displays can change between the two calls: ask again with the new sizes.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0) break;
            var paths = new PathInfo[pathCount];
            var error = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, new ModeInfo[modeCount], IntPtr.Zero);
            if (error == 0) return paths[..(int)pathCount];
            if (error != InsufficientBuffer) break;
        }
        return [];
    }

    private const uint OnlyActivePaths = 2;
    private const int InsufficientBuffer = 122;
    private const int GetSourceName = 1;
    private const int GetTargetName = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint Low;
        public int High;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_INFO</c>, 72 bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 72)]
    internal struct PathInfo
    {
        public Luid SourceAdapter;
        public uint SourceId;
        public uint SourceMode;
        public uint SourceStatus;
        public Luid TargetAdapter;
        public uint TargetId;
    }

    /// <summary><c>DISPLAYCONFIG_MODE_INFO</c>: required by the call, not read here.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    internal struct ModeInfo
    {
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SourceName
    {
        public int Type;
        public int Size;
        public Luid Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct TargetName
    {
        public int Type;
        public int Size;
        public Luid Adapter;
        public uint Id;
        public uint Flags;
        public uint Technology;
        public ushort Manufacturer;
        public ushort Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    /// <summary><c>MONITORINFOEXW</c>.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName request);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetName request);
}
