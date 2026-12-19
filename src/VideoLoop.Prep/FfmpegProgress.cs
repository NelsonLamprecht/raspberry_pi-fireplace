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
/// Values that ffmpeg does not know yet (typically in the first block, before the first frame has been
/// written) are printed as <c>N/A</c>; those are ignored and the previous value is kept.
///
/// This class only parses text and does arithmetic, so it can be tested without running ffmpeg.
/// Feed it every line with <see cref="Feed"/>; when that returns true a block is complete and the
/// properties describe the latest state.
/// </summary>
internal sealed class FfmpegProgress
{
    /// <summary>
    /// One second in microseconds. ffmpeg's <c>out_time_us</c> and <c>out_time_ms</c> are both counted in
    /// microseconds (see <see cref="Feed"/> for why the "ms" one is not milliseconds), so dividing by this
    /// gives seconds.
    /// </summary>
    private const double MicrosecondsPerSecond = 1_000_000.0;

    // Values seen so far in the block that is being read. They are only applied when the block's closing
    // "progress=" line arrives, so the three time keys can be ranked against each other (see ApplyBlock).
    private double? blockUs;
    private double? blockMs;
    private double? blockClock;
    private double? blockSpeed;

    /// <summary>
    /// Creates a parser for an encode whose result will be <paramref name="totalSeconds"/> long. That length
    /// is what 100 % means, because ffmpeg reports how much of the OUTPUT has been written (output time),
    /// not how much of the input it has read.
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
    /// True once ffmpeg has written <c>progress=end</c>, its last block. Note that ffmpeg also writes it when
    /// the encode FAILS, so it means "ffmpeg stopped", not "the encode worked"; the exit code says that.
    /// For that reason it does not force <see cref="Percent"/> to 100.
    /// </summary>
    public bool IsEnd { get; private set; }

    /// <summary>
    /// How far the encode is, from 0 to 100. It is the encoded output time divided by the expected output
    /// length, times 100. It is clamped to 0..100 because the last frame or audio packet can end a few
    /// milliseconds after the computed loop length (and a nonsense value is worse than "100 %"). It is not
    /// forced to 100 at the end: a successful encode's last block is within about one frame of the expected
    /// length (ffmpeg may report the start of the last frame rather than its end). On a long loop that is
    /// invisible (1/30 s of 2322.9 s is 0.001 %, shown as 100.0 %); on a 20 s test clip it shows as 99.9 %.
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
    /// Estimated wall-clock seconds until the encode is finished, or null while it cannot be estimated.
    ///
    /// The math: what is left is measured in seconds of OUTPUT (total length minus what is already written).
    /// ffmpeg's speed says how many seconds of output it makes per second of real time, so the real time
    /// needed is "output seconds left / speed". Example: 600 s of video left at 2.0x takes 300 s; at 0.5x it
    /// takes 1200 s. ffmpeg's speed is an average since the start of the encode, which keeps the estimate
    /// steady instead of jumping with every block.
    ///
    /// Without a speed (ffmpeg printed "N/A") or with a speed of 0 (nothing written yet) the division would
    /// be meaningless or infinite, so there is no estimate.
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
    ///   out_time_ms  ALSO microseconds, despite the name. Older ffmpeg versions printed microseconds under
    ///                this name by mistake; when it was noticed, out_time_us was added with the same value and
    ///                out_time_ms was kept unchanged so existing scripts would not break. So it is divided by
    ///                1,000,000 too, never by 1,000.
    ///   out_time     the same moment as text, HH:MM:SS.micro (for example 00:16:22.400000). Only used when
    ///                neither number is present.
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
    /// Shows a length of time like a player does: "16:22" (minutes:seconds) below an hour, "1:02:03"
    /// (hours:minutes:seconds) from an hour on. Fractions of a second are dropped, not rounded, so the
    /// clock never shows a second that has not been reached yet.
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

    /// <summary>
    /// Shows a duration in words-ish form for the estimate and the final summary: "45s", "9m 05s",
    /// "1h 02m 03s". The seconds are rounded to the nearest whole second, because an estimate is not
    /// accurate to a fraction of a second anyway.
    /// </summary>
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
    /// out_time_us / out_time_ms: a whole number of microseconds. Returns seconds, or null for "N/A" and for
    /// negative values. Before the first packet is written ffmpeg can print a large negative number here (its
    /// "no timestamp" marker, about -9.2e18), which must not show up as a negative time.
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
    /// out_time: "HH:MM:SS.micro", for example "00:16:22.400000". Returns seconds, or null for "N/A" or
    /// anything that does not look like that (a leading "-" is how ffmpeg shows the "no timestamp" marker).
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

        // 3600 seconds in an hour, 60 in a minute.
        return (h * 3600) + (m * 60) + s;
    }

    /// <summary>
    /// speed: a multiple of real time with an "x" after it, for example "2.13x" or " 0.98x" (ffmpeg pads it
    /// with spaces). Returns the number, or null for "N/A".
    /// </summary>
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
