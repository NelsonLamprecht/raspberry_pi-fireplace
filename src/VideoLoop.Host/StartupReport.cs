using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Writes one record per start to the log (journalctl -u videoloop): which build of the host is running, which
/// image it came in, the settings in effect, and the video's size and SHA-256. Together with the card's
/// /opt/videoloop/provenance.json and image-manifest.txt this ties a running player to exactly what it plays.
///
/// The version and settings are logged at once. The video's SHA-256 means reading the whole file (often close to
/// 1 GB, about 10 to 20 seconds from an SD card), so it is worked out in the background and
/// logged when done; playback never waits for it. Reading wears an SD card no more than playing does, and nothing
/// is written.
/// </summary>
internal sealed class StartupReport : BackgroundService
{
    /// <summary>The image manifest that deploy/build-image.sh writes; its "commit:" line names the image's source.</summary>
    private const string ImageManifestPath = "/opt/videoloop/image-manifest.txt";

    /// <summary>
    /// Read the video 1 MiB at a time: large enough that the hash costs little per call, small enough to stay
    /// out of the way of mpv reading the same card.
    /// </summary>
    private const int ReadBufferBytes = 1024 * 1024;

    private readonly ILogger<StartupReport> _log;
    private readonly PlayerOptions _o;

    public StartupReport(ILogger<StartupReport> log, IOptions<PlayerOptions> options)
    {
        _log = log;
        _o = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        _log.LogInformation("Video Loop host {Version} starting. Image: {ImageCommit}.", HostVersion(), ImageCommit());

        // The options hold no secrets (paths, volume, timings), so they are logged in full.
        _log.LogInformation("Player settings: {Settings}", JsonSerializer.Serialize(_o));

        if (!File.Exists(_o.VideoPath))
        {
            // The supervisor reports this too, on every attempt; here it is only part of the start record.
            _log.LogWarning("Video {Path}: not found.", _o.VideoPath);
            return;
        }

        // Let the supervisor start mpv first; the hash is information, not a precondition.
        await Task.Yield();
        try
        {
            var size = new FileInfo(_o.VideoPath).Length;
            var sha = await Task.Run(() => Sha256Async(_o.VideoPath, stop), stop);
            _log.LogInformation("Video {Path}: {Size} bytes, SHA-256 {Sha256}.", _o.VideoPath, size, sha);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down before the hash finished: nothing to report.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Video {Path}: could not be read to work out its SHA-256: {Message}", _o.VideoPath, e.Message);
        }
    }

    /// <summary>The host's version and commit ("0.1.0+&lt;commit&gt;", stamped by Directory.Build.props).</summary>
    internal static string HostVersion()
    {
        return typeof(StartupReport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    }

    /// <summary>The "commit: ..." value from the image manifest, or a note saying why there is none.</summary>
    private static string ImageCommit()
    {
        try
        {
            var line = File.ReadLines(ImageManifestPath).FirstOrDefault(l => l.StartsWith("commit:", StringComparison.Ordinal));
            return line is null ? $"no commit line in {ImageManifestPath}" : "built from commit " + line["commit:".Length..].Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Normal when running by hand on a PC, or on a Pi set up with install.sh rather than the image.
            return $"no {ImageManifestPath}";
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken stop)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ReadBufferBytes, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, stop));
    }
}
