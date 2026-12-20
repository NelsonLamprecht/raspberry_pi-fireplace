namespace VideoLoop.Imager;

/// <summary>
/// Where the core library sends its messages and progress. The command-line tool uses the console defaults
/// below; anything else that hosts the library (the tests, for example) can replace them.
/// </summary>
public static class Report
{
    /// <summary>A line of status text.</summary>
    public static Action<string> Message { get; set; } = Console.WriteLine;

    /// <summary>A warning the user should read, but which does not stop the job.</summary>
    public static Action<string> Warning { get; set; } = text => Console.Error.WriteLine("Warning: " + text);

    /// <summary>Progress of a long step: label, bytes done, bytes in total (0 when unknown).</summary>
    public static Action<string, long, long> Progress { get; set; } = ConsoleProgress;

    /// <summary>The long step has finished.</summary>
    public static Action ProgressDone { get; set; } = () => Console.WriteLine();

    /// <summary>Minimum ms between redraws (4 a second): no flicker, and console writes do not slow the copy.</summary>
    private const long RedrawIntervalMs = 250;

    private static long lastTick;

    private static void ConsoleProgress(string label, long done, long total)
    {
        var now = Environment.TickCount64;
        if (now - lastTick < RedrawIntervalMs && done != total)
        {
            return;
        }

        lastTick = now;
        const double MiB = 1024 * 1024;
        var text = total > 0
            ? $"\r{label}: {done / MiB,8:0} of {total / MiB:0} MiB ({100.0 * done / total,5:0.0}%)"
            : $"\r{label}: {done / MiB,8:0} MiB";
        Console.Write(text);
    }
}
