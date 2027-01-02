using Avalonia;
using QuickProtect.Core.Services;

namespace QuickProtect.App;

internal static class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called.
    /// <summary>Raw launch arguments (e.g. <c>--open-panel</c> opens the grid at startup).</summary>
    public static string[] LaunchArgs { get; private set; } = Array.Empty<string>();

    /// <summary>The clicked notification this launch is about (Windows).</summary>
    internal static Platform.AlertLink? AlertLink { get; private set; }

    private static readonly string[] AlertSchemes =
        [Platform.WindowsAlertIdentity.InstalledScheme, Platform.WindowsAlertIdentity.StoreScheme];

    internal static Platform.AlertLink? ParseAlertLink(string? text) => Platform.AlertLink.Parse(text, AlertSchemes);

    /// <summary>
    /// This process's claim on being the one tray agent. The app picks it up in
    /// <c>OnFrameworkInitializationCompleted</c> to listen for later launches.
    /// </summary>
    internal static Platform.ISingleInstance? SingleInstance { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchArgs = args;
        if (OperatingSystem.IsWindows() && args.Length > 0 && Platform.AlertLink.IsIn(args[0], AlertSchemes))
        {
            // Anything can open such a link, so nothing else on that command line
            // counts, also when the link itself makes no sense.
            AlertLink = ParseAlertLink(args[0]);
            LaunchArgs = args = Array.Empty<string>();
        }

        // Single instance: the tray agent must never run twice (duplicate trays,
        // duplicate stream allocations). A second launch nudges the running
        // instance to show its panel instead, then exits.
        using var singleInstance = Platform.SingleInstanceFactory.Acquire();
        SingleInstance = singleInstance;
        if (!singleInstance.IsPrimary)
        {
            if (AlertLink != null && Platform.AlertLinkChannel.Send(Platform.AlertLinkChannel.Name,
                    AlertLink.ToUri(Platform.WindowsAlertIdentity.InstalledScheme))) return;
            // A failed nudge means the running instance is still starting up
            // (or this platform has no channel); either way this copy exits.
            singleInstance.RaiseRunningInstance();
            return;
        }
        // Capture any fatal exception to a log file so crashes are diagnosable
        // without a console (WinExe apps have no attached console).
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception, "AppDomain");
        TaskScheduler.UnobservedTaskException += (_, e) => { LogCrash(e.Exception, "Task"); e.SetObserved(); };

        try
        {
            // Before any Avalonia code runs: the X11 backend reads its scaling
            // variables once, while the platform initializes.
            if (OperatingSystem.IsLinux()) Platform.LinuxDisplayScaling.Apply();

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            LogCrash(ex, "Startup/UI");
            throw;
        }
    }

    /// <summary>Appends a crash to <c>%APPDATA%\QuickProtect\crash.log</c> (best effort).</summary>
    private static void LogCrash(Exception? ex, string source)
    {
        try
        {
            var path = Path.Combine(AppPaths.ConfigDirectory, "crash.log");
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n{ex}\n\n");
        }
        catch { /* nothing we can do */ }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Hyprland: menus and dropdowns drawn inside their window instead of
            // as separate X11 popup windows. A popup window reaching past the
            // panel doesn't hold focus there: the pointer crossing onto it
            // focuses whatever lies beneath (follow_mouse), which dismisses the
            // menu and ended with Hyprland closing the panel.
            .With(new X11PlatformOptions { OverlayPopups = Platform.Hyprland.IsRunning })
            .WithInterFont()
            .LogToTrace();
}
