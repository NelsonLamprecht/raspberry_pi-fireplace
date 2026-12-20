namespace VideoLoop.Imager;

/// <summary>
/// The "&lt;image&gt;.manifest.txt" that deploy/build-image.sh writes next to each image and the "image" workflow
/// attaches to the release. It records what the image was built from (git commit, base image, package list)
/// and, which only the copy outside the image can hold, the finished image's uncompressed size and SHA-256.
///
/// Format: one "key: value" per line, then a "[packages]" line followed by the package list, which is not
/// needed here and is not read.
/// </summary>
public sealed class ImageManifest
{
    /// <summary>The line that starts the package list; nothing after it is a key.</summary>
    private const string PackagesMarker = "[packages]";

    /// <summary>
    /// A SHA-256 is 256 bits and each hex digit carries 4 bits, so it is written as 256 / 4 = 64 hex digits.
    /// </summary>
    private const int Sha256HexLength = 64;

    private readonly Dictionary<string, string> _values;

    private ImageManifest(Dictionary<string, string> values)
    {
        _values = values;
    }

    /// <summary>The git commit the image was built from ("-dirty" appended for a modified tree), or null.</summary>
    public string? Commit => Get("commit");

    /// <summary>The image's file name as built, or null.</summary>
    public string? ImageName => Get("image-name");

    /// <summary>Size of the finished, uncompressed image in bytes, or 0 when the manifest does not say.</summary>
    public long UncompressedSize { get; private set; }

    /// <summary>SHA-256 of the finished, uncompressed image (lowercase hex), or null when the manifest does not say.</summary>
    public string? UncompressedSha256 { get; private set; }

    /// <summary>SHA-256 of the compressed .img.xz (lowercase hex), or null when the manifest does not say.</summary>
    public string? CompressedSha256 { get; private set; }

    /// <summary>The value of one key, or null when it is missing.</summary>
    public string? Get(string key)
    {
        return _values.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>
    /// Reads a manifest. Throws <see cref="InvalidDataException"/> when a size or hash it does hold is malformed:
    /// a manifest that is there but wrong must not quietly switch the checks off.
    /// </summary>
    public static ImageManifest Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line == PackagesMarker)
            {
                break;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            // The first occurrence wins, so a repeated key further down cannot override what was checked.
            values.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }

        var manifest = new ImageManifest(values);
        var size = manifest.Get("image-size-uncompressed");
        if (size is not null)
        {
            if (!long.TryParse(size, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) || bytes <= 0)
            {
                throw new InvalidDataException($"The image manifest's image-size-uncompressed '{size}' is not a size in bytes.");
            }

            manifest.UncompressedSize = bytes;
        }

        manifest.UncompressedSha256 = Sha256OrNull(manifest.Get("image-sha256-uncompressed"), "image-sha256-uncompressed");
        manifest.CompressedSha256 = Sha256OrNull(manifest.Get("image-sha256-xz"), "image-sha256-xz");
        return manifest;
    }

    /// <summary>
    /// Throws when this manifest describes a different file than the image being written: its image-name names
    /// another file, or its image-sha256-xz differs from the image's checked SHA-256.
    /// </summary>
    public void CheckDescribes(string imageFileName, string? compressedSha256)
    {
        if (ImageName is not null && ImageName != imageFileName)
        {
            throw new InvalidDataException($"The image manifest is for '{ImageName}', not '{imageFileName}'.");
        }

        if (CompressedSha256 is not null && compressedSha256 is not null && CompressedSha256 != compressedSha256)
        {
            throw new InvalidDataException("The image manifest's image-sha256-xz does not match the image's .sha256.");
        }
    }

    private static string? Sha256OrNull(string? value, string key)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length != Sha256HexLength || !value.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException($"The image manifest's {key} is not a SHA-256 ({Sha256HexLength} hex digits).");
        }

        return value.ToLowerInvariant();
    }
}
