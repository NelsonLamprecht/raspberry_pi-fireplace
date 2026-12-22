using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// While the video plays, appends one line every few minutes to a small file on the boot partition (diagnostics.log,
/// see <see cref="PlayerOptions.DiagnosticsLogPath"/>): is the video decoded by the hardware, is playback smooth,
/// how warm and how fast is the Pi. File handling and the start of each line are <see cref="EventLog"/>'s.
///
///   ... playback decode=hardware hwdec=v4l2m2m-copy codec=h264 size=1920x1080 fps=60 display=60Hz dropped=12(+3)
///       decoder-dropped=0(+0) delayed=4(+1) cpu=61.2C arm=1500MHz max=1500MHz throttled=0x0 fan=on
///
/// A value that cannot be read is written as "?". Nothing here may disturb playback, so every failure stays here.
/// </summary>
internal sealed class DiagnosticsReporter : BackgroundService
{
    /// <summary>The names videoloop.service gives the two files in its OpenFile= lines.</summary>
    public const string CurrentFdName = "videoloop-diagnostics";

    public const string OldFdName = "videoloop-diagnostics-old";

    /// <summary>Where raspi-utils-core puts vcgencmd, which asks the Pi's firmware for clocks and throttling.</summary>
    private const string DefaultVcgencmdPath = "/usr/bin/vcgencmd";

    /// <summary>The first line comes after a minute: playback has settled, and a short test run still gets one.</summary>
    private static readonly TimeSpan FirstLineDelay = TimeSpan.FromSeconds(60);

    /// <summary>vcgencmd normally answers within milliseconds.</summary>
    private static readonly TimeSpan VcgencmdTimeout = TimeSpan.FromSeconds(2);

    private const string Unknown = "?";

    private readonly ILogger _log;
    private readonly PlayerOptions _o;
    private readonly EventLog _file;
    private readonly string _sysRoot;
    private readonly string _vcgencmdPath;

    /// <summary>Runs since this object was made; only differences between two readings are used.</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>mpv's counters at the previous line, or null before the first one.</summary>
    private CounterSample? _previous;

    public DiagnosticsReporter(ILogger<DiagnosticsReporter> log, IOptions<PlayerOptions> options)
        : this(log, options.Value, new EventLog(log, options.Value.DiagnosticsLogPath, options.Value.DiagnosticsLogMaxBytes, "diagnostics log", CurrentFdName, OldFdName))
    {
    }

    /// <summary>For tests and the constructor above: another file, sysfs tree or vcgencmd program.</summary>
    internal DiagnosticsReporter(ILogger log, PlayerOptions options, EventLog file, string sysRoot = "/sys", string vcgencmdPath = DefaultVcgencmdPath)
    {
        _log = log;
        _o = options;
        _file = file;
        _sysRoot = sysRoot;
        _vcgencmdPath = vcgencmdPath;
    }

    /// <summary>What mpv says about the video. Null = not available.</summary>
    internal sealed record MpvValues(string? Hwdec, string? Codec, double? Width, double? Height, double? Fps, double? DisplayFps, CounterSample Counters);

    /// <summary>
    /// mpv's frame counters, with what is needed to tell whether they started over since: the process, the position
    /// in the video, and when it was read (both in seconds).
    /// </summary>
    internal sealed record CounterSample(long? Pid, double? Position, double ReadAt, long? Dropped, long? DecoderDropped, long? Delayed);

    /// <summary>What the Pi says about itself, ready to print except for the numbers. Null = not available.</summary>
    internal sealed record PiValues(double? CpuCelsius, double? ArmMhz, double? MaxMhz, string? Throttled, string? Fan);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_file.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(_o.DiagnosticsIntervalSeconds);
        var wait = interval < FirstLineDelay ? interval : FirstLineDelay;
        var warned = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(wait, stop);
                wait = interval;
                await WriteLineAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Not expected: each value handles its own failures. Whatever it is, the video matters more.
                if (!warned)
                {
                    warned = true;
                    _log.LogWarning(e, "Could not collect the playback diagnostics. Playback is not affected; further failures are not logged.");
                }
            }
        }
    }

    /// <summary>Collects all values and appends one line.</summary>
    internal async Task WriteLineAsync(CancellationToken stop)
    {
        var mpv = await ReadMpvAsync(stop);
        var pi = await ReadPiAsync(stop);
        _file.Write("playback", FormatDetails(mpv, _previous, pi));
        if (mpv is not null)
        {
            _previous = Remember(mpv.Counters, _previous);
        }
    }

    // ---------------------------------------------------------------- formatting

    /// <summary>The line after "playback". <paramref name="mpv"/> is null when mpv does not answer.</summary>
    internal static string FormatDetails(MpvValues? mpv, CounterSample? previous, PiValues pi)
    {
        var piText = $"cpu={Number(pi.CpuCelsius, "0.0", "C")} arm={Number(pi.ArmMhz, "0", "MHz")} max={Number(pi.MaxMhz, "0", "MHz")}"
            + $" throttled={Text(pi.Throttled)} fan={Text(pi.Fan)}";
        if (mpv is null)
        {
            return "mpv=not-answering " + piText;
        }

        // mpv names the hardware decoder in use, or says "no" when the CPU decodes.
        var decode = string.IsNullOrWhiteSpace(mpv.Hwdec) ? Unknown : mpv.Hwdec == "no" ? "cpu" : "hardware";
        var size = mpv.Width is null || mpv.Height is null ? Unknown : $"{Number(mpv.Width, "0")}x{Number(mpv.Height, "0")}";
        var now = mpv.Counters;
        var before = StartedOver(now, previous) ? null : previous;
        return $"decode={decode} hwdec={Text(mpv.Hwdec)} codec={Text(mpv.Codec)} size={size}"
            + $" fps={Number(mpv.Fps, "0.##")} display={Number(mpv.DisplayFps, "0.##", "Hz")}"
            + $" dropped={Counter(now.Dropped, before?.Dropped)} decoder-dropped={Counter(now.DecoderDropped, before?.DecoderDropped)}"
            + $" delayed={Counter(now.Delayed, before?.Delayed)} {piText}";
    }

    /// <summary>
    /// True when mpv's counters began at 0 again since the previous line: another mpv process, or the video looped
    /// (mpv resets them each time it jumps back to the start). It looped if the position is less than the time that
    /// has passed since the previous line.
    /// </summary>
    internal static bool StartedOver(CounterSample now, CounterSample? previous)
    {
        if (previous is null)
        {
            return true;
        }

        var otherProcess = now.Pid is not null && previous.Pid is not null && now.Pid != previous.Pid;
        return otherProcess || now.Position < now.ReadAt - previous.ReadAt;
    }

    /// <summary>
    /// What the next line compares with: this reading, with counters that could not be read this time taken from
    /// the one before, unless they started over.
    /// </summary>
    internal static CounterSample Remember(CounterSample now, CounterSample? previous)
    {
        var before = StartedOver(now, previous) ? null : previous;
        return now with
        {
            Pid = now.Pid ?? before?.Pid,
            Dropped = now.Dropped ?? before?.Dropped,
            DecoderDropped = now.DecoderDropped ?? before?.DecoderDropped,
            Delayed = now.Delayed ?? before?.Delayed,
        };
    }

    /// <summary>"12(+3)": the counter and its change. A counter that went down also started over.</summary>
    private static string Counter(long? now, long? before)
    {
        if (now is null)
        {
            return Unknown;
        }

        var change = before is null || before > now ? now : now - before;
        return string.Create(CultureInfo.InvariantCulture, $"{now}(+{change})");
    }

    private static string Number(double? value, string format, string unit = "")
    {
        return value is null || !double.IsFinite(value.Value) ? Unknown : value.Value.ToString(format, CultureInfo.InvariantCulture) + unit;
    }

    /// <summary>A text value that cannot break the key=value line: whitespace becomes "_".</summary>
    private static string Text(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? Unknown : string.Concat(value.Trim().Select(c => char.IsWhiteSpace(c) ? '_' : c));
    }

    // ---------------------------------------------------------------- mpv

    /// <summary>Asks mpv for its values. Null when it does not answer at all.</summary>
    private async Task<MpvValues?> ReadMpvAsync(CancellationToken stop)
    {
        var timeout = TimeSpan.FromSeconds(_o.ReplyTimeoutSeconds);
        var answering = true;

        // After the first question without an answer the rest are skipped, so a stuck mpv costs one timeout, not ten.
        async Task<JsonElement?> Ask(string property)
        {
            if (!answering)
            {
                return null;
            }

            try
            {
                return await MpvIpc.GetPropertyAsync(_o.SocketPath, property, timeout, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException)
            {
                // mpv answered with an error (a property this version does not have): only this value is missing.
                return null;
            }
            catch (Exception)
            {
                answering = false;
                return null;
            }
        }

        var pid = AsNumber(await Ask("pid"));
        if (!answering)
        {
            return null;
        }

        // The counters and the position together, so that they belong to the same moment.
        var dropped = AsNumber(await Ask("frame-drop-count"));
        var decoderDropped = AsNumber(await Ask("decoder-frame-drop-count"));
        var delayed = AsNumber(await Ask("vo-delayed-frame-count"));
        var position = AsNumber(await Ask("time-pos"));
        var counters = new CounterSample((long?)pid, position, _clock.Elapsed.TotalSeconds, (long?)dropped, (long?)decoderDropped, (long?)delayed);

        return new MpvValues(
            AsText(await Ask("hwdec-current")),
            AsText(await Ask("video-format")),
            AsNumber(await Ask("video-params/w")),
            AsNumber(await Ask("video-params/h")),
            AsNumber(await Ask("container-fps")),
            AsNumber(await Ask("display-fps")),
            counters);
    }

    private static double? AsNumber(JsonElement? value)
    {
        return value is { ValueKind: JsonValueKind.Number } number ? number.GetDouble() : null;
    }

    private static string? AsText(JsonElement? value)
    {
        return value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    }

    // ---------------------------------------------------------------- the Pi

    private async Task<PiValues> ReadPiAsync(CancellationToken stop)
    {
        // The firmware knows the real clock; the kernel only the one it asked for, so that is the fallback.
        var armMhz = ParseClockMhz(await RunVcgencmdAsync(stop, "measure_clock", "arm")) ?? ReadScaled("devices/system/cpu/cpu0/cpufreq/scaling_cur_freq");

        // Bits 16-19 remember any throttling since boot, so one look per line misses nothing.
        var throttled = ParseThrottled(await RunVcgencmdAsync(stop, "get_throttled"));

        return new PiValues(
            ReadScaled("class/thermal/thermal_zone0/temp"),
            armMhz,
            ReadScaled("devices/system/cpu/cpu0/cpufreq/scaling_max_freq"),
            throttled,
            ReadFan(_sysRoot));
    }

    /// <summary>"frequency(48)=1500345728" (Hz) to MHz, or null if it is anything else.</summary>
    internal static double? ParseClockMhz(string? output)
    {
        var text = output ?? "";
        var equals = text.IndexOf('=');
        if (!text.StartsWith("frequency(", StringComparison.Ordinal) || equals < 0)
        {
            return null;
        }

        return long.TryParse(text.AsSpan(equals + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hz) ? hz / 1e6 : null;
    }

    /// <summary>"throttled=0x50000" to "0x50000", or null if it is anything else.</summary>
    internal static string? ParseThrottled(string? output)
    {
        const string prefix = "throttled=0x";
        var text = (output ?? "").Trim();
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var digits = text[prefix.Length..];
        return digits.Length > 0 && digits.All(char.IsAsciiHexDigit) ? "0x" + digits : null;
    }

    /// <summary>
    /// The gpio-fan driver's cooling device (as in deploy/fan-selftest.sh): "off" in state 0, else "on"; "none"
    /// without such a device; null when it cannot be read.
    /// </summary>
    internal static string? ReadFan(string sysRoot)
    {
        try
        {
            foreach (var device in Directory.EnumerateDirectories(Path.Combine(sysRoot, "class/thermal"), "cooling_device*"))
            {
                if (ReadSysfs(Path.Combine(device, "type")) == "gpio-fan")
                {
                    var state = ReadSysfs(Path.Combine(device, "cur_state"));
                    return string.IsNullOrEmpty(state) ? null : state == "0" ? "off" : "on";
                }
            }

            return "none";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A sysfs number divided by 1000: temperatures are in thousandths of a degree Celsius, CPU clocks in kHz.
    /// </summary>
    private double? ReadScaled(string relativePath)
    {
        return long.TryParse(ReadSysfs(Path.Combine(_sysRoot, relativePath)), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value / 1000.0 : null;
    }

    private static string? ReadSysfs(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What vcgencmd prints, or null when it is missing, fails or takes too long (it is then killed).</summary>
    internal async Task<string?> RunVcgencmdAsync(CancellationToken stop, params string[] arguments)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(VcgencmdTimeout);
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(_vcgencmdPath, arguments)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,   // kept out of the journal
                },
            };
            process.Start();
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token);
                return process.ExitCode == 0 ? output : null;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is OperationCanceledException or Win32Exception or InvalidOperationException or IOException)
        {
            // Timed out, not installed or not allowed (Win32Exception), or gone between the check and the kill.
            return null;
        }
    }

    public override void Dispose()
    {
        _file.Dispose();
        base.Dispose();
    }
}
