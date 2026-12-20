using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace VideoLoop.Host;

/// <summary>
/// A tiny log of player events (host start, every mpv start, every stop or failure and the restart that follows)
/// that survives power cuts. The system journal is kept in RAM (the read-only overlay keeps / in RAM anyway; see
/// deploy/journald-videoloop.conf), so after the power is pulled it is gone; this file sits on the boot partition,
/// which stays writable and can be read on any PC, so "did the player keep crashing last night?" can still be
/// answered.
///
/// One line per event:
///   2026-12-20T18:04:11Z boot=3f2c9a1e up=37s mpv-started pid=812
/// The date comes from the Pi's clock, which may be wrong without network (the Pi 4 has no battery-backed clock,
/// so it can even say 1970). The boot ID (first 8 characters of /proc/sys/kernel/random/boot_id) and the seconds
/// since power-on are always right, so lines can be grouped per boot and ordered within one.
///
/// Size: when a line would take the file past <see cref="PlayerOptions.EventsLogMaxBytes"/> (256 KB by default),
/// the file becomes events.log.1 (replacing the previous one) and a new events.log is started, so the two together
/// never use more than about twice the limit on the boot partition.
///
/// Permissions: the host runs as the unprivileged videoloop user, which cannot write to the FAT boot partition, so
/// on the Pi systemd opens events.log and events.log.1 as root and passes them in (OpenFile= in
/// deploy/videoloop.service). With those, rotation copies events.log into events.log.1 and empties events.log
/// instead of renaming (renaming needs write access to the folder). Without them (running by hand, a path of your
/// own, or an older systemd) the file is opened by path and rotated by renaming.
///
/// Writing must never get in the way of playing: every failure is logged once as a warning and otherwise ignored.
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
        : this(log, options.Value.EventsLogPath, options.Value.EventsLogMaxBytes, PassedFiles(options.Value.EventsLogPath, log), ReadBootId())
    {
    }

    /// <summary>
    /// For tests and the constructor above. <paramref name="passed"/> are the two open files (events.log,
    /// events.log.1) when systemd handed them over; null to open <paramref name="path"/> by name.
    /// </summary>
    internal EventLog(ILogger log, string path, long maxBytes, (FileStream Current, FileStream Old)? passed, string bootId)
    {
        _log = log;
        _path = path;
        _maxBytes = maxBytes;
        _bootId = bootId;
        _current = passed?.Current;
        _old = passed?.Old;
    }

    /// <summary>False when <see cref="PlayerOptions.EventsLogPath"/> is empty: the event log is switched off.</summary>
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
                    _log.LogWarning("Could not write the event log {Path}: {Message}. Playback is not affected; further failures are not logged.", _path, e.Message);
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
    /// Writes through the files systemd opened. Rotation cannot rename (no write access to the folder), so it
    /// copies events.log over events.log.1 and empties events.log; the copy is flushed to the card before
    /// events.log is emptied, so a power cut in between leaves the events in both files rather than in neither.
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
    /// The two files systemd opened for this service (OpenFile= in videoloop.service), when it did and they are
    /// the configured path and its .1. systemd describes them in environment variables: LISTEN_PID (they are for
    /// this process only), LISTEN_FDS (how many, starting at descriptor 3) and LISTEN_FDNAMES (their names, in
    /// order, separated by colons). Null when they are missing, for another process, or for another path.
    /// </summary>
    private static (FileStream, FileStream)? PassedFiles(string path, ILogger log)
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
        var currentIndex = Array.IndexOf(names, CurrentFdName);
        var oldIndex = Array.IndexOf(names, OldFdName);
        if (currentIndex < 0 || oldIndex < 0)
        {
            log.LogInformation("Event log: systemd did not open {Path} for the player (missing file, or no OpenFile= in the service); writing it directly.", path);
            return null;
        }

        var currentFd = FirstPassedFd + currentIndex;
        var oldFd = FirstPassedFd + oldIndex;

        // The service file names fixed paths; use its files only for the path configured here, so pointing
        // EventsLogPath somewhere else really writes there. /proc/self/fd/N links to the file behind descriptor N.
        if (!SamePath(currentFd, path) || !SamePath(oldFd, OldPath(path)))
        {
            log.LogInformation("Event log: the files systemd opened are not {Path}; writing it directly.", path);
            return null;
        }

        // Descriptors passed by systemd are inherited by every program started from here, mpv included. mpv has no
        // business with them, so mark them close-on-exec: they then stay open in the host only.
        CloseOnExec(currentFd);
        CloseOnExec(oldFd);

        // bufferSize 0: no buffering in .NET, each line goes straight to the file and is then flushed to the card.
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
