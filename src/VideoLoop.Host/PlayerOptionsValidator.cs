using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Refuses settings that would make the supervisor misbehave instead of failing visibly: a check interval of 0
/// (or less) would ask mpv in a tight loop and burn a CPU core, a reply timeout of 0 would count every check as
/// missed, and a restart delay of 0 would restart a broken mpv as fast as the Pi can. Checked once at start
/// (ValidateOnStart in Program.cs), so a bad appsettings.json stops the host with one clear log line naming the
/// setting; systemd then retries it (Restart=always) and the line repeats in journalctl until it is fixed.
/// </summary>
internal sealed class PlayerOptionsValidator : IValidateOptions<PlayerOptions>
{
    /// <summary>4 KB: a few dozen event lines, the least that still makes the event log useful.</summary>
    public const long MinEventsLogBytes = 4096;

    public ValidateOptionsResult Validate(string? name, PlayerOptions o)
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(o.VideoPath))
        {
            problems.Add("Player:VideoPath must name the video file.");
        }

        if (string.IsNullOrWhiteSpace(o.MpvPath))
        {
            problems.Add("Player:MpvPath must name the mpv program.");
        }

        // NaN fails every comparison, so "!(x > 0)" also refuses a value that is not a number at all.
        if (!(o.HealthCheckSeconds > 0))
        {
            problems.Add($"Player:HealthCheckSeconds must be more than 0 (it is {o.HealthCheckSeconds}).");
        }

        if (!(o.ReplyTimeoutSeconds > 0))
        {
            problems.Add($"Player:ReplyTimeoutSeconds must be more than 0 (it is {o.ReplyTimeoutSeconds}).");
        }

        if (o.MaxMissedChecks < 1)
        {
            problems.Add($"Player:MaxMissedChecks must be at least 1 (it is {o.MaxMissedChecks}).");
        }

        if (!(o.StartupGraceSeconds >= 0))
        {
            problems.Add($"Player:StartupGraceSeconds must be 0 or more (it is {o.StartupGraceSeconds}).");
        }

        if (!(o.RestartDelaySeconds > 0))
        {
            problems.Add($"Player:RestartDelaySeconds must be more than 0 (it is {o.RestartDelaySeconds}).");
        }

        if (!(o.MaxRestartDelaySeconds >= o.RestartDelaySeconds))
        {
            problems.Add($"Player:MaxRestartDelaySeconds ({o.MaxRestartDelaySeconds}) must be at least RestartDelaySeconds ({o.RestartDelaySeconds}).");
        }

        if (!(o.StableAfterSeconds >= 0))
        {
            problems.Add($"Player:StableAfterSeconds must be 0 or more (it is {o.StableAfterSeconds}).");
        }

        // Below one line or so the file would rotate on every event and keep almost nothing.
        if (o.EventsLogMaxBytes < MinEventsLogBytes)
        {
            problems.Add($"Player:EventsLogMaxBytes must be at least {MinEventsLogBytes} (it is {o.EventsLogMaxBytes}).");
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
