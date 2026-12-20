using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VideoLoop.Imager;

/// <summary>The video that goes on the cards, identified by content rather than only by name.</summary>
/// <param name="Path">Full path on this PC (used to copy it; only the file name goes into provenance).</param>
/// <param name="FileName">The file name, for example "video.mkv".</param>
/// <param name="SizeBytes">Size in bytes.</param>
/// <param name="Sha256">SHA-256 of the file, lowercase hex.</param>
public sealed record VideoFile(string Path, string FileName, long SizeBytes, string Sha256)
{
    /// <summary>Reads the file's size and SHA-256.</summary>
    public static async Task<VideoFile> ReadAsync(string path, CancellationToken cancel)
    {
        Report.Message($"Checking the SHA-256 of the video {System.IO.Path.GetFileName(path)}...");
        await using var stream = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
        return new VideoFile(path, System.IO.Path.GetFileName(path), new FileInfo(path).Length, sha);
    }
}

/// <summary>
/// The record of how one card was written, so any card can be traced to the exact imager build, image, video and
/// settings that made it. The same JSON is written twice:
///   - videoloop/provenance.json on the card's boot partition (firstboot.sh copies it to
///     /opt/videoloop/provenance.json before the read-only overlay is switched on), and
///   - out/cards/&lt;UTC time&gt;-&lt;hostname&gt;.json in the repository on this PC (out/ is ignored by git).
/// Secrets never go in: the Wi-Fi password (and the key derived from it), the login password (and its hash) and the
/// SSH keys are only recorded as "set" or "not set". Paths on this PC are left out too (the cache folder, the SSH
/// key file paths, the folders the video and a local image are in), because they often contain the user's name.
/// </summary>
public static class Provenance
{
    /// <summary>Identifies the layout of this JSON, so a later version can change it and still be told apart.</summary>
    public const string Format = "videoloop-card-provenance/1";

    /// <summary>The value recorded for a secret that was given.</summary>
    public const string Set = "set";

    /// <summary>The value recorded for a secret that was not given.</summary>
    public const string NotSet = "not set";

    /// <summary>Settings that are paths on this PC and say nothing about the card; left out of the record.</summary>
    private static readonly string[] LocalOnlySettings = [nameof(ImagerSettings.CacheFolder), nameof(ImagerSettings.SshPublicKeyFiles)];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>What was checked while the card was written.</summary>
    /// <param name="ImageMatchedPublishedSha256">
    /// True when the decompressed image matched the SHA-256 in the image's manifest; null when there was none.
    /// </param>
    /// <param name="CardReadBackMatched">True when the card was read back and matched; false when that check was switched off.</param>
    /// <param name="BootPartitionAddedBytes">How much the boot partition was enlarged by to fit the video.</param>
    public sealed record WriteChecks(bool? ImageMatchedPublishedSha256, bool CardReadBackMatched, long BootPartitionAddedBytes);

    /// <summary>
    /// The imager's version and the commit it was built from, read from the informational version that
    /// Directory.Build.props stamps ("0.1.0+&lt;commit&gt;"). The commit is "unknown" for a build without git.
    /// </summary>
    public static (string Version, string Commit, string Informational) ImagerVersion()
    {
        var informational = typeof(Provenance).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var plus = informational.IndexOf('+');
        return plus < 0
            ? (informational, "unknown", informational)
            : (informational[..plus], informational[(plus + 1)..], informational);
    }

    /// <summary>Builds the provenance JSON for one card.</summary>
    public static JsonObject Build(
        DateTimeOffset writtenUtc,
        ImagerSettings settings,
        CardAnswers answers,
        OsImageInfo image,
        VideoFile video,
        WriteChecks checks)
    {
        var (version, commit, informational) = ImagerVersion();
        return new JsonObject
        {
            ["format"] = Format,
            ["writtenUtc"] = writtenUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["hostname"] = answers.Hostname,
            ["imager"] = new JsonObject
            {
                ["version"] = version,
                ["commit"] = commit,
                ["informationalVersion"] = informational,
            },
            ["image"] = new JsonObject
            {
                ["name"] = image.Name,
                ["fileName"] = Path.GetFileName(image.CompressedPath),
                ["releaseTag"] = image.ReleaseTag,
                ["releaseDate"] = image.ReleaseDate,
                ["downloadUrl"] = image.DownloadUrl,
                ["sha256"] = image.CompressedSha256,
                ["uncompressedSha256"] = image.ExtractSha256,
                ["uncompressedSizeBytes"] = image.ExtractSize == 0 ? null : image.ExtractSize,
                ["buildCommit"] = image.ImageCommit,
            },
            ["video"] = new JsonObject
            {
                ["fileName"] = video.FileName,
                ["sizeBytes"] = video.SizeBytes,
                ["sha256"] = video.Sha256,
            },
            ["checks"] = new JsonObject
            {
                ["imageSha256Checked"] = image.Sha256Verified,
                ["unverifiedImageAllowed"] = settings.AllowUnverifiedImage,
                ["imageMatchedPublishedSha256"] = checks.ImageMatchedPublishedSha256,
                ["cardReadBackMatched"] = checks.CardReadBackMatched,
                ["bootPartitionAddedBytes"] = checks.BootPartitionAddedBytes,
            },
            ["secrets"] = new JsonObject
            {
                ["wifiPassword"] = answers.WifiPsk is null ? NotSet : Set,
                ["userPassword"] = answers.PasswordHash is null ? NotSet : Set,
                ["sshKeys"] = answers.SshKeys.Count == 0 ? NotSet : Set,
                ["sshKeyCount"] = answers.SshKeys.Count,
            },
            ["settings"] = RedactedSettings(settings),
        };
    }

    /// <summary>
    /// Every setting from imager.json, so a setting added later is recorded without anyone remembering to, minus
    /// the ones that are only paths on this PC. VideoPath and a local ImagePath are cut down to the file name.
    /// </summary>
    public static JsonObject RedactedSettings(ImagerSettings settings)
    {
        var json = JsonSerializer.SerializeToNode(settings)!.AsObject();
        foreach (var name in LocalOnlySettings)
        {
            json.Remove(name);
        }

        json[nameof(ImagerSettings.VideoPath)] = Path.GetFileName(settings.VideoPath);
        if (settings.ImagePath.Length > 0 && !OsImage.IsHttpUrl(settings.ImagePath))
        {
            json[nameof(ImagerSettings.ImagePath)] = Path.GetFileName(settings.ImagePath);
        }

        return json;
    }

    /// <summary>The JSON as written to both places: indented, with a final newline.</summary>
    public static string ToText(JsonObject provenance)
    {
        return provenance.ToJsonString(JsonOptions) + "\n";
    }

    /// <summary>
    /// Writes the local copy as out/cards/&lt;yyyyMMddTHHmmssZ&gt;-&lt;hostname&gt;.json under <paramref name="root"/>
    /// and returns its path. An existing file is never overwritten (two cards with the same name in the same
    /// second get "-2", "-3" ...), so the folder is a complete log of every card written.
    /// </summary>
    public static string WriteLocalCopy(string root, DateTimeOffset writtenUtc, string hostname, string text)
    {
        var folder = Path.Combine(root, "out", "cards");
        Directory.CreateDirectory(folder);
        var stem = $"{writtenUtc.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}-{hostname}";
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(folder, n == 1 ? $"{stem}.json" : $"{stem}-{n}.json");
            try
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
                file.Write(bytes);
                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken: try the next number.
            }
        }
    }
}
