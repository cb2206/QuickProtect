using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Platform;

/// <summary>
/// Brings a clicked Windows notification to the running app: Windows starts a
/// second copy with the link, and that one passes it on and exits. A pipe of the
/// user's own, because the "show your panel" nudge (<see cref="ISingleInstance"/>)
/// carries no data.
/// </summary>
internal sealed class AlertLinkChannel : IDisposable
{
    private const int LongestMessage = 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _closing = new();

    private AlertLinkChannel(string name, Action<string> received) => Listening = ListenAsync(name, received, _closing.Token);

    internal Task Listening { get; }

    /// <summary>Two sessions of one user are two running apps, as for the mutex.</summary>
    public static string Name
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return $"QuickProtect-AlertLink-{Environment.UserName}-{self.SessionId}";
        }
    }

    /// <param name="received">Called on a pool thread with whatever was sent.</param>
    public static AlertLinkChannel Listen(string name, Action<string> received) => new(name, received);

    /// <summary>False when nobody took it.</summary>
    public static bool Send(string name, string link)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect((int)Patience.TotalMilliseconds);
            // The click gave this copy the right to come to the front; the
            // running one needs it for its panel.
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(AnyProcess);
            pipe.Write(Encoding.UTF8.GetBytes(link));
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(string name, Action<string> received, CancellationToken closing)
    {
        while (!closing.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(closing).ConfigureAwait(false);
                if (await ReadAsync(pipe, closing).ConfigureAwait(false) is { } link) received(link);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                Log.Line($"[Alerts] a click didn't arrive: {e.Message}");
                // Not in a tight loop, should the pipe be unavailable for good.
                await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string?> ReadAsync(Stream pipe, CancellationToken closing)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(closing);
        limit.CancelAfter(Patience);
        var buffer = new byte[LongestMessage];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
            if (read == 0) return Encoding.UTF8.GetString(buffer, 0, length);
            length += read;
        }
        return null; // nothing the app sends is that long
    }

    public void Dispose() => _closing.Cancel();

    private const int AnyProcess = -1;

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
