using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Refuses settings that would make the supervisor misbehave silently (a 0 s check interval spins a core, a 0 s
/// restart delay restarts a broken mpv as fast as the Pi can). Checked at start (ValidateOnStart), so a bad
/// appsettings.json stops the host with one clear log line, repeated by systemd's Restart=always until fixed.
/// </summary>
internal sealed class PlayerOptionsValidator : IValidateOptions<PlayerOptions>
{
    /// <summary>4 KB: a few dozen event lines (or a dozen diagnostics lines), the least that is still useful.</summary>
    public const long MinEventsLogBytes = 4096;

    /// <summary>Asking more often than every 10 s would only wear the card.</summary>
    public const double MinDiagnosticsIntervalSeconds = 10;

    /// <summary>One day; also far below the 49 days at which Task.Delay refuses the wait.</summary>
    public const double MaxDiagnosticsIntervalSeconds = 86400;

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

        // Much smaller and the file would rotate every few events and keep almost nothing.
        if (o.EventsLogMaxBytes < MinEventsLogBytes)
        {
            problems.Add($"Player:EventsLogMaxBytes must be at least {MinEventsLogBytes} (it is {o.EventsLogMaxBytes}).");
        }

        if (o.DiagnosticsLogMaxBytes < MinEventsLogBytes)
        {
            problems.Add($"Player:DiagnosticsLogMaxBytes must be at least {MinEventsLogBytes} (it is {o.DiagnosticsLogMaxBytes}).");
        }

        if (!(o.DiagnosticsIntervalSeconds >= MinDiagnosticsIntervalSeconds && o.DiagnosticsIntervalSeconds <= MaxDiagnosticsIntervalSeconds))
        {
            problems.Add($"Player:DiagnosticsIntervalSeconds must be {MinDiagnosticsIntervalSeconds} to {MaxDiagnosticsIntervalSeconds} (it is {o.DiagnosticsIntervalSeconds}).");
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
