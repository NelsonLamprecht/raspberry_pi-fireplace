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
/// The video's SHA-256 needs the whole file read (often ~1 GB) from the SD card that mpv also loads from, so it is
/// worked out in the background a minute after the start; playback never waits for it.
/// </summary>
internal sealed class StartupReport : BackgroundService
{
    /// <summary>The image manifest that deploy/build-image.sh writes; its "commit:" line names the image's source.</summary>
    private const string ImageManifestPath = "/opt/videoloop/image-manifest.txt";

    /// <summary>1 MiB reads: few calls for the hash, small enough not to starve mpv reading the same card.</summary>
    private const int ReadBufferBytes = 1024 * 1024;

    /// <summary>Leaves the SD card to mpv at the start; by then the video is normally playing.</summary>
    private static readonly TimeSpan HashDelay = TimeSpan.FromSeconds(60);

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

        try
        {
            // Let the video start first; the hash is information, not a precondition.
            await Task.Delay(HashDelay, stop);
            var size = new FileInfo(_o.VideoPath).Length;
            var sha = await Task.Run(() => Sha256Async(_o.VideoPath, stop), stop);
            _log.LogInformation("Video {Path}: {Size} bytes, SHA-256 {Sha256}.", _o.VideoPath, size, sha);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down before the hash was finished (or started): nothing to report.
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
