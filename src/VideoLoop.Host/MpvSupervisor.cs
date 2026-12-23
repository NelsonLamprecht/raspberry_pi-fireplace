using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Keeps mpv running. It starts mpv full screen on a loop, then every few seconds asks it (over its control
/// socket) how far into the video it is. If mpv exits, stops answering, or stops moving through the video, it is
/// killed and started again after a wait that grows when the failures keep coming.
///
///   start mpv  ->  wait for it to open its socket and begin playing  ->  check every few seconds
///        ^                                                                       |
///        |                                          exited / no answer / frozen  v
///        +---------------------  wait (1 s, 2 s, 4 s ... up to 60 s)  <----  stop mpv
/// </summary>
internal sealed class MpvSupervisor : BackgroundService
{
    private readonly ILogger<MpvSupervisor> _log;
    private readonly PlayerOptions _o;
    private readonly EventLog _events;

    public MpvSupervisor(ILogger<MpvSupervisor> log, IOptions<PlayerOptions> options, EventLog events)
    {
        _log = log;
        _o = options.Value;
        _events = events;
    }

    /// <summary>Caps 2^failures so it cannot overflow; 2^16 x any sane first delay already exceeds any sane max.</summary>
    private const int MaxBackoffExponent = 16;

    /// <summary>How often to poll while waiting for mpv to start playing (twice a second).</summary>
    private static readonly TimeSpan StartupPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Positions closer than this (seconds) count as "not moving"; far below one frame, so only float noise is ignored.
    /// </summary>
    private const double FrozenPositionTolerance = 0.001;

    /// <summary>Time to deliver the quit command over the socket.</summary>
    private static readonly TimeSpan QuitSendTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Time for mpv to exit after a quit or a kill.</summary>
    private static readonly TimeSpan ExitWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Exponential backoff: the wait before restart number <paramref name="failures"/>+1 in a row is
    /// first * 2^failures seconds, never more than <paramref name="max"/> (1, 2, 4, 8 ... 60 s with the defaults).
    /// </summary>
    internal static double RestartDelay(double first, double max, int failures)
    {
        return Math.Min(first * Math.Pow(2, Math.Min(failures, MaxBackoffExponent)), max);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        int failures = 0;   // restarts in a row without a stable run in between; sets the waiting time
        int restarts = 0;   // total restarts since the host started, for the log

        _events.Write("host-started", $"version={StartupReport.HostVersion()}");
        while (!stop.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            string reason;
            try
            {
                reason = await RunOnceAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                reason = e.Message;
            }

            if (stop.IsCancellationRequested)
            {
                break;
            }

            // A run that lasted a while ended for a new reason, so start the waiting over from the short delay.
            if (started.Elapsed.TotalSeconds >= _o.StableAfterSeconds)
            {
                failures = 0;
            }

            double delay = RestartDelay(_o.RestartDelaySeconds, _o.MaxRestartDelaySeconds, failures);
            failures++;
            restarts++;
            _log.LogWarning("Player stopped after {Ran:F0} s: {Reason}. Restart #{Count} in {Delay:0.#} s.", started.Elapsed.TotalSeconds, reason, restarts, delay);
            _events.Write("player-stopped", string.Create(CultureInfo.InvariantCulture,
                $"ran={started.Elapsed.TotalSeconds:F0}s restart={restarts} in={delay:0.#}s reason={reason}"));

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _log.LogInformation("Supervisor stopped.");
        _events.Write("host-stopping");
    }

    /// <summary>
    /// Start mpv once and watch it until it ends. Returns a short sentence saying why it ended (so the log can say
    /// it). Returns normally only for a failure; a shutdown request surfaces as OperationCanceledException.
    /// </summary>
    private async Task<string> RunOnceAsync(CancellationToken stop)
    {
        if (!File.Exists(_o.VideoPath))
        {
            return $"the video '{_o.VideoPath}' does not exist";
        }

        if (!File.Exists(_o.MpvPath))
        {
            return $"mpv was not found at '{_o.MpvPath}' (install it with: sudo apt install mpv)";
        }

        // Asked before every start, because the TV may have been changed since the last one.
        string? screenMode = await ScreenMode.QueryAsync(_o, _log, stop);

        PrepareSocket();

        var psi = new ProcessStartInfo(_o.MpvPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in BuildArguments(screenMode))
        {
            psi.ArgumentList.Add(arg);
        }

        // systemd's description of the files it opened for this host (see EventLog) is meant for the host only.
        foreach (string name in new[] { "LISTEN_PID", "LISTEN_FDS", "LISTEN_FDNAMES" })
        {
            psi.Environment.Remove(name);
        }

        using var mpv = new Process { StartInfo = psi, EnableRaisingEvents = true };
        mpv.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log.LogInformation("mpv: {Line}", e.Data);
            }
        };
        mpv.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log.LogWarning("mpv: {Line}", e.Data);
            }
        };

        mpv.Start();
        mpv.BeginOutputReadLine();
        mpv.BeginErrorReadLine();
        _log.LogInformation("Started mpv (process {Pid}) playing {Video}.", mpv.Id, _o.VideoPath);
        _events.Write("mpv-started", $"pid={mpv.Id}");

        // Watch it on a separate task, and also wait for it to end by itself. Whichever finishes first decides.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task<string> watcher = WatchAsync(mpv, watchCts.Token);
        Task exited = mpv.WaitForExitAsync(CancellationToken.None);

        try
        {
            Task first = await Task.WhenAny(watcher, exited);
            if (stop.IsCancellationRequested)
            {
                throw new OperationCanceledException(stop);
            }

            if (first == exited)
            {
                return $"mpv exited with code {mpv.ExitCode}";
            }

            return await watcher;   // the watcher gave up on a stuck mpv; it is still running, so it is stopped below
        }
        finally
        {
            watchCts.Cancel();
            await StopMpvAsync(mpv, stop.IsCancellationRequested);
            try
            {
                File.Delete(_o.SocketPath);
            }
            catch
            {
                // an already-missing socket file is fine
            }
        }
    }

    /// <summary>The command line for mpv. Every option is explained here, once.</summary>
    private IEnumerable<string> BuildArguments(string? screenMode)
    {
        // --no-config           ignore any mpv settings files on the machine, so the behaviour is always the same
        yield return "--no-config";

        // --vo=gpu              let the GPU draw; with --gpu-context=drm (ExtraArguments) no desktop is needed
        yield return $"--vo={_o.VideoOutput}";

        // --hwdec=drm,auto-safe try the "drm" hardware decoder first, else mpv's own choice (hardware or CPU)
        yield return $"--hwdec={_o.HardwareDecoding}";

        // --fullscreen          fill the screen
        if (_o.Fullscreen)
        {
            yield return "--fullscreen";
        }

        // --loop-file=inf       repeat the one file forever (the video is prepared to loop without a jump)
        yield return "--loop-file=inf";

        // --no-terminal         do not read the keyboard or draw status text
        // --no-osc              no on-screen controls
        // --osd-level=0         no on-screen text of any kind
        // --no-input-default-bindings   a stray key press on a connected keyboard must not pause or quit the video
        yield return "--no-terminal";
        yield return "--no-osc";
        yield return "--osd-level=0";
        yield return "--no-input-default-bindings";

        // --msg-level=all=warn  only warnings and errors, which this host copies into the system log
        yield return "--msg-level=all=warn";

        // --input-ipc-server    the control socket this host uses to check on mpv (see MpvIpc)
        yield return $"--input-ipc-server={_o.SocketPath}";

        yield return $"--volume={_o.Volume.ToString(CultureInfo.InvariantCulture)}";

        if (!string.IsNullOrWhiteSpace(_o.AudioDevice))
        {
            yield return $"--audio-device={_o.AudioDevice}";
        }

        if (!string.IsNullOrWhiteSpace(_o.AudioOutput))
        {
            yield return $"--ao={_o.AudioOutput}";
        }

        // --drm-mode            1080p at 60 Hz on a 4K TV (see ScreenMode); absent = the screen's preferred mode
        if (screenMode != null)
        {
            yield return $"--drm-mode={screenMode}";
        }

        foreach (string extra in _o.ExtraArguments)
        {
            yield return extra;
        }

        // "--" marks the end of the options, so a file name can never be mistaken for one.
        yield return "--";
        yield return _o.VideoPath;
    }

    /// <summary>Make sure the socket's folder exists and no stale socket from a previous run is in the way.</summary>
    private void PrepareSocket()
    {
        string? dir = Path.GetDirectoryName(_o.SocketPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(_o.SocketPath))
        {
            File.Delete(_o.SocketPath);
        }
    }

    /// <summary>
    /// Watch a running mpv. Returns a sentence describing the problem once it decides mpv is stuck; ends quietly
    /// (by cancellation) if mpv ends first or the host is shutting down.
    /// </summary>
    private async Task<string> WatchAsync(Process mpv, CancellationToken cancel)
    {
        var interval = TimeSpan.FromSeconds(_o.HealthCheckSeconds);
        var replyTimeout = TimeSpan.FromSeconds(_o.ReplyTimeoutSeconds);

        // ---- phase 1: wait until mpv answers with a playback position (it has opened the file and started)
        var grace = Stopwatch.StartNew();
        double? lastPosition = null;
        while (lastPosition == null)
        {
            if (grace.Elapsed.TotalSeconds > _o.StartupGraceSeconds)
            {
                return $"mpv did not start playing within {_o.StartupGraceSeconds:0.#} s";
            }

            await Task.Delay(StartupPollInterval, cancel);
            lastPosition = await TryReadPositionAsync(replyTimeout, cancel);
        }

        _log.LogInformation("Playing (position {Position:F1} s). Checking every {Interval:0.#} s.", lastPosition, _o.HealthCheckSeconds);

        // ---- phase 2: keep checking that it answers AND that the picture is still moving through the video
        int missed = 0;
        while (true)
        {
            await Task.Delay(interval, cancel);

            double? position = await TryReadPositionAsync(replyTimeout, cancel);
            string? problem = null;
            if (position == null)
            {
                problem = "no answer from mpv";
            }
            else if (Math.Abs(position.Value - lastPosition!.Value) < FrozenPositionTolerance)
            {
                // Same position a whole check interval later: frozen (or paused by something).
                problem = "playback is not moving";
            }
            else
            {
                lastPosition = position;
            }

            if (problem == null)
            {
                missed = 0;
                continue;
            }

            missed++;
            _log.LogWarning("Health check failed ({Problem}), {Missed} of {Max}.", problem, missed, _o.MaxMissedChecks);
            if (missed >= _o.MaxMissedChecks)
            {
                return $"{problem} for {missed} checks in a row";
            }
        }
    }

    /// <summary>Ask mpv how many seconds into the video it is. Returns null if it does not answer properly.</summary>
    private async Task<double?> TryReadPositionAsync(TimeSpan timeout, CancellationToken cancel)
    {
        try
        {
            var value = await MpvIpc.GetPropertyAsync(_o.SocketPath, "time-pos", timeout, cancel);
            if (value is { ValueKind: System.Text.Json.JsonValueKind.Number } number)
            {
                return number.GetDouble();
            }

            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // socket not there yet, connection refused, no answer in time: all simply "not healthy right now"
            return null;
        }
    }

    /// <summary>
    /// Make sure mpv is gone. On a normal shutdown it is asked to quit first, so it can hand the screen and the
    /// sound device back cleanly. A stuck one is killed outright, because it will not listen.
    /// </summary>
    private async Task StopMpvAsync(Process mpv, bool shuttingDown)
    {
        if (mpv.HasExited)
        {
            return;
        }

        if (shuttingDown)
        {
            try
            {
                await MpvIpc.QuitAsync(_o.SocketPath, QuitSendTimeout);
                if (await WaitForExitAsync(mpv, ExitWaitTimeout))
                {
                    return;
                }
            }
            catch
            {
                // could not ask nicely; fall through and kill it
            }
        }

        try
        {
            mpv.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // it exited between our check and the kill
        }

        await WaitForExitAsync(mpv, ExitWaitTimeout);
    }

    private static async Task<bool> WaitForExitAsync(Process p, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
