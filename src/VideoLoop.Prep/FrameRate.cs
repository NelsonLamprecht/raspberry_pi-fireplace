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
/// Why: the Pi 4's H.264 decoder is rated for 1080p60 (level 4.2), but has no headroom above 1080p.
/// </summary>
internal static class FrameRate
{
    /// <summary>Long side of the largest "1080p" picture (full HD is 1920x1080).</summary>
    public const int FullHdLongSide = 1920;

    /// <summary>Short side of the largest "1080p" picture: 1080 pixels.</summary>
    public const int FullHdShortSide = 1080;

    /// <summary>
    /// Highest frame rate up to 1080p: what the Pi 4's H.264 decoder is rated for and H.264 level 4.2 allows
    /// (522,240 macroblocks/s; 1080p60 needs 8,160 x 60 = 489,600).
    /// </summary>
    public const double MaxFpsUpTo1080p = 60.0;

    /// <summary>Highest frame rate above 1080p.</summary>
    public const double MaxFpsAbove1080p = 30.0;

    /// <summary>
    /// fps above the cap that still counts as "at" the cap, so a measured 60.0002 from a variable-rate phone clip
    /// keeps its exact rate instead of being resampled for nothing.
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
            return (requested, requested.ToString("0.######", CultureInfo.InvariantCulture)); // up to 6 decimals
        }

        double cap = MaxFps(width, height);
        if (sourceFps > cap + CapTolerance)
        {
            return (cap, cap.ToString("0.######", CultureInfo.InvariantCulture));
        }

        return (sourceFps, sourceFpsText);
    }
}
