using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QuickProtect.App.Video;
using QuickProtect.Core.Tests;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>
/// Picture and sound through the real engine, from a stream an <c>ffmpeg</c>
/// binary generates (see <see cref="VideoStreamClientTests"/>; skipped like it
/// where there is none).
/// </summary>
public class LiveStreamTests
{
    private sealed class RecordingSink : IAudioSink
    {
        private int _bytes, _flushes;
        public int Bytes => Volatile.Read(ref _bytes);
        public int Flushes => Volatile.Read(ref _flushes);
        public void Write(byte[] buffer, int bytes) => Interlocked.Add(ref _bytes, bytes);
        public void Flush() => Interlocked.Increment(ref _flushes);
        public void Dispose() { }
    }

    /// <summary>Serves a test pattern with a tone to the first client; null where that can't be done.</summary>
    private static async Task<(Process Server, string Url)?> Serve(int videoSeconds)
    {
        FfmpegEngine.Initialize();
        if (!FfmpegEngine.IsAvailable) return null;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live";
        listener.Stop();
        var args = $"-hide_banner -loglevel error -re -f lavfi -t {videoSeconds} -i testsrc2=size=160x120:rate=15 "
                   + "-re -f lavfi -t 30 -i sine=frequency=440:sample_rate=48000 -map 0:v -map 1:a "
                   + "-c:v libx264 -preset ultrafast -tune zerolatency -g 15 -pix_fmt yuv420p -c:a aac -flush_packets 1 "
                   + $"-listen 1 -f mpegts {url}";
        Process server;
        try
        {
            server = Process.Start(new ProcessStartInfo("ffmpeg", args) { RedirectStandardError = true, UseShellExecute = false })!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // no ffmpeg binary
        }
        await Task.Delay(700);
        if (!server.HasExited) return (server, url);
        var error = await server.StandardError.ReadToEndAsync();
        server.Dispose();
        return error.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase) ? null
            : throw new InvalidOperationException($"ffmpeg server exited early: {error}");
    }

    private static void End(Process server)
    {
        if (!server.HasExited) server.Kill();
        server.Dispose();
    }

    private static async Task Until(Func<bool> condition, string what, int everyMs = 20)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out: " + what);
            await Task.Delay(everyMs);
        }
    }

    [Fact]
    public async Task A_muted_stream_opens_no_audio_output_and_decodes_no_sound()
    {
        if (await Serve(videoSeconds: 30) is not { } live) return;
        try
        {
            var sink = new RecordingSink();
            var opened = 0;
            using var client = new VideoStreamClient { SinkFactory = (_, _) => { Interlocked.Increment(ref opened); return sink; } };
            var frames = 0;
            client.FrameReady += () => Interlocked.Increment(ref frames);
            client.SetAudioActive(true); // the focused camera, muted as by default
            client.Start(live.Url);
            await Until(() => Volatile.Read(ref frames) > 20, "picture");
            Assert.True(client.HasAudio);
            Assert.Equal(0, Volatile.Read(ref opened));

            client.SetMuted(false);
            await Until(() => sink.Bytes > 0, "sound");
            Assert.Equal(1, Volatile.Read(ref opened));

            client.SetMuted(true);
            await Until(() => sink.Flushes > 0, "flush");
            var (bytes, shown) = (sink.Bytes, Volatile.Read(ref frames));
            await Until(() => Volatile.Read(ref frames) > shown + 10, "more picture");
            Assert.Equal(bytes, sink.Bytes);
        }
        finally
        {
            End(live.Server);
        }
    }

    [Fact]
    public async Task Sound_alone_does_not_keep_a_stream_alive_but_hidden_video_does()
    {
        if (await Serve(videoSeconds: 12) is not { } live) return;
        try
        {
            var clock = new ManualClock();
            using var client = new VideoStreamClient { Clock = clock };
            var frames = 0;
            client.FrameReady += () => Interlocked.Increment(ref frames);
            client.Start(live.Url);
            await Until(() => Volatile.Read(ref frames) > 5, "picture");

            // Hidden panel: the packets are only buffered, and still count.
            client.SetRenderPaused(true);
            for (var i = 0; i < 4; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                await Task.Delay(500);
            }
            Assert.Equal(VideoState.Playing, client.State);
            client.SetRenderPaused(false);

            // The video ends; the sound goes on.
            var shown = -1;
            await Until(() => shown == (shown = Volatile.Read(ref frames)), "end of the video", everyMs: 1500);
            Assert.Equal(VideoState.Playing, client.State);
            clock.Advance(StreamSession.SilenceLimit);
            await Until(() => client.State == VideoState.Failed, "silence noticed");
            Assert.Equal(VideoStreamClient.SilentMessage, client.LastError);
            Assert.True(client.HasFrame);
        }
        finally
        {
            End(live.Server);
        }
    }

    /// <summary>
    /// Passes the first connection on to a stream until <see cref="Freeze"/>.
    /// From then on everything stays connected, new connections too, and
    /// nothing is sent: a console that hangs.
    /// </summary>
    private sealed class FreezingRelay : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _end = new();
        private readonly Uri _source;
        private readonly Task _serving;
        private volatile bool _frozen;
        private int _connections;

        public FreezingRelay(string source)
        {
            _source = new Uri(source);
            _listener.Start();
            _serving = ServeAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/live";
        public int Connections => Volatile.Read(ref _connections);
        public void Freeze() => _frozen = true;

        private async Task ServeAsync()
        {
            var held = new List<TcpClient>();
            try
            {
                using var source = new TcpClient();
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_end.Token);
                    held.Add(client);
                    if (Interlocked.Increment(ref _connections) > 1) continue;
                    await source.ConnectAsync(_source.Host, _source.Port, _end.Token);
                    _ = client.GetStream().CopyToAsync(source.GetStream(), _end.Token);
                    _ = PassOnAsync(source.GetStream(), client.GetStream());
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
            finally
            {
                foreach (var client in held) client.Dispose();
            }
        }

        private async Task PassOnAsync(NetworkStream from, NetworkStream to)
        {
            var buffer = new byte[16 * 1024];
            int n;
            while (!_frozen && (n = await from.ReadAsync(buffer, _end.Token)) > 0)
                await to.WriteAsync(buffer.AsMemory(0, n), _end.Token);
        }

        public void Dispose()
        {
            _end.Cancel();
            _serving.Wait(TimeSpan.FromSeconds(5));
            _listener.Dispose();
            _end.Dispose();
        }
    }

    [Fact]
    public async Task A_console_that_stays_connected_and_sends_nothing_at_all_counts_as_silent()
    {
        if (await Serve(videoSeconds: 30) is not { } live) return;
        try
        {
            using var relay = new FreezingRelay(live.Url);
            var clock = new ManualClock();
            using var client = new VideoStreamClient { Clock = clock };
            var (frames, lost) = (0, 0);
            client.FrameReady += () => Interlocked.Increment(ref frames);
            client.AllocationLost += () => Interlocked.Increment(ref lost);
            client.Start(relay.Url);
            await Until(() => Volatile.Read(ref frames) > 5, "picture");

            // Only the silence limit ends the session; a shorter one of the
            // socket's own would hide why, and that the URL brings nothing.
            relay.Freeze();
            await Task.Delay(7000);
            Assert.Equal(1, relay.Connections);
            Assert.Equal(VideoState.Playing, client.State);
            clock.Advance(StreamSession.SilenceLimit);
            await Until(() => client.State == VideoState.Failed, "silence noticed");
            Assert.Equal(VideoStreamClient.SilentMessage, client.LastError);

            // So do the connections after it, until a new URL is asked for.
            for (var n = 2; n <= 1 + VideoStreamClient.FailuresBeforeAllocationLost; n++)
            {
                Assert.Equal(0, Volatile.Read(ref lost));
                await Until(() => relay.Connections == n, $"connection {n}");
                clock.Advance(StreamSession.SilenceLimit);
            }
            await Until(() => Volatile.Read(ref lost) == 1, "new URL asked for");
            Assert.Equal(VideoStreamClient.SilentMessage, client.LastError);
        }
        finally
        {
            End(live.Server);
        }
    }
}
