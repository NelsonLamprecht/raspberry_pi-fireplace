namespace VideoLoop.Prep;

/// <summary>
/// The part of the source that is read, from <c>--start</c> and <c>--length</c>.
/// </summary>
/// <param name="Start">Where reading begins, in seconds into the source (ffmpeg's input <c>-ss</c>).</param>
/// <param name="ReadSeconds">
/// How many seconds ffmpeg reads from <see cref="Start"/> (ffmpeg's input <c>-t</c>), or null to read to the end.
/// </param>
/// <param name="Frames">
/// N: the frames the loop is made from, at the output frame rate. The finished loop has N - F frames, where F is the
/// cross-fade (see Program).
/// </param>
/// <param name="Shortened">
/// True if <c>--length</c> asked for more than the source has after <see cref="Start"/>, so the whole rest is used and
/// the loop comes out shorter than asked.
/// </param>
internal readonly record struct ClipSpan(double Start, double? ReadSeconds, int Frames, bool Shortened)
{
    /// <summary>
    /// Frames kept back at the end of what is read: 2. The last frame or two of a file, or of a cut made with
    /// <c>-t</c>, can be shorter than the others or missing after the frame-rate conversion, so they are never counted
    /// on. The tool always did this for the whole clip ("floor(duration x fps) - 2"); with <c>--length</c> the same 2
    /// frames are read on top instead, so the loop still gets exactly the asked length.
    /// </summary>
    public const int SpareFrames = 2;

    /// <summary>
    /// Chooses the span.
    ///
    /// Without a length, everything from <paramref name="start"/> to the end is used, as the tool always did:
    /// N = floor(available x fps) - 2.
    ///
    /// With a length L, the loop must have round(L x fps) frames. The cross-fade blends the last F frames into the
    /// first F and then drops those first F, so the loop is N - F frames long; therefore N = round(L x fps) + F, and
    /// ffmpeg reads (N + 2) / fps seconds (the 2 spare frames, see <see cref="SpareFrames"/>). For a 10-minute loop at
    /// 30 fps with a 2 s fade: F = 60, N = 18,000 + 60 = 18,060 frames (602 s), and 18,062 frames = 602.07 s are read.
    /// If the source does not have that much after the start, the whole rest is used, as without a length.
    /// </summary>
    /// <param name="duration">The source's length in seconds (from ffprobe).</param>
    /// <param name="start">Seconds to skip at the start of the source (<c>--start</c>, 0 for none).</param>
    /// <param name="length">Seconds the finished loop should last (<c>--length</c>), or null for "as long as possible".</param>
    /// <param name="fps">The output frame rate (every frame count is at this rate).</param>
    /// <param name="fadeFrames">F: frames in the cross-fade.</param>
    /// <exception cref="ArgumentException"><paramref name="start"/> is at or past the end of the source.</exception>
    public static ClipSpan Choose(double duration, double start, double? length, double fps, int fadeFrames)
    {
        if (start >= duration)
        {
            throw new ArgumentException(
                $"--start {TimeText.Format(start, HasHours(start, duration))} is at or past the end of the clip, which is {TimeText.Format(duration, HasHours(start, duration))} long.");
        }

        double available = duration - start;
        int allFrames = (int)Math.Floor(available * fps) - SpareFrames;

        if (length is double wanted)
        {
            int frames = (int)Math.Round(wanted * fps) + fadeFrames;
            double read = (frames + SpareFrames) / fps;
            if (read <= available)
            {
                return new ClipSpan(start, read, frames, Shortened: false);
            }

            // Not enough clip: fall back to the whole rest, exactly as without --length. Program warns.
            return new ClipSpan(start, null, allFrames, Shortened: true);
        }

        return new ClipSpan(start, null, allFrames, Shortened: false);
    }

    /// <summary>
    /// True if times on the "Using:" line need an hours part: when the source (or the start) is an hour or longer
    /// (3600 seconds).
    /// </summary>
    public static bool HasHours(double start, double duration) => Math.Max(start, duration) >= 3600;
}
