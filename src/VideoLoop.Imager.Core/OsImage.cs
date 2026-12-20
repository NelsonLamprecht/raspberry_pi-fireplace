using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace VideoLoop.Imager;

/// <summary>What we know about the OS image to write.</summary>
/// <param name="Name">Display name, for example the release title "Video Loop 1.2.0".</param>
/// <param name="CompressedPath">The .img.xz on disk (or a plain .img).</param>
/// <param name="ExtractSize">
/// Size of the uncompressed image in bytes, from the image's manifest (0 = unknown, for an image published
/// without one). Lets the imager refuse a card that is too small before writing anything.
/// </param>
/// <param name="ExtractSha256">
/// SHA-256 of the uncompressed image, from the image's manifest, or null when there is none. Checked against the
/// bytes actually decompressed while writing, on top of the .sha256 check of the compressed file.
/// </param>
/// <param name="ReleaseDate">Release date as published, for display.</param>
/// <param name="InitFormat">How the image configures itself on first boot. "cloudinit-rpi" for Trixie.</param>
/// <param name="DownloadUrl">Where the image was downloaded from, or null for a local file.</param>
/// <param name="ReleaseTag">The GitHub release tag the image came from, or null when it did not come from a release.</param>
/// <param name="CompressedSha256">SHA-256 of the file as written from (the .img.xz, or a plain .img).</param>
/// <param name="ImageCommit">The git commit the image was built from, from its manifest, or null.</param>
/// <param name="Sha256Verified">
/// True when the image file was checked against a published .sha256 before writing; false only for an
/// <see cref="ImagerSettings.ImagePath"/> image without one, written because of --allow-unverified.
/// </param>
public sealed record OsImageInfo(
    string Name,
    string CompressedPath,
    long ExtractSize,
    string? ExtractSha256,
    string ReleaseDate,
    string InitFormat,
    string? DownloadUrl = null,
    string? ReleaseTag = null,
    string? CompressedSha256 = null,
    string? ImageCommit = null,
    bool Sha256Verified = true);

/// <summary>
/// Finds the image to write: by default the newest prebuilt Video Loop image (Raspberry Pi OS Trixie with mpv and
/// the player already installed) attached to this repository's GitHub releases, or the release pinned with
/// ImageTag, downloaded once into the cache and checked against the .sha256 published next to it. A local file or
/// an https:// URL can be given instead; it must have a .sha256 next to it too, unless --allow-unverified. The "&lt;image&gt;.manifest.txt" published with the image, when there is
/// one, supplies the uncompressed size and SHA-256 and the commit the image was built from.
/// </summary>
public static class OsImage
{
    /// <summary>1 MiB, used for the download buffer and for progress display.</summary>
    private const int MiB = 1024 * 1024;

    /// <summary>The images are built from Raspberry Pi OS Trixie, which sets itself up with cloud-init.</summary>
    private const string CloudInitFormat = "cloudinit-rpi";

    /// <summary>The GitHub REST API version these requests are written against (GitHub's dated versioning).</summary>
    private const string GitHubApiVersion = "2022-11-28";

    public static async Task<OsImageInfo> GetAsync(ImagerSettings settings, CancellationToken cancel)
    {
        var configured = settings.ImagePath.Trim();
        var tag = settings.ImageTag.Trim();
        if (configured.Length > 0 && tag.Length > 0)
        {
            // Both name an image; guessing which one was meant would write a card nobody chose.
            throw new ArgumentException("ImagePath (--os-image) and ImageTag (--image-tag) both name an image. Use one of them.");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };

        // GitHub's API refuses requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("videoloop-imager", null));

        if (settings.AllowUnverifiedImage && configured.Length == 0)
        {
            Report.Warning("--allow-unverified has no effect here: a release image is always checked against its .sha256.");
        }

        if (IsHttpUrl(configured))
        {
            // Plain http can be changed on the way by anyone on the network path, and the .sha256 fetched next to
            // it just as easily, so the check would prove nothing.
            if (!IsHttpsUrl(configured))
            {
                throw new ArgumentException($"Only https:// image URLs are accepted (got {configured}). Use the https address, or download the file and pass its path.");
            }

            return await FromUrlAsync(http, configured, CacheFolderOf(settings), settings.AllowUnverifiedImage, cancel);
        }

        if (configured.Length > 0)
        {
            return await FromLocalFileAsync(configured, settings.AllowUnverifiedImage, cancel);
        }

        return await FromReleasesAsync(http, settings, cancel);
    }

    /// <summary>True for an absolute http:// or https:// address (so it is treated as an address, not a file path).</summary>
    public static bool IsHttpUrl(string text)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>True for an absolute https:// address, the only kind of image URL that is accepted.</summary>
    public static bool IsHttpsUrl(string text)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>The error for an image with no .sha256, pointing at the way out.</summary>
    private static InvalidDataException NoChecksum(string checksumName)
    {
        return new InvalidDataException(
            $"There is no {checksumName} for the image, so it cannot be checked before writing. Put the image's .sha256 next to it, " +
            "or pass --allow-unverified to write it anyway (recorded in each card's provenance.json).");
    }

    /// <summary>
    /// A file on this PC. It is assumed to be a current (Trixie, cloud-init) image. It is checked against
    /// "&lt;file&gt;.sha256" next to it; without one it is refused unless <paramref name="allowUnverified"/>. Either way
    /// the card is read back and compared with what was written.
    /// </summary>
    private static async Task<OsImageInfo> FromLocalFileAsync(string configured, bool allowUnverified, CancellationToken cancel)
    {
        var local = Path.GetFullPath(configured);
        if (!File.Exists(local))
        {
            throw new FileNotFoundException($"Image not found: {local}");
        }

        var fileName = Path.GetFileName(local);
        var checksumFile = local + ".sha256";
        string sha;
        var verified = File.Exists(checksumFile);
        if (verified)
        {
            var expected = ReleaseImage.ParseSha256File(await File.ReadAllTextAsync(checksumFile, cancel), fileName);
            sha = await VerifyAsync(local, expected, deleteOnMismatch: false, cancel);
            Report.Message($"Checked {fileName} against {Path.GetFileName(checksumFile)}.");
        }
        else
        {
            if (!allowUnverified)
            {
                throw NoChecksum(Path.GetFileName(checksumFile));
            }

            Report.Warning($"--allow-unverified: no {Path.GetFileName(checksumFile)} next to the image, so it is written unchecked.");

            // Still recorded in each card's provenance.json, so the card can be traced to these exact bytes.
            sha = await Sha256OfFileAsync(local, cancel);
        }

        var manifestFile = local + ".manifest.txt";
        var manifest = File.Exists(manifestFile) ? ReadManifest(await File.ReadAllTextAsync(manifestFile, cancel), fileName, sha) : null;
        return WithManifest(new OsImageInfo(fileName, local, 0, null, "local file", CloudInitFormat, CompressedSha256: sha, Sha256Verified: verified), manifest);
    }

    /// <summary>
    /// The full path of the download cache: <see cref="ImagerSettings.CacheFolder"/> as given when it is absolute,
    /// otherwise taken from the repository root (out/cache by default), so the cache never lands in the user
    /// profile or wherever the program happened to be started from.
    /// </summary>
    private static string CacheFolderOf(ImagerSettings settings)
    {
        return Path.GetFullPath(settings.CacheFolder, ImagerJob.FindRepositoryRoot());
    }

    /// <summary>
    /// An https:// address. Downloaded into the cache under the name at the end of the URL, then checked against
    /// "&lt;url&gt;.sha256"; when the server has none it is refused unless <paramref name="allowUnverified"/>.
    /// </summary>
    private static async Task<OsImageInfo> FromUrlAsync(HttpClient http, string url, string cacheFolder, bool allowUnverified, CancellationToken cancel)
    {
        var fileName = Path.GetFileName(new Uri(url).LocalPath);
        if (fileName.Length == 0)
        {
            throw new ArgumentException($"The image URL does not end in a file name: {url}");
        }

        // Ask for the checksum first, so a URL without one is refused before a long download.
        var checksum = await GetOptionalStringAsync(http, url + ".sha256", cancel);
        if (checksum is null && !allowUnverified)
        {
            throw NoChecksum($"{fileName}.sha256 on the server");
        }

        Directory.CreateDirectory(cacheFolder);
        var path = Path.Combine(cacheFolder, fileName);
        await DownloadAsync(http, url, path, 0, cancel);

        string sha;
        if (checksum is null)
        {
            Report.Warning($"--allow-unverified: there is no {fileName}.sha256 on the server, so the download is written unchecked.");

            // Still recorded in each card's provenance.json, so the card can be traced to these exact bytes.
            sha = await Sha256OfFileAsync(path, cancel);
        }
        else
        {
            var expected = ReleaseImage.ParseSha256File(checksum, fileName);
            sha = await VerifyAsync(path, expected, deleteOnMismatch: true, cancel);
            Report.Message($"Checked {fileName} against {fileName}.sha256.");
        }

        var manifestText = await GetOptionalStringAsync(http, url + ".manifest.txt", cancel);
        var manifest = manifestText is null ? null : ReadManifest(manifestText, fileName, sha);
        return WithManifest(new OsImageInfo(fileName, path, 0, null, "downloaded", CloudInitFormat, url, CompressedSha256: sha, Sha256Verified: checksum is not null), manifest);
    }

    /// <summary>The text at <paramref name="url"/>, or null when the server says it does not exist (404).</summary>
    private static async Task<string?> GetOptionalStringAsync(HttpClient http, string url, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancel);
    }

    /// <summary>
    /// The newest videoloop-*.img.xz published in the repository's GitHub releases, or the one in the release
    /// pinned with ImageTag. Kept in the cache, so a second card (or a second run) does not download it again as
    /// long as it still matches the .sha256.
    /// </summary>
    private static async Task<OsImageInfo> FromReleasesAsync(HttpClient http, ImagerSettings settings, CancellationToken cancel)
    {
        var repository = settings.ImageRepository.Trim();
        var tag = settings.ImageTag.Trim();
        ReleaseChoice choice;
        if (tag.Length > 0)
        {
            Report.Message($"Looking up the Video Loop image in release {tag} of {repository} (pinned with ImageTag)...");
            var json = await GetGitHubJsonAsync(http, ReleaseImage.ReleaseByTagUrl(repository, tag), cancel)
                ?? throw new InvalidOperationException($"There is no release tagged '{tag}' in {repository}. Check ImageTag (or --image-tag) against the repository's releases.");
            choice = ReleaseImage.SelectTagged(json, tag)
                ?? throw new InvalidOperationException($"The release '{tag}' in {repository} has no videoloop-*.img.xz with a .sha256.");
        }
        else
        {
            Report.Message($"Looking up the newest Video Loop image in {repository}...");
            var json = await GetGitHubJsonAsync(http, ReleaseImage.ReleasesUrl(repository), cancel)
                ?? throw new InvalidOperationException($"GitHub does not know the repository {repository}. Check ImageRepository.");
            choice = ReleaseImage.SelectNewest(json)
                ?? throw new InvalidOperationException(
                    $"No published release in {repository} has a videoloop-*.img.xz with a .sha256. Run the 'image' workflow (push a tag image-vX.Y.Z) or pass --os-image.");
        }

        // The asset name becomes a file name in the cache, so it must not be able to point anywhere else.
        var fileName = choice.Image.Name;
        if (Path.GetFileName(fileName) != fileName)
        {
            throw new InvalidDataException($"The release asset name '{fileName}' is not a plain file name.");
        }

        var expected = ReleaseImage.ParseSha256File(await http.GetStringAsync(choice.Checksum.DownloadUrl, cancel), fileName);

        var cacheFolder = CacheFolderOf(settings);
        Directory.CreateDirectory(cacheFolder);
        var path = Path.Combine(cacheFolder, fileName);
        if (File.Exists(path) && new FileInfo(path).Length == choice.Image.Size && await Sha256OfFileAsync(path, cancel) == expected)
        {
            Report.Message($"Using the cached {fileName}.");
        }
        else
        {
            await DownloadAsync(http, choice.Image.DownloadUrl, path, choice.Image.Size, cancel);
            if (new FileInfo(path).Length != choice.Image.Size)
            {
                File.Delete(path);
                throw new InvalidDataException("The download is damaged or incomplete. Run again to retry.");
            }

            await VerifyAsync(path, expected, deleteOnMismatch: true, cancel);
        }

        ImageManifest? manifest = null;
        if (choice.Manifest is null)
        {
            Report.Warning($"Release {choice.Tag} has no {fileName}.manifest.txt (it was built before manifests were published), so the card size is only checked while writing and the decompressed image is not checked against a published SHA-256.");
        }
        else
        {
            manifest = ReadManifest(await http.GetStringAsync(choice.Manifest.DownloadUrl, cancel), fileName, expected);
        }

        var name = string.IsNullOrWhiteSpace(choice.Title) ? choice.Tag : choice.Title;
        var info = new OsImageInfo(name, path, 0, null, choice.PublishedAt.ToString("yyyy-MM-dd"), CloudInitFormat, choice.Image.DownloadUrl, choice.Tag, expected);
        return WithManifest(info, manifest);
    }

    /// <summary>
    /// GETs a GitHub API address and returns the JSON, or null when GitHub answers 404 (no such repository or
    /// release). Any other failure throws.
    /// </summary>
    private static async Task<string?> GetGitHubJsonAsync(HttpClient http, string url, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", GitHubApiVersion);
        using var response = await http.SendAsync(request, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancel);
    }

    /// <summary>Parses a manifest and checks that it describes this image file.</summary>
    private static ImageManifest ReadManifest(string text, string imageFileName, string compressedSha256)
    {
        var manifest = ImageManifest.Parse(text);
        manifest.CheckDescribes(imageFileName, compressedSha256);
        Report.Message($"Image manifest: built from commit {manifest.Commit ?? "(not recorded)"}.");
        return manifest;
    }

    /// <summary>Fills in what the manifest knows (uncompressed size and SHA-256, build commit).</summary>
    public static OsImageInfo WithManifest(OsImageInfo info, ImageManifest? manifest)
    {
        if (manifest is null)
        {
            return info;
        }

        return info with
        {
            ExtractSize = manifest.UncompressedSize,
            ExtractSha256 = manifest.UncompressedSha256,
            ImageCommit = manifest.Commit,
        };
    }

    /// <summary>
    /// Throws when the file's SHA-256 is not <paramref name="expected"/>, and returns it when it is. A damaged
    /// download is deleted so the next run fetches it again; a local file the user pointed at is never deleted.
    /// </summary>
    private static async Task<string> VerifyAsync(string path, string expected, bool deleteOnMismatch, CancellationToken cancel)
    {
        Report.Message($"Checking the SHA-256 of {Path.GetFileName(path)}...");
        if (await Sha256OfFileAsync(path, cancel) == expected)
        {
            return expected;
        }

        if (deleteOnMismatch)
        {
            File.Delete(path);
            throw new InvalidDataException("The download is damaged or incomplete. Run again to retry.");
        }

        throw new InvalidDataException($"{path} does not match its .sha256 file. It is damaged, or the .sha256 is for another image.");
    }

    /// <summary>Opens the image for reading, decompressing on the fly when it is an .xz.</summary>
    public static Stream OpenUncompressed(OsImageInfo image)
    {
        var file = new FileStream(image.CompressedPath, FileMode.Open, FileAccess.Read, FileShare.Read, MiB);
        if (image.CompressedPath.EndsWith(".xz", StringComparison.OrdinalIgnoreCase))
        {
            return new SharpCompress.Compressors.Xz.XZStream(file);
        }

        return file;
    }

    private static async Task DownloadAsync(HttpClient http, string url, string path, long expected, CancellationToken cancel)
    {
        Report.Message($"Downloading {url}");
        var partial = path + ".part";
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? expected;
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            await using var target = File.Create(partial);
            var buffer = new byte[MiB];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                done += read;
                Report.Progress("Download", done, total);
            }

            Report.ProgressDone();
        }

        File.Move(partial, path, overwrite: true);
    }

    internal static async Task<string> Sha256OfFileAsync(string path, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}
