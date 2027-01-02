namespace QuickProtect.App.Video;

/// <summary>
/// What one connection of a <see cref="VideoStreamClient"/> has delivered so
/// far, and what follows from it: when a stream without video is given up, and
/// when a reconnected one counts as recovered. Used on the session's own
/// thread only.
/// </summary>
internal sealed class StreamSession
{
    /// <summary>
    /// A session without video packets for this long is over. Sound doesn't
    /// count: a controller that lost a camera's video may go on sending it, and
    /// the picture would stay frozen for good. Same value as macOS.
    /// </summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Video for this long after the first picture proves the stream works
    /// again. One that shows a picture and breaks each time must not start its
    /// waits over, or it would ask the console again and again. Same as macOS.
    /// </summary>
    public static readonly TimeSpan ProvenAfter = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly Action _onProven;
    private long _lastVideo;
    private long? _firstPicture;

    public StreamSession(int generation, TimeProvider clock, Action onProven)
    {
        Generation = generation;
        _clock = clock;
        _onProven = onProven;
        _lastVideo = clock.GetTimestamp();
    }

    public int Generation { get; }

    /// <summary>The URL didn't open.</summary>
    public bool OpenFailed { get; set; }

    public bool HadVideo { get; private set; }

    /// <summary>It showed a picture long enough to trust it (see <see cref="ProvenAfter"/>).</summary>
    public bool IsProven { get; private set; }

    /// <summary>The session went without video for too long, and ends for it.</summary>
    public bool WentSilent { get; private set; }

    /// <summary>
    /// Nothing came of the URL: it didn't open, or opened and never sent any
    /// video. A session that broke otherwise is a network hiccup.
    /// </summary>
    public bool WasFruitless => OpenFailed || (WentSilent && !HadVideo);

    /// <summary>A video packet arrived, decoded or not (a hidden panel only buffers them).</summary>
    public void VideoArrived()
    {
        HadVideo = true;
        _lastVideo = _clock.GetTimestamp();
        if (IsProven || _firstPicture is not { } first || _clock.GetElapsedTime(first, _lastVideo) < ProvenAfter) return;
        IsProven = true;
        _onProven();
    }

    public void PictureShown() => _firstPicture ??= _clock.GetTimestamp();

    /// <summary>True from the moment the session is to end for want of video.</summary>
    public bool CheckSilence()
    {
        if (!WentSilent && _clock.GetElapsedTime(_lastVideo) >= SilenceLimit) WentSilent = true;
        return WentSilent;
    }
}
