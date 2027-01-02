using System.Collections.Concurrent;
using System.IO.Pipes;
using QuickProtect.App.Platform;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>A clicked alert's way back to the app: the link itself, and the pipe to the running copy.</summary>
public class AlertLinkTests
{
    private static readonly DateTime Start = new(2026, 3, 4, 5, 6, 7, 89, DateTimeKind.Utc);

    [Theory]
    [InlineData("66d025b301ebc903e80003ea", false)]
    [InlineData("a b&at=1?x=/é", true)] // nothing in an id may add a field
    public void A_link_survives_the_way_through_windows(string camera, bool recording)
    {
        var link = new AlertLink(camera, Start, recording);
        Assert.Equal(link, AlertLink.Parse(link.ToUri("quickprotect-alert"), "other", "quickprotect-alert"));
        // Windows may normalize a URI on its way.
        var normalized = link.ToUri("quickprotect-alert").Replace("quickprotect-alert:", "QUICKPROTECT-ALERT://").Replace("?", "/?");
        Assert.Equal(link, AlertLink.Parse(normalized, "quickprotect-alert"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--open-panel")]
    [InlineData("https:camera?id=a&at=1")]
    [InlineData("qp:")]
    [InlineData("qp:camera")]
    [InlineData("qp:delete?id=a&at=1")]
    [InlineData("qp:camera?id=&at=1")]
    [InlineData("qp:camera?id=a")]
    [InlineData("qp:camera?at=1")]
    [InlineData("qp:camera?id=a&at=-1")]
    [InlineData("qp:camera?id=a&at=99999999999999999999")]
    [InlineData("qp:camera?id=a&at=4102444800001")]
    [InlineData("qp:camera?id=a%0Ab&at=1")]
    [InlineData("qp:camera?id=a&at=1?x")]
    public void Anything_else_is_ignored(string? uri) => Assert.Null(AlertLink.Parse(uri, "qp"));

    /// <summary>What follows such a link on the command line is ignored, also behind a broken one.</summary>
    [Fact]
    public void A_broken_link_is_still_a_link()
    {
        Assert.True(AlertLink.IsIn("QP:nonsense", "other", "qp"));
        Assert.False(AlertLink.IsIn("--open-settings", "other", "qp"));
        Assert.False(AlertLink.IsIn(null, "qp"));
    }

    [Fact]
    public void An_overlong_link_is_ignored()
    {
        Assert.Null(AlertLink.Parse("qp:camera?at=1&id=" + new string('a', 129), "qp"));
        Assert.Null(AlertLink.Parse("qp:camera?id=a&at=1&x=" + new string('a', 600), "qp"));
    }

    // MARK: - To the running copy

    // The channel is Windows' alone. Elsewhere .NET puts a socket in place of the
    // pipe, which can take a second link while the first is being put away and
    // then lose it, so what comes one after the other is only tested on Windows.

    private static string NewName() => $"qp-test-{Guid.NewGuid():N}"[..24];

    [Fact]
    public async Task A_link_reaches_the_running_copy()
    {
        var name = NewName();
        var received = new BlockingCollection<string>();
        var channel = AlertLinkChannel.Listen(name, received.Add);
        var links = new[] { "qp:camera?id=ä&at=1", "qp:recording?id=b&at=2" };
        foreach (var link in links.Take(OperatingSystem.IsWindows() ? 2 : 1))
        {
            Assert.True(await Task.Run(() => AlertLinkChannel.Send(name, link)));
            Assert.True(received.TryTake(out var got, TimeSpan.FromSeconds(5)), "the link never arrived");
            Assert.Equal(link, got);
        }
        channel.Dispose();
        await channel.Listening.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_overlong_message_is_dropped_and_the_next_one_still_arrives()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = NewName();
        var received = new BlockingCollection<string>();
        using var channel = AlertLinkChannel.Listen(name, received.Add);
        using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(5000);
            await pipe.WriteAsync(new byte[1024]);
        }
        Assert.True(await Task.Run(() => AlertLinkChannel.Send(name, "next")));
        Assert.True(received.TryTake(out var got, TimeSpan.FromSeconds(5)), "the link never arrived");
        Assert.Equal("next", got);
    }

    /// <summary>The caller then falls back to bringing up the panel.</summary>
    [Fact]
    public async Task Nobody_listening_is_reported()
        => Assert.False(await Task.Run(() => AlertLinkChannel.Send(NewName(), "qp:camera?id=a&at=1")));
}
