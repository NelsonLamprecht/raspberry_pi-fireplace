using System.Diagnostics;
using System.Globalization;

namespace VideoLoop.Prep;

/// <summary>
/// Shows the progress of an ffmpeg encode on the console while it runs.
///
/// In a terminal, one line is rewritten in place:
///
/// <code>
/// Encoding: 42.3%  16:22 / 38:42  speed 2.1x  ETA 9m 05s
/// </code>
///
/// When the output goes to a file or a pipe (for example a CI log), rewriting a line with '\r' would leave
/// hundreds of half-lines in the file, so a plain line is printed every 5 % instead.
/// </summary>
internal sealed class EncodeProgressDisplay
{
    /// <summary>
    /// Fastest rate at which the terminal line is redrawn: at most every 500 ms, i.e. twice a second. ffmpeg
    /// itself reports about twice a second, so this mostly matters when blocks arrive in bursts; it keeps the
    /// numbers readable instead of flickering, and keeps console writes (slow on Windows) cheap.
    /// </summary>
    private static readonly TimeSpan RedrawInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// When the output is redirected, a line is printed each time the encode passes another multiple of this
    /// many percent: 5 % gives at most 20 lines for the whole encode, enough to follow it without flooding
    /// the log.
    /// </summary>
    private const double RedirectedStepPercent = 5.0;

    /// <summary>The step number of 100 %: 100 / 5 = 20.</summary>
    private const int FinalStep = (int)(100 / RedirectedStepPercent);

    private readonly FfmpegProgress progress;
    private readonly TextWriter output;
    private readonly bool interactive;
    private readonly string label;
    private readonly Stopwatch wallClock = Stopwatch.StartNew();

    // When the line was last redrawn (in Stopwatch time); null means never, so the first block shows at once.
    private TimeSpan? lastRedraw;

    // Length of the previously drawn line, so a shorter new line can be padded with spaces to wipe out the
    // end of the old one (a '\r' only moves the cursor back, it does not clear anything).
    private int lastLength;

    // Redirected output: the last 5 % step that was printed (0 = none yet, 1 = 5 %, 2 = 10 % ...).
    private int lastStep;

    /// <param name="progress">The parser that is fed ffmpeg's progress lines.</param>
    /// <param name="output">Where to write, normally <see cref="Console.Out"/>.</param>
    /// <param name="interactive">
    /// True for a terminal (rewrite one line), false for redirected output (plain lines every 5 %). Normally
    /// <c>!Console.IsOutputRedirected</c>.
    /// </param>
    /// <param name="label">Start of every line, for example "Encoding".</param>
    public EncodeProgressDisplay(FfmpegProgress progress, TextWriter output, bool interactive, string label = "Encoding")
    {
        this.progress = progress;
        this.output = output;
        this.interactive = interactive;
        this.label = label;
    }

    /// <summary>Wall-clock time since the display was created, i.e. since the encode started.</summary>
    public TimeSpan Elapsed => wallClock.Elapsed;

    /// <summary>Call after every complete progress block (when <see cref="FfmpegProgress.Feed"/> returned true).</summary>
    public void Update()
    {
        if (interactive)
        {
            TimeSpan now = wallClock.Elapsed;
            if (lastRedraw is TimeSpan last && now - last < RedrawInterval && !progress.IsEnd)
            {
                return;
            }

            lastRedraw = now;
            Draw(Describe());
            return;
        }

        // floor(percent / 5): 0 below 5 %, 1 from 5 %, 2 from 10 % ... 20 at 100 %. A line is printed only
        // when this goes up, so at most one line per 5 % step however often ffmpeg reports.
        int step = (int)Math.Floor(progress.Percent / RedirectedStepPercent);
        if (step > lastStep)
        {
            lastStep = step;
            output.WriteLine(Describe());
        }
    }

    /// <summary>
    /// Call once when ffmpeg has exited. Ends the rewritten line (so the next message starts on a fresh line)
    /// and, if the encode worked, prints how long it took.
    /// </summary>
    public void Finish(bool succeeded)
    {
        if (interactive && lastRedraw != null)
        {
            if (succeeded)
            {
                // Show the final state (100 %) even if the last block arrived within the redraw interval.
                Draw(Describe());
            }

            output.WriteLine();
        }
        else if (!interactive && succeeded && lastStep < FinalStep)
        {
            // The last block usually ends a fraction of a frame short of the computed length (for example
            // 99.98 %), so the "100 %" step line was never printed; show the final state once.
            output.WriteLine(Describe());
        }

        if (succeeded)
        {
            output.WriteLine($"Encoded in {FfmpegProgress.FormatDuration(wallClock.Elapsed.TotalSeconds)}");
        }
    }

    /// <summary>The text of one progress line, for example "Encoding: 42.3%  16:22 / 38:42  speed 2.1x  ETA 9m 05s".</summary>
    internal string Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        string percent = progress.Percent.ToString("0.0", inv);
        string times = $"{FfmpegProgress.FormatClock(progress.EncodedSeconds)} / {FfmpegProgress.FormatClock(progress.TotalSeconds)}";

        // "?" until ffmpeg reports a speed: in its first block or two it says "N/A".
        string speed = progress.Speed is double sp ? sp.ToString("0.0", inv) + "x" : "?";
        string eta = progress.EtaSeconds is double e ? FfmpegProgress.FormatDuration(e) : "?";

        return $"{label}: {percent}%  {times}  speed {speed}  ETA {eta}";
    }

    /// <summary>
    /// Rewrites the current terminal line: '\r' moves the cursor back to the start of the line, then the new
    /// text is written, padded with spaces to at least the length of the previous text so no leftover
    /// characters remain (for example when "ETA 10m 05s" becomes "ETA 9m 59s").
    /// </summary>
    private void Draw(string text)
    {
        string padded = text.PadRight(lastLength);
        lastLength = text.Length;
        output.Write('\r');
        output.Write(padded);
        output.Flush();
    }
}
