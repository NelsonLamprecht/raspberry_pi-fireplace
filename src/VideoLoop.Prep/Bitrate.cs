using System.Globalization;

namespace VideoLoop.Prep;

/// <summary>
/// Picks the peak video bitrate (ffmpeg's <c>-maxrate</c>). The rule:
///
///   1. An explicit <c>--maxrate RATE</c> from the user always wins, as it is.
///   2. If the source's video bitrate is unknown, the default of 10 Mbit/s is used (the fixed cap the tool always had).
///   3. Otherwise the peak is the source's own video bitrate, but never more than 10 Mbit/s and never less than
///      1 Mbit/s. When the output has fewer pixels per second than the source (smaller picture, lower frame rate, or
///      both), the source bitrate is first scaled down by the same ratio.
///
/// Why: re-encoding can never add detail that is not in the source. Every bit spent above what the source itself had
/// only describes the source's compression artefacts more precisely and makes a bigger file; it does not make the
/// picture any better. A fixed 10 Mbit/s cap with CRF 18 easily lets a 3 Mbit/s phone or stock clip come out at two
/// or three times its size. Downscaling (for example 4K to 1080p, a quarter of the pixels) or dropping frames (60 to
/// 30 fps) leaves proportionally fewer pixels to describe, so proportionally fewer bits are needed for the same look.
/// The output is never scaled UP in bits when the output has more pixels per second than the source (an upscale adds
/// pixels but no detail), so the source rate is kept unchanged in that case.
///
/// The CRF still decides the quality; this is only the ceiling. On calm scenes the encoder stays well below it.
/// </summary>
internal static class Bitrate
{
    /// <summary>
    /// The default and highest automatic peak: 10 Mbit/s. This was the tool's fixed <c>--maxrate</c> before, and is
    /// plenty for 1080p60 at CRF 18. It is far below what H.264 level 4.2 (62.5 Mbit/s for High profile) and HEVC
    /// level 4.1 Main tier (20 Mbit/s) allow, so the output always stays decodable on the Pi.
    /// </summary>
    public const long DefaultPeak = 10_000_000;

    /// <summary>
    /// The lowest automatic peak: 1 Mbit/s. A very small or very heavily compressed source (for example 300 kbit/s)
    /// would otherwise get a ceiling so low that the cross-dissolve at the loop point, where two pictures are blended
    /// and the encoder briefly needs more bits, turns blocky. 1 Mbit/s is still small for a file and keeps those
    /// frames clean.
    /// </summary>
    public const long MinPeak = 1_000_000;

    /// <summary>
    /// Reads a rate in bits per second as ffmpeg writes it: a plain number ("5000000"), or a number with a
    /// "k" (thousand, "8000k"), "M" (million, "10M") or "G" (billion) suffix, upper or lower case. Decimals are
    /// allowed ("4.5M"). ffmpeg uses powers of 1000 for these suffixes, and so does this.
    /// </summary>
    /// <exception cref="ArgumentException">The text is not a positive rate.</exception>
    public static long Parse(string text)
    {
        string t = text.Trim();
        double multiplier = 1;
        if (t.Length > 0)
        {
            char last = char.ToLowerInvariant(t[^1]);
            multiplier = last switch
            {
                'k' => 1_000,
                'm' => 1_000_000,
                'g' => 1_000_000_000,
                _ => 1,
            };

            if (multiplier != 1)
            {
                t = t[..^1];
            }
        }

        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0 || double.IsInfinity(value))
        {
            throw new ArgumentException($"'{text}' is not a bitrate. Use a number of bits per second such as 5000000, 8000k or 10M.");
        }

        return (long)Math.Round(value * multiplier);
    }

    /// <summary>The rate as ffmpeg's "-maxrate" text in kbit/s, such as "4200k" (rounded to the nearest kbit/s).</summary>
    public static string ToFfmpeg(long bitsPerSecond)
    {
        long k = Math.Max(1, (long)Math.Round(bitsPerSecond / 1000.0));
        return k.ToString(CultureInfo.InvariantCulture) + "k";
    }

    /// <summary>The rate for people, such as "4.2 Mbit/s".</summary>
    public static string ToDisplay(long bitsPerSecond)
    {
        return (bitsPerSecond / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + " Mbit/s";
    }

    /// <summary>
    /// Chooses the peak video bitrate.
    /// </summary>
    /// <param name="sourceBitrate">The source's video bitrate in bits/s (from ffprobe), or null if unknown.</param>
    /// <param name="sourceWidth">Source width in pixels.</param>
    /// <param name="sourceHeight">Source height in pixels.</param>
    /// <param name="sourceFps">Source frame rate.</param>
    /// <param name="width">Output width in pixels.</param>
    /// <param name="height">Output height in pixels.</param>
    /// <param name="fps">Output frame rate.</param>
    /// <param name="requested">The user's <c>--maxrate</c> in bits/s, or null if none was given.</param>
    /// <returns>The peak in bits/s, and a short reason for the "Peak bitrate:" line.</returns>
    public static (long BitsPerSecond, string Reason) Choose(
        long? sourceBitrate, int sourceWidth, int sourceHeight, double sourceFps, int width, int height, double fps, long? requested)
    {
        if (requested is long given)
        {
            return (given, "from --maxrate");
        }

        if (sourceBitrate is not long source || source <= 0)
        {
            return (DefaultPeak, "default");
        }

        // Pixels per second: what the encoder actually has to describe. Computed in double because 4K60 is about
        // 500 million, and the product of the three would be uncomfortably close to int's 2.1 billion limit.
        double sourcePixelRate = (double)sourceWidth * sourceHeight * sourceFps;
        double outputPixelRate = (double)width * height * fps;

        double wanted = source;
        bool scaled = false;
        if (sourcePixelRate > 0 && outputPixelRate < sourcePixelRate)
        {
            wanted = source * (outputPixelRate / sourcePixelRate);
            scaled = true;
        }

        if (wanted >= DefaultPeak)
        {
            return (DefaultPeak, "default");
        }

        if (wanted <= MinPeak)
        {
            return (MinPeak, "minimum");
        }

        return ((long)Math.Round(wanted), scaled ? "the clip's own rate, scaled to the new size" : "the clip's own rate");
    }
}
