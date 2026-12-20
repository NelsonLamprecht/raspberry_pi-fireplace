using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VideoLoop.Imager;

/// <summary>One file attached to a GitHub release.</summary>
/// <param name="Name">File name as attached, for example "videoloop-1.2.0.img.xz".</param>
/// <param name="Size">Size in bytes as GitHub reports it.</param>
/// <param name="DownloadUrl">The public download link (browser_download_url).</param>
public sealed record ReleaseAsset(string Name, long Size, string DownloadUrl);

/// <summary>The release whose image the imager writes.</summary>
/// <param name="Tag">The git tag, for example "image-v1.2.0".</param>
/// <param name="Title">The release title, or empty when it has none.</param>
/// <param name="PublishedAt">When the release was published.</param>
/// <param name="Image">The compressed image (videoloop-*.img.xz).</param>
/// <param name="Checksum">The image's "&lt;image&gt;.sha256" file.</param>
/// <param name="Manifest">
/// The image's "&lt;image&gt;.manifest.txt" (build provenance, uncompressed size and SHA-256), or null for a release
/// built before manifests were published.
/// </param>
public sealed record ReleaseChoice(string Tag, string Title, DateTimeOffset PublishedAt, ReleaseAsset Image, ReleaseAsset Checksum, ReleaseAsset? Manifest = null);

/// <summary>
/// Picks the prebuilt Video Loop image (Raspberry Pi OS with mpv and the player already installed) from this
/// repository's GitHub releases, and reads the SHA-256 file published next to it. The GitHub Actions "image"
/// workflow builds both and attaches them to the release.
/// </summary>
public static partial class ReleaseImage
{
    /// <summary>Where the images are published unless imager.json says otherwise.</summary>
    public const string DefaultRepository = "NelsonLamprecht/raspberry_pi-fireplace";

    /// <summary>
    /// A SHA-256 is 256 bits, and each hex digit carries 4 bits, so it is written as 256 / 4 = 64 hex digits.
    /// </summary>
    private const int Sha256HexLength = 64;

    /// <summary>
    /// GitHub's own rules for "owner/name": the owner is letters, digits and hyphens; the repository name may also
    /// hold dots and underscores. Anything else (a "?", a "/", a space) would change the API URL it is put into.
    /// </summary>
    [GeneratedRegex("^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$")]
    private static partial Regex RepositoryPattern();

    /// <summary>The images the "image" workflow attaches, for example videoloop-1.2.0.img.xz.</summary>
    [GeneratedRegex(@"^videoloop-.+\.img\.xz$", RegexOptions.IgnoreCase)]
    private static partial Regex ImagePattern();

    /// <summary>
    /// Characters allowed in a pinned release tag: the ones build-image.sh allows in a version, which the
    /// "image" workflow turns into "image-v&lt;version&gt;". Anything else (a "/", "?", "#" or space) would change
    /// the API URL it is put into.
    /// </summary>
    [GeneratedRegex("^[A-Za-z0-9._+-]+$")]
    private static partial Regex TagPattern();

    /// <summary>
    /// The GitHub API address listing the repository's releases, newest first. 30 per page is GitHub's default
    /// and far more than the number of image releases that ever need looking through.
    /// </summary>
    public static string ReleasesUrl(string repository)
    {
        if (!RepositoryPattern().IsMatch(repository) || repository.Split('/').Any(s => s is "." or ".."))
        {
            throw new ArgumentException($"'{repository}' is not a GitHub repository in the form owner/name.", nameof(repository));
        }

        return $"https://api.github.com/repos/{repository}/releases?per_page=30";
    }

    /// <summary>The GitHub API address of the one release with the git tag <paramref name="tag"/>.</summary>
    public static string ReleaseByTagUrl(string repository, string tag)
    {
        // ReleasesUrl checks the repository name; its result ends in "/releases?per_page=30".
        var releases = ReleasesUrl(repository);
        if (!TagPattern().IsMatch(tag) || tag is "." or "..")
        {
            throw new ArgumentException($"'{tag}' is not a release tag (letters, digits and . _ + - only).", nameof(tag));
        }

        return releases[..releases.IndexOf('?')] + "/tags/" + Uri.EscapeDataString(tag);
    }

    /// <summary>
    /// The newest published release (not a draft, not a prerelease) that has a videoloop-*.img.xz together with
    /// its .sha256, or null when there is none. Test tags with a "-" are published as prereleases, so they are
    /// never picked. "Newest" is by publish date, whatever order GitHub lists them in.
    /// </summary>
    public static ReleaseChoice? SelectNewest(string releasesJson)
    {
        var releases = JsonSerializer.Deserialize<List<ReleaseDto>>(releasesJson) ?? [];
        ReleaseChoice? best = null;
        foreach (var release in releases)
        {
            if (release.Draft || release.Prerelease || release.PublishedAt is null)
            {
                continue;
            }

            var choice = Choose(release, release.PublishedAt.Value);
            if (choice is null)
            {
                continue;
            }

            if (best is null || choice.PublishedAt > best.PublishedAt)
            {
                best = choice;
            }
        }

        return best;
    }

    /// <summary>
    /// The image of the one release GitHub returned for a pinned tag (see <see cref="ReleaseByTagUrl"/>), or null
    /// when that release has no videoloop-*.img.xz with its .sha256. A pinned tag may be a prerelease: pinning
    /// is a deliberate choice, for example to test an rc. Throws when the release is a draft or carries a
    /// different tag than asked for.
    /// </summary>
    public static ReleaseChoice? SelectTagged(string releaseJson, string tag)
    {
        var release = JsonSerializer.Deserialize<ReleaseDto>(releaseJson)
            ?? throw new InvalidDataException("GitHub returned no release.");
        if (release.TagName != tag)
        {
            throw new InvalidDataException($"GitHub returned the release '{release.TagName}' when asked for '{tag}'.");
        }

        if (release.Draft)
        {
            throw new InvalidOperationException($"The release '{tag}' is a draft; publish it first.");
        }

        // A published release always has a publish date; DateTimeOffset.MinValue only keeps a malformed answer
        // from crashing here (the date is used for display only).
        return Choose(release, release.PublishedAt ?? DateTimeOffset.MinValue);
    }

    /// <summary>
    /// The image, checksum and (when there is one) manifest in one release, or null when it has no image with a
    /// checksum. When a release carries more than one image, the ordinally last name is taken (the highest
    /// version, as long as the names differ only in the version).
    /// </summary>
    private static ReleaseChoice? Choose(ReleaseDto release, DateTimeOffset publishedAt)
    {
        var assets = (release.Assets ?? [])
            .Where(a => a.Name is not null && a.DownloadUrl is not null)
            .Select(a => new ReleaseAsset(a.Name!, a.Size, a.DownloadUrl!))
            .ToList();

        var pair = assets
            .Where(a => ImagePattern().IsMatch(a.Name))
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .Select(image => (Image: image, Checksum: assets.FirstOrDefault(a => a.Name == image.Name + ".sha256")))
            .LastOrDefault(p => p.Checksum is not null);
        if (pair.Checksum is null)
        {
            return null;
        }

        var manifest = assets.FirstOrDefault(a => a.Name == pair.Image.Name + ".manifest.txt");
        return new ReleaseChoice(release.TagName ?? "", release.Name ?? "", publishedAt, pair.Image, pair.Checksum, manifest);
    }

    /// <summary>
    /// Reads the SHA-256 out of a checksum file as sha256sum writes it ("hash  name", or "hash *name" in binary
    /// mode) or as a bare hash on its own line. With several lines, the one naming <paramref name="fileName"/> is
    /// used. Returns the hash in lowercase.
    /// </summary>
    public static string ParseSha256File(string text, string fileName)
    {
        var lines = text.ReplaceLineEndings("\n")
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        string hash;
        if (lines.Count == 1 && !lines[0].Contains(' '))
        {
            // A bare hash names no file, so there is nothing to compare the name with.
            hash = lines[0];
        }
        else
        {
            var named = lines.Select(Split).ToList();
            if (lines.Count == 1)
            {
                if (named[0].Name != fileName)
                {
                    throw new InvalidDataException($"The checksum file is for '{named[0].Name}', not '{fileName}'.");
                }

                hash = named[0].Hash;
            }
            else
            {
                hash = named.Where(n => n.Name == fileName).Select(n => n.Hash).FirstOrDefault()
                    ?? throw new InvalidDataException($"The checksum file has no line for '{fileName}'.");
            }
        }

        if (hash.Length != Sha256HexLength || !hash.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException($"The checksum file does not hold a SHA-256 ({Sha256HexLength} hex digits) for '{fileName}'.");
        }

        return hash.ToLowerInvariant();
    }

    /// <summary>Splits "hash  name" or "hash *name" (the "*" marks binary mode in sha256sum's output).</summary>
    private static (string Hash, string Name) Split(string line)
    {
        var space = line.IndexOf(' ');
        if (space < 0)
        {
            return (line, "");
        }

        var name = line[(space + 1)..].TrimStart(' ');
        if (name.StartsWith('*'))
        {
            name = name[1..];
        }

        return (line[..space], name);
    }

    private sealed class ReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("assets")]
        public List<AssetDto>? Assets { get; set; }
    }

    private sealed class AssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? DownloadUrl { get; set; }
    }
}
