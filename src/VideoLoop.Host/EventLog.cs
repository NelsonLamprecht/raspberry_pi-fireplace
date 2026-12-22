using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace VideoLoop.Host;

/// <summary>
/// A tiny log of player events (host start, mpv starts, stops, failures, restarts) that survives power cuts. The
/// journal is in RAM (see deploy/journald-videoloop.conf); this file sits on the writable boot partition, readable
/// on any PC.
///
/// One line per event:
///   2026-12-20T18:04:11Z boot=3f2c9a1e up=37s mpv-started pid=812
/// The date may be wrong without network (no battery-backed clock on the Pi 4); the boot ID and seconds since
/// power-on are always right, so lines can be grouped per boot and ordered within one.
///
/// Size: past <see cref="PlayerOptions.EventsLogMaxBytes"/> the file rotates to events.log.1, so both together
/// stay under about twice the limit.
///
/// Permissions: the unprivileged videoloop user cannot write the FAT boot partition, so systemd opens both files as
/// root and passes them in (OpenFile= in deploy/videoloop.service). Then rotation copies and truncates, since
/// renaming needs folder write access. Without passed files (by hand, other path) it opens by path and renames.
///
/// Writing never gets in the way of playing: the first failure is logged as a warning, the rest ignored.
///
/// <see cref="DiagnosticsReporter"/> writes diagnostics.log through a second instance, with its own pair of files.
/// </summary>
internal sealed class EventLog : IDisposable
{
    /// <summary>The names videoloop.service gives the two files in its OpenFile= lines.</summary>
    public const string CurrentFdName = "videoloop-events";

    public const string OldFdName = "videoloop-events-old";

    /// <summary>systemd passes descriptors starting at 3, right after stdin (0), stdout (1) and stderr (2).</summary>
    private const int FirstPassedFd = 3;

    /// <summary>A boot ID is a UUID; its first 8 hex digits are plenty to tell the boots in one file apart.</summary>
    private const int BootIdChars = 8;

    private readonly ILogger _log;

    /// <summary>What the host's own log messages call this file, for example "event log".</summary>
    private readonly string _name;

    private readonly string _path;
    private readonly long _maxBytes;
    private readonly string _bootId;
    private readonly object _gate = new();

    /// <summary>events.log and events.log.1 as handed over by systemd, or null to open by path.</summary>
    private readonly FileStream? _current;

    private readonly FileStream? _old;

    /// <summary>True after the first failure was logged, so a broken card does not flood the journal.</summary>
    private bool _warned;

    public EventLog(ILogger<EventLog> log, IOptions<PlayerOptions> options)
        : this(log, options.Value.EventsLogPath, options.Value.EventsLogMaxBytes, "event log", CurrentFdName, OldFdName)
    {
    }

    /// <summary>
    /// A log at <paramref name="path"/> that uses the two files systemd opened under the given names, if it did.
    /// </summary>
    internal EventLog(ILogger log, string path, long maxBytes, string name, string currentFdName, string oldFdName)
        : this(log, path, maxBytes, PassedFiles(path, log, name, currentFdName, oldFdName), ReadBootId(), name)
    {
    }

    /// <summary>
    /// For tests and the constructors above. <paramref name="passed"/> are the two open files (events.log,
    /// events.log.1) when systemd handed them over; null to open <paramref name="path"/> by name.
    /// </summary>
    internal EventLog(ILogger log, string path, long maxBytes, (FileStream Current, FileStream Old)? passed, string bootId, string name = "event log")
    {
        _log = log;
        _path = path;
        _maxBytes = maxBytes;
        _bootId = bootId;
        _name = name;
        _current = passed?.Current;
        _old = passed?.Old;
    }

    /// <summary>False when the path is empty: the log is switched off.</summary>
    public bool Enabled => _path.Length > 0;

    /// <summary>The path of the rotated file: events.log.1 next to events.log.</summary>
    public static string OldPath(string path)
    {
        return path + ".1";
    }

    /// <summary>Appends one event line. Never throws.</summary>
    public void Write(string evt, string details = "")
    {
        if (!Enabled)
        {
            return;
        }

        // TickCount64 is milliseconds since boot.
        var line = FormatLine(DateTimeOffset.UtcNow, _bootId, Environment.TickCount64 / 1000, evt, details);
        var bytes = Encoding.UTF8.GetBytes(line);
        lock (_gate)
        {
            try
            {
                if (_current is not null && _old is not null)
                {
                    WritePassed(bytes, _current, _old);
                }
                else
                {
                    WriteByPath(bytes);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (!_warned)
                {
                    _warned = true;
                    _log.LogWarning("Could not write the {Name} {Path}: {Message}. Playback is not affected; further failures are not logged.", _name, _path, e.Message);
                }
            }
        }
    }

    /// <summary>One line of the file, ending in a newline. Line breaks in the details are flattened to spaces.</summary>
    internal static string FormatLine(DateTimeOffset utc, string bootId, long uptimeSeconds, string evt, string details)
    {
        var text = details.Replace('\r', ' ').Replace('\n', ' ');
        var stamp = utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var line = $"{stamp} boot={bootId} up={uptimeSeconds.ToString(CultureInfo.InvariantCulture)}s {evt}";
        return text.Length == 0 ? line + "\n" : $"{line} {text}\n";
    }

    /// <summary>
    /// Writes through the files systemd opened. Rotation copies events.log over events.log.1, flushes it to the
    /// card, then empties events.log, so a power cut in between leaves the events in both files, never neither.
    /// </summary>
    private void WritePassed(byte[] bytes, FileStream current, FileStream old)
    {
        if (current.Length > 0 && current.Length + bytes.Length > _maxBytes)
        {
            old.SetLength(0);
            old.Position = 0;
            current.Position = 0;
            current.CopyTo(old);
            old.Flush(flushToDisk: true);
            current.SetLength(0);
        }

        current.Seek(0, SeekOrigin.End);
        current.Write(bytes);
        current.Flush(flushToDisk: true);
    }

    /// <summary>Opens the file by its path, renames it to events.log.1 when it is full, and appends.</summary>
    private void WriteByPath(byte[] bytes)
    {
        var info = new FileInfo(_path);
        if (info.Exists && info.Length > 0 && info.Length + bytes.Length > _maxBytes)
        {
            File.Move(_path, OldPath(_path), overwrite: true);
        }

        using var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    /// <summary>The first characters of this boot's ID, or "unknown" off Linux.</summary>
    private static string ReadBootId()
    {
        try
        {
            var id = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim().Replace("-", "");
            return id.Length >= BootIdChars ? id[..BootIdChars] : "unknown";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "unknown";
        }
    }

    /// <summary>
    /// The two files systemd opened (OpenFile= in videoloop.service), if they are the configured path and its .1.
    /// systemd's sd_listen_fds protocol: LISTEN_PID (meant for this process), LISTEN_FDS (count, from fd 3) and
    /// LISTEN_FDNAMES (colon-separated names in fd order). Null when missing, for another process, or another path.
    /// </summary>
    private static (FileStream, FileStream)? PassedFiles(string path, ILogger log, string name, string currentFdName, string oldFdName)
    {
        if (path.Length == 0 || !OperatingSystem.IsLinux())
        {
            return null;
        }

        if (Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
        {
            return null;
        }

        var names = (Environment.GetEnvironmentVariable("LISTEN_FDNAMES") ?? "").Split(':');
        var currentIndex = Array.IndexOf(names, currentFdName);
        var oldIndex = Array.IndexOf(names, oldFdName);
        if (currentIndex < 0 || oldIndex < 0)
        {
            log.LogInformation("systemd did not open the {Name} {Path} for the player (missing file, or no OpenFile= in the service); writing it directly.", name, path);
            return null;
        }

        var currentFd = FirstPassedFd + currentIndex;
        var oldFd = FirstPassedFd + oldIndex;

        // The service file names fixed paths; use its files only for the path configured here, so pointing
        // the path setting somewhere else really writes there. /proc/self/fd/N links to the file behind descriptor N.
        if (!SamePath(currentFd, path) || !SamePath(oldFd, OldPath(path)))
        {
            log.LogInformation("The files systemd opened are not the {Name} {Path}; writing it directly.", name, path);
            return null;
        }

        // Close-on-exec so mpv (and anything else started from here) does not inherit them.
        CloseOnExec(currentFd);
        CloseOnExec(oldFd);

        // bufferSize 0: no .NET buffering; each line goes straight to the file and is flushed to the card.
        var current = new FileStream(new SafeFileHandle(currentFd, ownsHandle: true), FileAccess.ReadWrite, bufferSize: 0);
        var old = new FileStream(new SafeFileHandle(oldFd, ownsHandle: true), FileAccess.ReadWrite, bufferSize: 0);
        return (current, old);
    }

    /// <summary>fcntl(2) command "set descriptor flags" and its one flag, close-on-exec, from Linux's fcntl.h.</summary>
    private const int FSetFd = 2;

    private const int FdCloexec = 1;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(int fd, int command, int argument);

    /// <summary>Sets close-on-exec on a descriptor. A failure only means mpv inherits it, which does no harm.</summary>
    private static void CloseOnExec(int fd)
    {
        try
        {
            Fcntl(fd, FSetFd, FdCloexec);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No libc by that name (not Linux): nothing to do.
        }
    }

    private static bool SamePath(int fd, string path)
    {
        try
        {
            var target = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
            return target is not null && Path.GetFullPath(target) == Path.GetFullPath(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _current?.Dispose();
        _old?.Dispose();
    }
}
