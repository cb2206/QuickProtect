using System.Runtime.CompilerServices;

namespace QuickProtect.App.Tests;

/// <summary>
/// The engine writes its log next to the app's settings. On Linux the tests use a
/// folder of their own, so that they leave those of an installed app alone.
/// </summary>
internal static class TestFolders
{
    [ModuleInitializer]
    internal static void Separate()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("qp-tests-").FullName;
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, recursive: true);
    }
}
