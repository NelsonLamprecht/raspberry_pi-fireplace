using System.Globalization;

namespace VideoLoop.Prep;

/// <summary>
/// Reads the machine-readable progress report that ffmpeg writes when it is started with
/// <c>-progress pipe:1</c>, and turns it into a percentage, the encoded time, the speed and an estimate of
/// the time left.
///
/// ffmpeg writes the report as blocks of <c>key=value</c> lines, roughly one block every 0.5 seconds
/// (its default <c>-stats_period</c>). Every block ends with a <c>progress=continue</c> line, and the very
/// last one with <c>progress=end</c>. A block looks like this (shortened):
///
/// <code>
/// frame=1234
/// fps=61.20
/// out_time_us=41133333
/// out_time_ms=41133333
/// out_time=00:00:41.133333
/// speed=2.04x
/// progress=continue
/// </code>
///
/// Unknown values (typically in the first block) are <c>N/A</c>; those keep the previous value.
/// Feed every line to <see cref="Feed"/>; when it returns true a block is complete.
/// </summary>
internal sealed class FfmpegProgress
{
    /// <summary>Divisor for out_time_us and out_time_ms, which are both microseconds (see <see cref="Feed"/>).</summary>
    private const double MicrosecondsPerSecond = 1_000_000.0;

    // Values of the block being read, applied on its closing "progress=" line so the time keys can be ranked.
    private double? blockUs;
    private double? blockMs;
    private double? blockClock;
    private double? blockSpeed;

    /// <summary>
    /// <paramref name="totalSeconds"/> is the output length, which is 100 %: ffmpeg reports output time, not input read.
    /// </summary>
    public FfmpegProgress(double totalSeconds)
    {
        TotalSeconds = totalSeconds;
    }

    /// <summary>Length of the finished output in seconds: the "Making: ... s loop" figure.</summary>
    public double TotalSeconds { get; }

    /// <summary>How many seconds of output ffmpeg has written so far (never negative).</summary>
    public double EncodedSeconds { get; private set; }

    /// <summary>
    /// Encoding speed as a multiple of real time, as ffmpeg reports it: 2.0 means two seconds of output are
    /// produced per second of wall-clock time. Null until ffmpeg reports a number (it says "N/A" at first).
    /// </summary>
    public double? Speed { get; private set; }

    /// <summary>
    /// True once ffmpeg wrote <c>progress=end</c>. It also does so on failure, so this means "stopped", not
    /// "worked", and does not force <see cref="Percent"/> to 100.
    /// </summary>
    public bool IsEnd { get; private set; }

    /// <summary>
    /// Encoded output time / expected length, as 0..100. Clamped because the last packet can end a few ms past the
    /// computed length; the final block may also be one frame short, so a short clip can end at 99.9 %.
    /// </summary>
    public double Percent
    {
        get
        {
            if (TotalSeconds <= 0)
            {
                return 0;
            }

            return Math.Clamp(EncodedSeconds / TotalSeconds * 100.0, 0, 100);
        }
    }

    /// <summary>
    /// Estimated wall-clock seconds left: output seconds left / speed (600 s left at 2.0x = 300 s). ffmpeg's speed
    /// is an average since the start, so the estimate is steady. Null without a positive speed.
    /// </summary>
    public double? EtaSeconds
    {
        get
        {
            if (Speed is not double speed || speed <= 0)
            {
                return null;
            }

            double remaining = Math.Max(0, TotalSeconds - EncodedSeconds);
            return remaining / speed;
        }
    }

    /// <summary>
    /// Reads one line of ffmpeg's progress report. Returns true when the line closed a block
    /// (<c>progress=continue</c> or <c>progress=end</c>), which is the moment to update the display.
    ///
    /// The time keys, from best to worst:
    ///   out_time_us  microseconds as a whole number. The correctly named key, added in ffmpeg 4.1.
    ///   out_time_ms  ALSO microseconds despite the name (a historical ffmpeg bug kept for compatibility).
    ///   out_time     the same moment as text, HH:MM:SS.micro; used only when neither number is present.
    /// </summary>
    public bool Feed(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        int eq = line.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }

        string key = line[..eq].Trim();
        string value = line[(eq + 1)..].Trim();

        switch (key)
        {
            case "out_time_us":
                blockUs = ParseMicroseconds(value);
                break;
            case "out_time_ms":
                blockMs = ParseMicroseconds(value);
                break;
            case "out_time":
                blockClock = ParseClock(value);
                break;
            case "speed":
                blockSpeed = ParseSpeed(value);
                break;
            case "progress":
                ApplyBlock();
                if (value == "end")
                {
                    IsEnd = true;
                }

                return true;
            default:
                // frame, fps, bitrate, total_size, dup_frames ... are not needed for the display.
                break;
        }

        return false;
    }

    /// <summary>
    /// "16:22" below an hour, "1:02:03" from an hour on. Fractions are truncated so the clock never runs ahead.
    /// </summary>
    public static string FormatClock(double seconds)
    {
        long s = (long)Math.Max(0, seconds);
        long h = s / 3600;
        long m = s % 3600 / 60;
        long sec = s % 60;
        if (h > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{sec:00}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{m}:{sec:00}");
    }

    /// <summary>"45s", "9m 05s" or "1h 02m 03s", rounded to the nearest second.</summary>
    public static string FormatDuration(double seconds)
    {
        long s = (long)Math.Round(Math.Max(0, seconds));
        long h = s / 3600;
        long m = s % 3600 / 60;
        long sec = s % 60;
        if (h > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{h}h {m:00}m {sec:00}s");
        }

        if (m > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{m}m {sec:00}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{sec}s");
    }

    /// <summary>
    /// Takes over the values of the block that just ended. The best time key present wins (see
    /// <see cref="Feed"/>); keys that were missing or "N/A" leave the previous value in place.
    /// </summary>
    private void ApplyBlock()
    {
        double? time = blockUs ?? blockMs ?? blockClock;
        if (time is double t)
        {
            EncodedSeconds = t;
        }

        if (blockSpeed is double sp)
        {
            Speed = sp;
        }

        blockUs = null;
        blockMs = null;
        blockClock = null;
        blockSpeed = null;
    }

    /// <summary>
    /// Microseconds to seconds; null for "N/A" or negative values (before the first packet ffmpeg prints its
    /// "no timestamp" marker, about -9.2e18).
    /// </summary>
    private static double? ParseMicroseconds(string value)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) || us < 0)
        {
            return null;
        }

        return us / MicrosecondsPerSecond;
    }

    /// <summary>
    /// "HH:MM:SS.micro" to seconds; null for anything else, including a leading "-" ("no timestamp" marker).
    /// </summary>
    private static double? ParseClock(string value)
    {
        string[] parts = value.Split(':');
        if (parts.Length != 3 || value.StartsWith('-'))
        {
            return null;
        }

        var inv = CultureInfo.InvariantCulture;
        if (!int.TryParse(parts[0], NumberStyles.Integer, inv, out int h)
            || !int.TryParse(parts[1], NumberStyles.Integer, inv, out int m)
            || !double.TryParse(parts[2], NumberStyles.Float, inv, out double s))
        {
            return null;
        }

        // Seconds per hour and per minute.
        return (h * 3600) + (m * 60) + s;
    }

    /// <summary>"2.13x" or " 0.98x" (ffmpeg pads with spaces) to a number; null for "N/A".</summary>
    private static double? ParseSpeed(string value)
    {
        string number = value.Trim().TrimEnd('x', 'X').Trim();
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed) || speed < 0)
        {
            return null;
        }

        return speed;
    }
}
