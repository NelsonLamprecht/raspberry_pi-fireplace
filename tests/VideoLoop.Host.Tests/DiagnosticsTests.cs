using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VideoLoop.Host;
using Xunit;
using static VideoLoop.Host.DiagnosticsReporter;

namespace VideoLoop.Host.Tests;

public class DiagnosticsFormatTests
{
    private static readonly PiValues Pi = new(61.234, 1500.345728, 1500, "0x0", "on");

    private const string PiText = "cpu=61.2C arm=1500MHz max=1500MHz throttled=0x0 fan=on";

    private static readonly FrameTotals Frames = new(new FrameCount(12, 3), new FrameCount(0, 0), new FrameCount(4, 1));

    private static MpvValues Mpv(string? hwdec = "v4l2m2m-copy", string? codec = "h264")
    {
        return new MpvValues(hwdec, codec, 1920, 1080, 60.000004, 59.94);
    }

    [Fact]
    public void HardwareDecodingWithTheChangeSinceThePreviousLine()
    {
        var text = FormatDetails(Mpv(), Frames, Pi);

        Assert.Equal("decode=hardware hwdec=v4l2m2m-copy codec=h264 size=1920x1080 fps=60 display=59.94Hz dropped=12(+3) decoder-dropped=0(+0) delayed=4(+1) " + PiText, text);
    }

    [Fact]
    public void NoHardwareDecoderMeansTheCpu()
    {
        Assert.StartsWith("decode=cpu hwdec=no codec=h264 ", FormatDetails(Mpv(hwdec: "no"), Frames, Pi));
    }

    [Fact]
    public void UnknownValuesAreQuestionMarks()
    {
        var mpv = new MpvValues(null, null, null, 1080, null, null);

        Assert.Equal(
            "decode=? hwdec=? codec=? size=? fps=? display=? dropped=? decoder-dropped=? delayed=? cpu=? arm=? max=? throttled=? fan=?",
            FormatDetails(mpv, new FrameTotals(null, null, null), new PiValues(null, null, null, null, null)));
    }

    [Fact]
    public void WhitespaceInAValueCannotBreakTheLine()
    {
        Assert.Contains(" codec=a_b_c ", FormatDetails(Mpv(codec: "a b\nc"), Frames, Pi));
    }

    [Fact]
    public void AnMpvThatDoesNotAnswerLeavesThePisValues()
    {
        Assert.Equal("mpv=not-answering " + PiText, FormatWithoutMpv(Pi));
    }
}

public class FrameCountersTests
{
    private readonly FrameCounters counters = new();

    /// <summary>A reading <paramref name="at"/> seconds after the first mpv started; without a loop the position is the same.</summary>
    private void Add(double at, long? dropped, double? position, long? pid = 812, long? delayed = 0)
    {
        counters.Add(new CounterSample(pid, position, at, dropped, 0, delayed));
    }

    private void AssertDropped(long total, long change)
    {
        Assert.Equal(new FrameCount(total, change), counters.TakeLine().Dropped);
    }

    [Fact]
    public void SeveralReadingsBetweenLinesAddUp()
    {
        Add(5, 2, position: 5);
        Add(10, 2, position: 10);
        Add(15, 7, position: 15);
        AssertDropped(7, 7);

        Add(20, 8, position: 20);
        Add(25, 10, position: 25);
        AssertDropped(10, 3);

        Add(30, 10, position: 30);
        AssertDropped(10, 0);
    }

    [Fact]
    public void DropsBeforeAndAfterALoopKeepAddingUp()
    {
        // A 12 s video.
        Add(5, 4, position: 5);
        Add(10, 9, position: 10);
        AssertDropped(9, 9);

        // Looped, once with a lower count and once with a higher one.
        Add(15, 3, position: 3);
        Add(20, 8, position: 8);
        Add(25, 11, position: 1);
        AssertDropped(28, 19);
    }

    [Fact]
    public void AnotherMpvProcessResetsTheTotals()
    {
        Add(5, 9, position: 5);
        AssertDropped(9, 9);

        Add(10, 20, position: 10);
        Add(25, 2, position: null, pid: 900);
        Add(30, 12, position: 30, pid: 900);
        AssertDropped(12, 12);
    }

    [Fact]
    public void ACounterThatWentDownStartedOver()
    {
        Add(5, 9, position: 100, delayed: 1);
        Add(10, 2, position: 105, delayed: 3);

        var line = counters.TakeLine();
        Assert.Equal(new FrameCount(11, 11), line.Dropped);
        Assert.Equal(new FrameCount(3, 3), line.Delayed);
    }

    [Fact]
    public void AMissingCounterIsCaughtUpByTheNextReading()
    {
        Add(5, 9, position: 5);
        Add(10, null, position: 10, pid: null);
        AssertDropped(9, 9);

        Add(15, 12, position: 15);
        AssertDropped(12, 3);
    }

    [Fact]
    public void ACounterMissingRightAfterALoopIsCountedOnce()
    {
        Add(10, 9, position: 10);
        Add(15, null, position: 3);
        Add(20, 11, position: 8);
        AssertDropped(20, 20);
    }

    [Fact]
    public void ALoopWhileThePositionIsMissingIsCountedOnce()
    {
        Add(10, 9, position: 10);
        Add(15, 10, position: null);
        Add(20, 12, position: 8);
        AssertDropped(21, 21);
    }

    [Fact]
    public void ACounterNotReadSinceThePreviousLineIsUnknown()
    {
        Assert.Null(counters.TakeLine().Dropped);

        Add(5, 9, position: 5);
        AssertDropped(9, 9);
        Add(10, null, position: 10);

        Assert.Null(counters.TakeLine().Dropped);
    }
}

public class VcgencmdParsingTests
{
    [Theory]
    [InlineData("frequency(48)=1500345728\n", 1500.345728)]
    [InlineData("frequency(0)=600000000", 600.0)]
    [InlineData("error=1 error_msg=\"Command not registered\"", null)]
    [InlineData("frequency(48)=", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheArmClock(string? output, double? mhz)
    {
        Assert.Equal(mhz, ParseClockMhz(output));
    }

    [Theory]
    [InlineData("throttled=0x50000\n", "0x50000")]
    [InlineData("throttled=0x0", "0x0")]
    [InlineData("throttled=0x", null)]
    [InlineData("VCHI initialization failed", null)]
    [InlineData(null, null)]
    public void TheThrottledBits(string? output, string? expected)
    {
        Assert.Equal(expected, ParseThrottled(output));
    }
}

public class DiagnosticsValidatorTests
{
    [Theory]
    [InlineData(9.9)]
    [InlineData(86401)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AnImpossibleIntervalIsRefused(double seconds)
    {
        var result = new PlayerOptionsValidator().Validate(null, new PlayerOptions { DiagnosticsIntervalSeconds = seconds });

        Assert.True(result.Failed);
        Assert.Contains("DiagnosticsIntervalSeconds", result.FailureMessage);
    }

    [Fact]
    public void ZeroIsAccepted()
    {
        Assert.True(new PlayerOptionsValidator().Validate(null, new PlayerOptions { DiagnosticsIntervalSeconds = 0 }).Succeeded);
    }
}

/// <summary>Whole lines, from a fake sysfs tree, a fake vcgencmd and a fake mpv socket.</summary>
public class DiagnosticsReporterTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("diag-").FullName;

    private string LogPath => Path.Combine(folder, "events.log");

    private string SysRoot => Path.Combine(folder, "sys");

    private string SocketPath => Path.Combine(folder, "mpv.sock");

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private void Sysfs(string relativePath, string value)
    {
        var path = Path.Combine(SysRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value + "\n");
    }

    private void SysfsWithoutFan()
    {
        Sysfs("class/thermal/thermal_zone0/temp", "48686");
        Sysfs("devices/system/cpu/cpu0/cpufreq/scaling_cur_freq", "600000");
        Sysfs("devices/system/cpu/cpu0/cpufreq/scaling_max_freq", "1200000");
        Sysfs("class/thermal/cooling_device0/type", "cpufreq-cpu0");
    }

    [UnsupportedOSPlatform("windows")]
    private string Script(string body)
    {
        var path = Path.Combine(folder, "vcgencmd");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private DiagnosticsReporter Reporter(string? vcgencmd = null, string? logPath = null, double interval = 300, EventLog? log = null)
    {
        // 10 s: a test that waits out more than one mpv timeout would clearly show.
        var options = new PlayerOptions { SocketPath = SocketPath, ReplyTimeoutSeconds = 10, DiagnosticsIntervalSeconds = interval };
        log ??= new EventLog(NullLogger.Instance, logPath ?? LogPath, 4096, null, "boot");
        return new DiagnosticsReporter(NullLogger.Instance, options, log, SysRoot, vcgencmd ?? Path.Combine(folder, "missing"));
    }

    [Theory]
    [InlineData("0", "off")]
    [InlineData("1", "on")]
    public void TheFanIsTheGpioFanCoolingDevice(string state, string expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // links need extra rights there
        }

        SysfsWithoutFan();

        // A link to a folder, as in the real /sys/class/thermal.
        Sysfs("devices/fan/type", "gpio-fan");
        Sysfs("devices/fan/cur_state", state);
        Directory.CreateSymbolicLink(Path.Combine(SysRoot, "class/thermal/cooling_device1"), Path.Combine(SysRoot, "devices/fan"));

        Assert.Equal(expected, ReadFan(SysRoot));
    }

    [Fact]
    public void NoFanIsNoneAndNoSysfsIsUnknown()
    {
        Assert.Null(ReadFan(SysRoot));

        SysfsWithoutFan();

        Assert.Equal("none", ReadFan(SysRoot));
    }

    [Fact]
    public async Task WithoutMpvOrVcgencmdTheLineHasTheKernelsValues()
    {
        SysfsWithoutFan();
        using var reporter = Reporter();

        await reporter.WriteLineAsync(CancellationToken.None);

        Assert.EndsWith("s playback mpv=not-answering cpu=48.7C arm=600MHz max=1200MHz throttled=? fan=none\n", File.ReadAllText(LogPath));
    }

    [Fact]
    public async Task EventsAndPlaybackLinesShareOneFile()
    {
        using var log = new EventLog(NullLogger.Instance, LogPath, 4096, null, "boot");
        using var reporter = Reporter(log: log);

        log.Write("mpv-started", "pid=812");
        await reporter.WriteLineAsync(CancellationToken.None);
        log.Write("mpv-exited");

        Assert.Collection(
            File.ReadAllLines(LogPath),
            line => Assert.EndsWith(" mpv-started pid=812", line),
            line => Assert.Contains(" playback mpv=not-answering ", line),
            line => Assert.EndsWith(" mpv-exited", line));
    }

    [Fact]
    public async Task AVcgencmdThatHangsIsKilled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // no shell scripts there
        }

        using var reporter = Reporter(Script("exec sleep 60"));

        // The limit is 2 s; well below the 60 s it would take.
        Assert.Null(await reporter.RunVcgencmdAsync(CancellationToken.None, "get_throttled").WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task AnAnsweringMpvGivesAFullLine()
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // no shell scripts there
        }

        SysfsWithoutFan();
        var vcgencmd = Script("""case "$1" in measure_clock) echo "frequency(48)=1200126080";; *) echo "throttled=0x50000";; esac""");
        using var mpv = new FakeMpv(SocketPath);
        using var reporter = Reporter(vcgencmd);

        await reporter.WriteLineAsync(CancellationToken.None);
        mpv.Properties["frame-drop-count"] = "15";
        await reporter.PollAsync(CancellationToken.None);
        Assert.Single(File.ReadAllLines(LogPath));   // a poll writes nothing
        mpv.Properties["frame-drop-count"] = "17";
        await reporter.WriteLineAsync(CancellationToken.None);

        // display-fps is not among the fake's properties, so mpv answers "property unavailable".
        const string start = "s playback decode=hardware hwdec=v4l2m2m-copy codec=hevc size=1920x1080 fps=60 display=? ";
        const string end = " decoder-dropped=1(+{0}) delayed=4(+{1}) cpu=48.7C arm=1200MHz max=1200MHz throttled=0x50000 fan=none";
        var lines = File.ReadAllLines(LogPath);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith(start + "dropped=12(+12)" + string.Format(end, 1, 4), lines[0]);
        Assert.EndsWith(start + "dropped=17(+5)" + string.Format(end, 0, 0), lines[1]);
    }

    [Fact]
    public async Task AStuckMpvCostsOneTimeoutOnly()
    {
        // Listens but never accepts or answers.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(SocketPath));
        socket.Listen();
        using var reporter = Reporter();

        // One 10 s timeout, not one for each of the eleven properties.
        await reporter.WriteLineAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(19));

        Assert.Contains(" playback mpv=not-answering ", File.ReadAllText(LogPath));
    }

    [Fact]
    public async Task StopsPromptlyAndEndsAtOnceWhenOff()
    {
        using var on = Reporter();
        await on.StartAsync(CancellationToken.None);
        await on.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(on.ExecuteTask!.IsCompleted);

        using var noFile = Reporter(logPath: "");
        await noFile.StartAsync(CancellationToken.None);
        await noFile.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        using var noInterval = Reporter(interval: 0);
        await noInterval.StartAsync(CancellationToken.None);
        await noInterval.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(LogPath));
    }

    /// <summary>Answers get_property on a unix socket the way mpv does, one connection per question.</summary>
    private sealed class FakeMpv : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        /// <summary>Property name to its value as JSON.</summary>
        public Dictionary<string, string> Properties { get; } = new()
        {
            ["pid"] = "812",
            ["time-pos"] = "1000.5",
            ["hwdec-current"] = "\"v4l2m2m-copy\"",
            ["video-format"] = "\"hevc\"",
            ["video-params/w"] = "1920",
            ["video-params/h"] = "1080",
            ["container-fps"] = "60.0",
            ["frame-drop-count"] = "12",
            ["decoder-frame-drop-count"] = "1",
            ["vo-delayed-frame-count"] = "4",
        };

        public FakeMpv(string path)
        {
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen();
            _ = AnswerAsync();
        }

        private async Task AnswerAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptAsync();
                    using var stream = new NetworkStream(client);
                    using var reader = new StreamReader(stream);
                    using var request = JsonDocument.Parse((await reader.ReadLineAsync())!);
                    var id = request.RootElement.GetProperty("request_id").GetInt32();
                    var name = request.RootElement.GetProperty("command")[1].GetString()!;
                    var answer = Properties.TryGetValue(name, out var value)
                        ? $$"""{"data":{{value}},"request_id":{{id}},"error":"success"}"""
                        : $$"""{"request_id":{{id}},"error":"property unavailable"}""";
                    using var writer = new StreamWriter(stream);
                    await writer.WriteAsync("{\"event\":\"idle\"}\n" + answer + "\n");
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
