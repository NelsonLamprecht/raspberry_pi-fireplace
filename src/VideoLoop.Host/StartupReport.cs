using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Writes one record per start to the log (journalctl -u videoloop): which build of the host is running, which
/// image it came in, the settings in effect, and the video's size. Together with the card's
/// /opt/videoloop/provenance.json (which has the video's SHA-256) and image-manifest.txt this ties a running player
/// to exactly what it plays.
/// </summary>
internal sealed class StartupReport : BackgroundService
{
    /// <summary>The image manifest that deploy/build-image.sh writes; its "commit:" line names the image's source.</summary>
    private const string ImageManifestPath = "/opt/videoloop/image-manifest.txt";

    private readonly ILogger<StartupReport> _log;
    private readonly PlayerOptions _o;

    public StartupReport(ILogger<StartupReport> log, IOptions<PlayerOptions> options)
    {
        _log = log;
        _o = options.Value;
    }

    protected override Task ExecuteAsync(CancellationToken stop)
    {
        _log.LogInformation("Video Loop host {Version} starting. Image: {ImageCommit}.", HostVersion(), ImageCommit());

        // The options hold no secrets (paths, volume, timings), so they are logged in full.
        _log.LogInformation("Player settings: {Settings}", JsonSerializer.Serialize(_o));

        if (!File.Exists(_o.VideoPath))
        {
            // The supervisor reports this too, on every attempt; here it is only part of the start record.
            _log.LogWarning("Video {Path}: not found.", _o.VideoPath);
            return Task.CompletedTask;
        }

        try
        {
            _log.LogInformation("Video {Path}: {Size} bytes.", _o.VideoPath, new FileInfo(_o.VideoPath).Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only information: an exception here would stop the host, and the video with it.
            _log.LogWarning("Video {Path}: could not read its size: {Message}", _o.VideoPath, e.Message);
        }

        return Task.CompletedTask;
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
}
