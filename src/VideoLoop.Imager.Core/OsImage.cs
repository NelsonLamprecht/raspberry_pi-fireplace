using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoLoop.Imager;

/// <summary>What we know about the OS image to write.</summary>
/// <param name="Name">Display name, for example "Raspberry Pi OS Lite (64-bit)".</param>
/// <param name="CompressedPath">The .img.xz on disk (or a plain .img).</param>
/// <param name="ExtractSize">Size of the uncompressed image in bytes, when known (0 = unknown).</param>
/// <param name="ExtractSha256">SHA-256 of the uncompressed image, when known, checked while writing.</param>
/// <param name="ReleaseDate">Release date as published, for display.</param>
/// <param name="InitFormat">How the image configures itself on first boot. "cloudinit-rpi" for Trixie.</param>
/// <param name="DownloadUrl">
/// Where the image was downloaded from, or null for a local file. Raspberry Pi publishes the image's package list
/// next to it, so this is how the package list is found.
/// </param>
public sealed record OsImageInfo(
    string Name,
    string CompressedPath,
    long ExtractSize,
    string? ExtractSha256,
    string ReleaseDate,
    string InitFormat,
    string? DownloadUrl = null);

/// <summary>
/// Finds and downloads Raspberry Pi OS Lite 64-bit. It reads the same catalogue that the official
/// Raspberry Pi Imager uses, so it always gets the current release together with its checksums.
/// </summary>
public static class OsImage
{
    /// <summary>The official Imager's OS catalogue (version 4 of its format).</summary>
    private const string CatalogueUrl = "https://downloads.raspberrypi.com/os_list_imagingutility_v4.json";

    /// <summary>Every Lite 64-bit download lives under this folder, so it picks the right catalogue entry.</summary>
    private const string LiteArm64Marker = "/raspios_lite_arm64/";

    /// <summary>1 MiB, used for the download buffer and for progress display.</summary>
    private const int MiB = 1024 * 1024;

    public static async Task<OsImageInfo> GetAsync(ImagerSettings settings, CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(settings.ImagePath))
        {
            var local = Path.GetFullPath(settings.ImagePath);
            if (!File.Exists(local))
            {
                throw new FileNotFoundException($"Image not found: {local}");
            }

            // A local file comes with no catalogue entry, so there is no checksum to compare with and we
            // assume it is a current (Trixie, cloud-init) image. The card is still read back and compared
            // with what was written.
            return new OsImageInfo(Path.GetFileName(local), local, 0, null, "local file", "cloudinit-rpi");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        Report.Message("Looking up the latest Raspberry Pi OS Lite (64-bit)...");
        var catalogue = await http.GetFromJsonAsync<Catalogue>(CatalogueUrl, cancel)
            ?? throw new InvalidOperationException("The Raspberry Pi OS catalogue was empty.");

        var entry = Flatten(catalogue.OsList).FirstOrDefault(e => e.Url?.Contains(LiteArm64Marker) == true)
            ?? throw new InvalidOperationException("Raspberry Pi OS Lite (64-bit) is missing from the catalogue.");

        Directory.CreateDirectory(settings.CacheFolder);
        var fileName = Path.GetFileName(new Uri(entry.Url!).LocalPath);
        var path = Path.Combine(settings.CacheFolder, fileName);

        if (File.Exists(path) && await IsCompleteAsync(path, entry, cancel))
        {
            Report.Message($"Using the cached {fileName}.");
        }
        else
        {
            await DownloadAsync(http, entry.Url!, path, entry.ImageDownloadSize, cancel);
            if (!await IsCompleteAsync(path, entry, cancel))
            {
                File.Delete(path);
                throw new InvalidDataException("The download is damaged or incomplete. Run again to retry.");
            }
        }

        return new OsImageInfo(
            entry.Name ?? fileName,
            path,
            entry.ExtractSize,
            entry.ExtractSha256,
            entry.ReleaseDate ?? "",
            entry.InitFormat ?? "",
            entry.Url);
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

    /// <summary>
    /// True when the file on disk is the whole download the catalogue describes. The current catalogue lists the
    /// download's size but not its checksum, so the size is the check; a checksum is used too when one is given.
    /// Either way the unpacked image is compared with the published extract_sha256 when it is written to the card.
    /// </summary>
    private static async Task<bool> IsCompleteAsync(string path, CatalogueEntry entry, CancellationToken cancel)
    {
        if (entry.ImageDownloadSize > 0 && new FileInfo(path).Length != entry.ImageDownloadSize)
        {
            return false;
        }

        return entry.ImageDownloadSha256 is null || await Sha256OfFileAsync(path, cancel) == entry.ImageDownloadSha256;
    }

    internal static async Task<string> Sha256OfFileAsync(string path, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }

    /// <summary>The catalogue nests entries in folders ("subitems"); this walks all of them.</summary>
    private static IEnumerable<CatalogueEntry> Flatten(IEnumerable<CatalogueEntry>? entries)
    {
        foreach (var entry in entries ?? [])
        {
            yield return entry;
            foreach (var child in Flatten(entry.Subitems))
            {
                yield return child;
            }
        }
    }

    private sealed class Catalogue
    {
        [JsonPropertyName("os_list")]
        public List<CatalogueEntry>? OsList { get; set; }
    }

    private sealed class CatalogueEntry
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("extract_size")]
        public long ExtractSize { get; set; }

        [JsonPropertyName("extract_sha256")]
        public string? ExtractSha256 { get; set; }

        [JsonPropertyName("image_download_size")]
        public long ImageDownloadSize { get; set; }

        [JsonPropertyName("image_download_sha256")]
        public string? ImageDownloadSha256 { get; set; }

        [JsonPropertyName("release_date")]
        public string? ReleaseDate { get; set; }

        [JsonPropertyName("init_format")]
        public string? InitFormat { get; set; }

        [JsonPropertyName("subitems")]
        public List<CatalogueEntry>? Subitems { get; set; }
    }
}
