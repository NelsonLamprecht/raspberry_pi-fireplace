using System.Globalization;

namespace VideoLoop.Prep;

/// <summary>
/// Picks the output frame rate. The rule:
///
///   1. An explicit <c>--fps N</c> from the user always wins.
///   2. If the output picture is 1080p or smaller (long side at most 1920, short side at most 1080, so a
///      portrait 1080x1920 counts as well), the source frame rate is kept, but never above 60 fps.
///   3. Bigger than 1080p (for example 4K), the source frame rate is kept, but never above 30 fps.
///
/// Why: the Raspberry Pi 4 decodes H.264 1080p60 (its hardware decoder is rated for 1080p60, and the encode is
/// tagged level 4.2, which is the H.264 level that covers 1080p at 60 fps), so a 60 fps clip of a fire can stay as
/// smooth as it was filmed. Above 1080p the Pi has no H.264 headroom, so the old, conservative 30 fps cap stays.
/// </summary>
internal static class FrameRate
{
    /// <summary>
    /// Long side of the largest "1080p" picture: 1920 pixels (full HD is 1920x1080). Up to this size 60 fps is allowed.
    /// </summary>
    public const int FullHdLongSide = 1920;

    /// <summary>Short side of the largest "1080p" picture: 1080 pixels.</summary>
    public const int FullHdShortSide = 1080;

    /// <summary>
    /// Highest frame rate for 1080p and smaller: 60 fps. This is what the Pi 4's H.264 decoder is rated for and what
    /// H.264 level 4.2 allows at 1920x1080 (level 4.2 permits 522,240 macroblocks per second; 1080p60 needs
    /// 8,160 macroblocks per frame x 60 = 489,600).
    /// </summary>
    public const double MaxFpsUpTo1080p = 60.0;

    /// <summary>
    /// Highest frame rate above 1080p: 30 fps, the rule that applied to every size before 60 fps was allowed.
    /// </summary>
    public const double MaxFpsAbove1080p = 30.0;

    /// <summary>
    /// A source counts as "faster than the cap" only if it is more than half a frame per second above it. This keeps
    /// rates that are nominally at the cap but measured as a hair above it (for example 60.0002 from a variable
    /// frame rate phone clip) at their exact original rate, instead of resampling them to the cap for nothing.
    /// NTSC rates such as 59.94 (60000/1001) and 29.97 are below the cap anyway and are always kept as they are.
    /// </summary>
    private const double CapTolerance = 0.5;

    /// <summary>True if the output picture is 1080p or smaller, in landscape or portrait orientation.</summary>
    public static bool IsUpTo1080p(int width, int height)
    {
        int longSide = Math.Max(width, height);
        int shortSide = Math.Min(width, height);
        return longSide <= FullHdLongSide && shortSide <= FullHdShortSide;
    }

    /// <summary>The highest frame rate allowed for an output picture of this size (60 up to 1080p, otherwise 30).</summary>
    public static double MaxFps(int width, int height)
    {
        if (IsUpTo1080p(width, height))
        {
            return MaxFpsUpTo1080p;
        }

        return MaxFpsAbove1080p;
    }

    /// <summary>
    /// Chooses the output frame rate.
    /// </summary>
    /// <param name="sourceFps">The clip's frame rate as a number (from ffprobe).</param>
    /// <param name="sourceFpsText">The clip's frame rate as ffprobe wrote it, such as "30000/1001". When the source
    /// rate is kept, this exact fraction is handed to ffmpeg's fps filter so no rounding creeps in.</param>
    /// <param name="width">Output width in pixels.</param>
    /// <param name="height">Output height in pixels.</param>
    /// <param name="requestedFps">The user's <c>--fps</c>, or null if none was given.</param>
    /// <returns>The frame rate as a number (for the loop length and keyframe maths) and as text for ffmpeg's fps filter.</returns>
    public static (double Fps, string FpsExpr) Choose(double sourceFps, string sourceFpsText, int width, int height, double? requestedFps)
    {
        if (requestedFps is double requested)
        {
            return (requested, requested.ToString("0.######", CultureInfo.InvariantCulture));
        }

        double cap = MaxFps(width, height);
        if (sourceFps > cap + CapTolerance)
        {
            return (cap, cap.ToString("0.######", CultureInfo.InvariantCulture));
        }

        return (sourceFps, sourceFpsText);
    }
}
