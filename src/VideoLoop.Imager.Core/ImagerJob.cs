namespace VideoLoop.Imager;

/// <summary>
/// The steps the command-line tool runs: prepare everything that does not touch a card (check the per-card
/// files, get the prebuilt Video Loop image, which already holds mpv and the player), then write one card at a
/// time and add only that card's files: the video, the generated settings and the card's provenance record.
/// The first-boot script is not copied: it is part of the image (/opt/videoloop/firstboot.sh).
/// </summary>
public sealed class ImagerJob(ImagerSettings settings)
{
    /// <summary>The solution file marks the repository root, which relative paths in the settings start from.</summary>
    private const string SolutionFile = "VideoLoop.slnx";

    /// <summary>Name the video gets on the card; firstboot.sh copies it to /opt/videoloop/video.mkv.</summary>
    private const string VideoNameOnCard = "video.mkv";

    public ImagerSettings Settings { get; } = settings;

    public OsImageInfo? Image { get; private set; }

    public Payload? Payload { get; private set; }

    /// <summary>The video's name, size and SHA-256, recorded in each card's provenance.</summary>
    public VideoFile? Video { get; private set; }

    /// <summary>Checks the files and downloads (or finds) the OS image. Touches no disk.</summary>
    public async Task PrepareAsync(CancellationToken cancel)
    {
        Settings.Check();
        Payload = BuildPayload();
        Video = await VideoFile.ReadAsync(Payload.Files.Single(f => f.Name == VideoNameOnCard).Source, cancel);
        Report.Message($"Video: {Video.FileName}, {Video.SizeBytes} bytes, SHA-256 {Video.Sha256}");

        Image = await OsImage.GetAsync(Settings, cancel);
        Report.Message($"Image: {Image.Name} {Image.ReleaseDate}");
        if (!Image.InitFormat.Contains("cloudinit", StringComparison.OrdinalIgnoreCase))
        {
            // Bookworm and older used a firstrun.sh script instead of cloud-init; our files would be ignored.
            throw new InvalidOperationException(
                $"This image sets itself up with '{Image.InitFormat}', not cloud-init. Use Raspberry Pi OS Trixie or newer.");
        }
    }

    /// <summary>Room kept on the boot partition beyond the player files: the OS's own boot files (about 70 MB) plus a margin.</summary>
    private const long BootHeadroomBytes = 200L * 1024 * 1024;

    /// <summary>Erases <paramref name="chosen"/>, writes the OS, checks it and adds the player and first-boot files.</summary>
    public void WriteCard(DiskInfo chosen, CardAnswers answers, CancellationToken cancel)
    {
        if (Image is null || Payload is null || Video is null)
        {
            throw new InvalidOperationException("PrepareAsync must run first.");
        }

        var platform = DiskPlatform.Current;
        if (!platform.IsElevated)
        {
            throw new UnauthorizedAccessException(platform.ElevationHint);
        }

        // Look again right before erasing: the card may have been swapped since it was picked.
        var disk = platform.Refresh(chosen, Settings);

        string sha;
        long length;
        string sourceSha;
        long addedBytes;
        using (var source = OsImage.OpenUncompressed(Image))
        using (var layout = new ExpandedImage(source, Payload.TotalBytes() + BootHeadroomBytes))
        {
            // The stock boot partition (about 512 MB) is too small for the video, so it is made bigger on the way.
            if (layout.AddedBytes > 0)
            {
                Report.Message($"Enlarging the boot partition by {layout.AddedBytes / 1_048_576} MiB to fit the player files.");
            }

            // The uncompressed size comes from the image's manifest. Known, the check runs here, before a single
            // byte goes to the card; unknown (an image published without a manifest, ExtractSize 0), the write
            // itself stops with "bigger than the card" when it runs out of room.
            var imageBytes = Image.ExtractSize == 0 ? 0 : Image.ExtractSize + layout.AddedBytes;
            if (imageBytes > disk.SizeBytes)
            {
                throw new InvalidOperationException($"The image needs {imageBytes / 1e9:0.0} GB but the card is {disk.SizeBytes / 1e9:0.0} GB.");
            }

            addedBytes = layout.AddedBytes;
            (sha, length) = platform.Write(disk, layout, imageBytes, cancel);
            sourceSha = layout.SourceSha256;
        }

        // The SHA-256 of the bytes that were actually decompressed (before the boot partition was enlarged),
        // against the one in the image's manifest. The .sha256 check before writing covers the compressed file;
        // this one also catches a fault in decompression. Skipped (and recorded as not checked) without a manifest.
        bool? imageMatched = null;
        if (Image.ExtractSha256 is not null)
        {
            if (sourceSha != Image.ExtractSha256)
            {
                throw new InvalidDataException("The image decompressed to different bytes than were published. Delete the cached image and try again.");
            }

            imageMatched = true;
            Report.Message("Checked: the decompressed image matches the SHA-256 in its manifest.");
        }

        if (Settings.VerifyAfterWrite)
        {
            if (platform.ReadBackSha256(disk, length, cancel) != sha)
            {
                throw new IOException("The card does not read back what was written. It may be failing; try another card.");
            }

            Report.Message("Verified: the card matches the image.");
        }

        // One record of how this card was written, on the card and in out/cards on this PC (see Provenance).
        var writtenUtc = DateTimeOffset.UtcNow;
        var checks = new Provenance.WriteChecks(imageMatched, Settings.VerifyAfterWrite, addedBytes);
        var provenance = Provenance.ToText(Provenance.Build(writtenUtc, Settings, answers, Image, Video, checks));

        var boot = platform.MountBootPartition(disk, Settings);
        BootPartition.Prepare(boot, Settings, answers, Payload);
        BootPartition.WriteProvenance(boot, provenance);
        platform.Eject(disk, boot);

        // The card is finished and has its own copy, so a failure to keep the local copy is only a warning.
        try
        {
            var local = Provenance.WriteLocalCopy(FindRepositoryRoot(), writtenUtc, answers.Hostname, provenance);
            Report.Message($"Provenance: {local} (the same record is on the card as {CloudInit.PayloadFolder}/{BootPartition.ProvenanceFile}).");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Report.Warning($"The card is fine, but its provenance record could not be saved on this PC: {e.Message}");
        }

        Report.Message($"Done: {answers.Hostname} is ready. Put the card in the Pi and power it on.");
        Report.Message("The first boot takes a minute or two: it sets itself up, copies the video, then the video starts.");
    }

    /// <summary>Reads the public SSH keys named in the settings. Only .pub files are ever read.</summary>
    public IReadOnlyList<string> ReadSshKeys()
    {
        var keys = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var configured in Settings.SshPublicKeyFiles)
        {
            var path = Path.GetFullPath(configured.StartsWith('~') ? home + configured[1..] : configured);

            // Guard against pointing at a private key by mistake.
            if (!path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
            {
                Report.Warning($"Skipping {path}: only public keys (.pub) are used.");
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            keys.AddRange(File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));
            Report.Message($"SSH key: {path}");
        }

        return keys;
    }

    /// <summary>RFC 1123 host name: letters, digits and hyphens, 1-63 characters, no hyphen at either end.</summary>
    public static bool IsValidHostname(string name)
    {
        return name.Length is >= 1 and <= 63 &&
               name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
               name[0] != '-' && name[^1] != '-';
    }

    public string SuggestHostname(int cardNumber)
    {
        return ExpandHostname(Settings.HostnamePattern, cardNumber);
    }

    /// <summary>
    /// Expands a hostname pattern: {n} becomes the card number, each {rand} becomes 4 random characters from a-z0-9.
    /// </summary>
    public static string ExpandHostname(string pattern, int cardNumber)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var result = pattern.Replace("{n}", cardNumber.ToString());
        while (result.Contains("{rand}", StringComparison.Ordinal))
        {
            var index = result.IndexOf("{rand}", StringComparison.Ordinal);
            var random = System.Security.Cryptography.RandomNumberGenerator.GetString(alphabet, 4);
            result = string.Concat(result.AsSpan(0, index), random, result.AsSpan(index + 6));
        }
        return result;
    }

    private Payload BuildPayload()
    {
        var root = FindRepositoryRoot();
        var hostSource = Path.Combine(root, "src", "VideoLoop.Host");
        var video = Path.GetFullPath(Settings.VideoPath, root);

        // The host's own appsettings.json is the base the card's copy is generated from, so every setting the
        // imager does not change keeps its tested default.
        var appSettings = Path.Combine(hostSource, "appsettings.json");
        if (!File.Exists(appSettings))
        {
            throw new FileNotFoundException($"appsettings.json is missing from the repository: {appSettings}", appSettings);
        }

        if (!File.Exists(video))
        {
            throw new FileNotFoundException($"Video not found: {video}");
        }

        // asound.conf is generated from the settings and appsettings.json is rewritten from them, so neither
        // is in this list; nor is firstboot.sh, which is part of the image.
        List<(string, string)> files = [(video, VideoNameOnCard)];
        return new Payload(files, appSettings);
    }

    /// <summary>
    /// The repository root (the folder holding VideoLoop.slnx), found by walking up from the current folder and
    /// then from the program's folder; the current folder when neither is inside the repository.
    /// </summary>
    public static string FindRepositoryRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, SolutionFile)))
                {
                    return dir.FullName;
                }
            }
        }

        // Not inside the repository: relative paths are taken from the current folder.
        return Environment.CurrentDirectory;
    }
}
