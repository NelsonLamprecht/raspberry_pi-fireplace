using Microsoft.Extensions.Logging.Abstractions;
using VideoLoop.Host;
using Xunit;

namespace VideoLoop.Host.Tests;

public class RestartDelayTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(1000, 60)]
    public void DoublesFromTheFirstDelayUpToTheMaximum(int failures, double expected)
    {
        // The defaults: 1 s first, 60 s at most.
        Assert.Equal(expected, MpvSupervisor.RestartDelay(1, 60, failures));
    }
}

public class PlayerOptionsValidatorTests
{
    [Fact]
    public void TheDefaultsAreValid()
    {
        Assert.True(new PlayerOptionsValidator().Validate(null, new PlayerOptions()).Succeeded);
    }

    [Fact]
    public void ATinyEventLogLimitIsRefused()
    {
        var result = new PlayerOptionsValidator().Validate(null, new PlayerOptions { EventsLogMaxBytes = 100 });

        Assert.True(result.Failed);
        Assert.Contains("EventsLogMaxBytes", result.FailureMessage);
    }
}

public class EventLogTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("events-").FullName;

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void ALineHasTheUtcTimeBootIdUptimeEventAndDetails()
    {
        var line = EventLog.FormatLine(new DateTimeOffset(2026, 12, 20, 18, 4, 11, TimeSpan.FromHours(-6)), "3f2c9a1e", 37, "mpv-started", "pid=812");

        Assert.Equal("2026-12-21T00:04:11Z boot=3f2c9a1e up=37s mpv-started pid=812\n", line);
    }

    [Fact]
    public void LineBreaksInTheDetailsCannotSplitALine()
    {
        var line = EventLog.FormatLine(DateTimeOffset.UnixEpoch, "x", 0, "player-stopped", "reason=a\nb");

        Assert.Equal("1970-01-01T00:00:00Z boot=x up=0s player-stopped reason=a b\n", line);
    }

    [Fact]
    public void ByPathTheFullFileIsRenamedToDotOne()
    {
        var path = Path.Combine(folder, "events.log");
        using var log = new EventLog(NullLogger.Instance, path, 4096, null, "boot");

        // About 60 bytes a line: 100 lines go past 4 KB at least once.
        for (var i = 0; i < 100; i++)
        {
            log.Write("mpv-started", $"pid={i}");
        }

        Assert.True(new FileInfo(path).Length <= 4096);
        Assert.True(File.Exists(EventLog.OldPath(path)));
        Assert.True(new FileInfo(EventLog.OldPath(path)).Length <= 4096);
        Assert.EndsWith("pid=99\n", File.ReadAllText(path));
    }

    [Fact]
    public void WithPassedFilesRotationCopiesAndEmptiesInsteadOfRenaming()
    {
        var path = Path.Combine(folder, "events.log");
        var oldPath = EventLog.OldPath(path);
        File.WriteAllText(oldPath, "stale\n");

        // Stand-ins for the two descriptors systemd opens (OpenFile= in videoloop.service).
        var current = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
        var old = new FileStream(oldPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
        using (var log = new EventLog(NullLogger.Instance, path, 4096, (current, old), "boot"))
        {
            for (var i = 0; i < 100; i++)
            {
                log.Write("mpv-started", $"pid={i}");
            }
        }

        var currentText = File.ReadAllText(path);
        var oldText = File.ReadAllText(oldPath);
        Assert.True(currentText.Length <= 4096);
        Assert.EndsWith("pid=99\n", currentText);

        // The previous events.log.1 was replaced by a full copy of events.log, not appended to.
        Assert.DoesNotContain("stale", oldText);
        Assert.All(oldText.TrimEnd('\n').Split('\n'), l => Assert.Contains(" mpv-started pid=", l));

        // The rotated file holds what filled events.log: close to the limit, not just a line or two.
        Assert.True(oldText.Length > 4096 / 2);
    }

    [Fact]
    public void AnEmptyPathSwitchesTheLogOff()
    {
        using var log = new EventLog(NullLogger.Instance, "", 4096, null, "boot");

        log.Write("mpv-started");

        Assert.False(log.Enabled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public void AFailureToWriteIsIgnored()
    {
        // A folder that does not exist: opening the file fails, and Write must not throw.
        var path = Path.Combine(folder, "missing", "events.log");
        using var log = new EventLog(NullLogger.Instance, path, 4096, null, "boot");

        log.Write("mpv-started");

        Assert.False(File.Exists(path));
    }
}
