namespace VideoLoop.Imager;

/// <summary>
/// The packages installed on a Raspberry Pi OS image, read from the ".info" manifest Raspberry Pi publishes next
/// to every image. The offline bundle is resolved against this list, so it contains exactly what apt on the Pi
/// will need: packages that are missing, and installed packages that mpv's dependencies need in a newer version.
/// </summary>
public static class InstalledPackages
{
    /// <summary>The suffix of a downloadable image; the manifest has the same URL with ".info" instead.</summary>
    private const string ImageSuffix = ".img.xz";

    /// <summary>The suffix of the manifest file.</summary>
    private const string ManifestSuffix = ".info";

    /// <summary>
    /// dpkg's status code for "desired: install, current: installed". Other codes ("rc" = removed with its
    /// configuration left behind, "un" = unknown, ...) describe packages that are not actually on the image.
    /// </summary>
    private const string InstalledStatus = "ii";

    /// <summary>
    /// Parses "dpkg -l" output into package name -> installed version. Only "ii" lines count; the banner, the
    /// legend, the header, the "+++-===" ruler and any other junk are skipped because their first word is not
    /// "ii". A ":arm64" style architecture suffix is removed from the name, since the repository indexes use
    /// bare names.
    /// </summary>
    public static Dictionary<string, string> Parse(string text)
    {
        var installed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            // Columns are separated by runs of spaces: status, name, version, architecture, description.
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            // Status, name and version are the minimum a usable line has.
            if (parts.Length < 3 || parts[0] != InstalledStatus)
            {
                continue;
            }

            var name = parts[1];
            var colon = name.IndexOf(':');
            if (colon >= 0)
            {
                name = name[..colon];
            }

            if (name.Length == 0)
            {
                continue;
            }

            installed[name] = parts[2];
        }

        return installed;
    }

    /// <summary>
    /// Finds the manifest for <paramref name="image"/> and parses it. A downloaded image's manifest is downloaded
    /// (and cached next to the image); a local image's manifest is looked for beside the file. Returns null, with a
    /// warning, when there is none: the caller then bundles mpv's dependencies without the same-source upgrades.
    /// </summary>
    public static async Task<Dictionary<string, string>?> LoadAsync(OsImageInfo image, string cacheFolder, CancellationToken cancel)
    {
        string? path;
        if (image.DownloadUrl is not null)
        {
            path = await DownloadManifestAsync(image.DownloadUrl, cacheFolder, cancel);
        }
        else
        {
            path = LocalCandidates(image.CompressedPath).FirstOrDefault(File.Exists);
        }

        if (path is null)
        {
            Report.Warning(
                "The image's package list (.info file) was not found, so the bundle cannot include the matching " +
                "upgrades of packages already on the image. The offline install may be incomplete; put the .info " +
                "file Raspberry Pi publishes next to the image beside it to fix that.");
            return null;
        }

        var installed = Parse(await File.ReadAllTextAsync(path, cancel));
        if (installed.Count == 0)
        {
            Report.Warning($"{path} lists no installed packages; ignoring it. The offline install may be incomplete.");
            return null;
        }

        Report.Message($"{installed.Count} packages are installed on the image (per {Path.GetFileName(path)}).");
        return installed;
    }

    /// <summary>
    /// Where a local image's manifest could be. "x.img.xz", "x.img" and "x.xz" all map to "x.info" (the name
    /// Raspberry Pi uses); "x.img.info" is also tried in case only the last extension was swapped.
    /// </summary>
    public static IEnumerable<string> LocalCandidates(string imagePath)
    {
        var folder = Path.GetDirectoryName(imagePath) ?? "";
        var name = Path.GetFileName(imagePath);
        var stem = name;
        if (stem.EndsWith(".xz", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^".xz".Length];
        }

        if (stem.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^".img".Length];
        }

        yield return Path.Combine(folder, stem + ManifestSuffix);
        yield return Path.ChangeExtension(imagePath, ManifestSuffix);
    }

    /// <summary>
    /// Downloads the manifest into the cache folder, unless it is already there. The manifest of a given image
    /// never changes (a new release has a new file name), so a cached copy is always good.
    /// </summary>
    private static async Task<string?> DownloadManifestAsync(string imageUrl, string cacheFolder, CancellationToken cancel)
    {
        if (!imageUrl.EndsWith(ImageSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var url = imageUrl[..^ImageSuffix.Length] + ManifestSuffix;
        var path = Path.Combine(cacheFolder, Path.GetFileName(new Uri(url).LocalPath));
        if (File.Exists(path))
        {
            return path;
        }

        try
        {
            // The manifest is a few tens of kilobytes, so a short timeout is plenty.
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            Report.Message($"Downloading the image's package list {url}");
            var text = await http.GetStringAsync(url, cancel);
            Directory.CreateDirectory(cacheFolder);
            await File.WriteAllTextAsync(path, text, cancel);
            return path;
        }
        catch (HttpRequestException ex)
        {
            Report.Warning($"Could not download {url}: {ex.Message}");
            return null;
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a cancellation; only a real cancel should stop the job.
            Report.Warning($"Timed out downloading {url}.");
            return null;
        }
    }
}
