using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoLoop.Host;

/// <summary>
/// Picks 1080p at 60 Hz on a 4K TV. A Pi 4 otherwise uses 4K at 30 Hz there, which loses half the frames of a
/// 60 fps clip. mpv exits if it is told to use a mode the screen lacks, so mpv is first asked which modes there are.
/// </summary>
internal static partial class ScreenMode
{
    private const int FullHdWidth = 1920;
    private const int FullHdHeight = 1080;

    /// <summary>Refresh rates to use, best first. 59.94 is the NTSC variant of 60 that some TVs offer instead.</summary>
    private static readonly decimal[] WantedRates = [60.00m, 59.94m];

    /// <summary>Loading mpv for the first time from a slow SD card can take several seconds; past this it is stuck.</summary>
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);

    /// <summary>One line of mpv's list. Name has a trailing "i" for an interlaced mode.</summary>
    internal readonly record struct Mode(string Name, int Width, int Height, decimal Rate);

    /// <summary>Only when mpv draws straight to the screen, and the settings do not already choose a mode.</summary>
    internal static bool ShouldQuery(PlayerOptions options)
    {
        bool drawsToScreen = options.VideoOutput == "drm" || options.ExtraArguments.Contains("--gpu-context=drm");
        return drawsToScreen && !options.ExtraArguments.Any(a => a.StartsWith("--drm-mode", StringComparison.Ordinal));
    }

    /// <summary>
    /// The value for mpv's --drm-mode, or null to leave the choice to mpv. A failure is only logged: it must never
    /// keep the video from starting. Throws only when <paramref name="stop"/> is cancelled.
    /// </summary>
    internal static async Task<string?> QueryAsync(PlayerOptions options, ILogger log, CancellationToken stop)
    {
        if (!ShouldQuery(options))
        {
            return null;
        }

        try
        {
            List<Mode> modes = ParseFirstScreen(await ListModesAsync(options.MpvPath, stop));
            if (modes.Count == 0)
            {
                log.LogWarning("mpv listed no screen modes; using the screen's own preferred mode.");
                return null;
            }

            string? chosen = Choose(modes);
            if (chosen != null)
            {
                log.LogInformation("The screen is larger than 1080p; switching it to {Mode}.", chosen);
            }

            return chosen;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            string reason = e is OperationCanceledException ? "mpv did not answer in time" : e.Message;
            log.LogWarning("Could not read the screen's modes ({Reason}); using its own preferred mode.", reason);
            return null;
        }
    }

    /// <summary>The modes of the first screen in mpv's list, which is the one mpv plays on. Empty if unreadable.</summary>
    internal static List<Mode> ParseFirstScreen(string output)
    {
        var modes = new List<Mode>();
        int screens = 0;
        foreach (string line in output.Split('\n'))
        {
            if (line.Contains("Available modes for", StringComparison.Ordinal))
            {
                screens++;
            }

            Match match = ModeLine().Match(line);
            if (screens == 1 && match.Success)
            {
                modes.Add(new Mode(
                    match.Groups["name"].Value,
                    int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups["height"].Value, CultureInfo.InvariantCulture),
                    decimal.Parse(match.Groups["rate"].Value, CultureInfo.InvariantCulture)));
            }
        }

        return modes;
    }

    /// <summary>1080p at 60 (or 59.94) Hz if the screen goes beyond 1080p and has that mode; otherwise null.</summary>
    internal static string? Choose(List<Mode> modes)
    {
        if (!modes.Any(m => m.Width > FullHdWidth || m.Height > FullHdHeight))
        {
            return null;
        }

        foreach (decimal rate in WantedRates)
        {
            if (modes.Any(m => m.Width == FullHdWidth && m.Height == FullHdHeight && m.Rate == rate && !m.Name.EndsWith('i')))
            {
                return string.Create(CultureInfo.InvariantCulture, $"{FullHdWidth}x{FullHdHeight}@{rate:F2}");
            }
        }

        return null;
    }

    private static async Task<string> ListModesAsync(string mpvPath, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(QueryTimeout);

        // Do not add --no-terminal: it hides the list.
        using var mpv = new Process
        {
            StartInfo = new ProcessStartInfo(mpvPath, ["--no-config", "--drm-mode=help"])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
            },
        };
        mpv.Start();
        try
        {
            string output = await mpv.StandardOutput.ReadToEndAsync(timeout.Token);
            await mpv.WaitForExitAsync(timeout.Token);
            return output;
        }
        catch (OperationCanceledException)
        {
            // Too slow, or shutting down. Kill does nothing if it has just exited.
            mpv.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>Matches for example "  Mode 5: 1920x1080 (1920x1080@60.00Hz)".</summary>
    [GeneratedRegex(@"Mode [0-9]+: (?<name>\S+) \((?<width>[0-9]{1,5})x(?<height>[0-9]{1,5})@(?<rate>[0-9]{1,4}\.[0-9]{1,3})Hz\)")]
    private static partial Regex ModeLine();
}
