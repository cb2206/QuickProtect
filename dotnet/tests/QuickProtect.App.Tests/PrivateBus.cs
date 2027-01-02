using System.Diagnostics;

namespace QuickProtect.App.Tests;

/// <summary>
/// A throwaway dbus-daemon. Deliberately not <c>--session</c>: the stock session
/// config lists the system's service directories, so a call reaching the bus
/// before the fake owns its name could auto-start the real xdg-desktop-portal.
/// This config allows nothing to be activated.
/// </summary>
internal sealed class PrivateBus : IDisposable
{
    private const string Config = """
        <busconfig>
          <type>session</type>
          <listen>unix:tmpdir=/tmp</listen>
          <auth>EXTERNAL</auth>
          <policy context="default">
            <allow send_destination="*" eavesdrop="true"/>
            <allow eavesdrop="true"/>
            <allow own="*"/>
          </policy>
        </busconfig>
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Process _process;
    private readonly string _configPath;

    private PrivateBus(Process process, string configPath, string address)
    {
        _process = process;
        _configPath = configPath;
        Address = address;
    }

    public string Address { get; }

    public static string? FindDaemon()
        => (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "dbus-daemon"))
            .FirstOrDefault(File.Exists);

    /// <param name="listen">Where, instead of an address of its own.</param>
    public static async Task<PrivateBus> StartAsync(string daemon, string listen = "unix:tmpdir=/tmp")
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"qp-test-bus-{Guid.NewGuid():N}.conf");
        await File.WriteAllTextAsync(configPath, Config.Replace("unix:tmpdir=/tmp", listen, StringComparison.Ordinal));
        var process = Process.Start(new ProcessStartInfo(daemon)
        {
            ArgumentList = { $"--config-file={configPath}", "--print-address", "--nofork" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("dbus-daemon did not start.");
        try
        {
            var address = await process.StandardOutput.ReadLineAsync().WaitAsync(Timeout);
            if (string.IsNullOrWhiteSpace(address))
                throw new InvalidOperationException(
                    $"dbus-daemon printed no address: {await process.StandardError.ReadToEndAsync()}");
            return new PrivateBus(process, configPath, address.Trim());
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            File.Delete(configPath);
            throw;
        }
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(Timeout);
        }
        _process.Dispose();
        File.Delete(_configPath);
    }
}
