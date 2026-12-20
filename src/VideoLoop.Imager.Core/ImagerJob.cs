namespace VideoLoop.Imager;

/// <summary>
/// The steps the command-line tool runs: prepare everything that does not touch a card (check the per-card
/// files, get the prebuilt Video Loop image, which already holds mpv and the player), then write one card at a
/// time and add only that card's files: the first-boot script, the video and the generated settings.
/// </summary>
public sealed class ImagerJob(ImagerSettings settings)
{
    /// <summary>The solution file marks the repository root, which relative paths in the settings start from.</summary>
    private const string SolutionFile = "VideoLoop.slnx";

    /// <summary>
    /// Scripts copied straight from the repository's deploy/ folder. Only the first-boot script: the player
    /// program, its service and mpv are already in the image.
    /// </summary>
    private static readonly string[] RequiredDeployFiles = ["firstboot.sh"];

    /// <summary>Name the video gets on the card; firstboot.sh copies it to /opt/videoloop/video.mkv.</summary>
    private const string VideoNameOnCard = "video.mkv";

    public ImagerSettings Settings { get; } = settings;

    public OsImageInfo? Image { get; private set; }

    public Payload? Payload { get; private set; }

    /// <summary>Checks the files and downloads (or finds) the OS image. Touches no disk.</summary>
    public async Task PrepareAsync(CancellationToken cancel)
    {
        Payload = BuildPayload();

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
        if (Image is null || Payload is null)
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
        using (var source = OsImage.OpenUncompressed(Image))
        using (var layout = new ExpandedImage(source, Payload.TotalBytes() + BootHeadroomBytes))
        {
            // The stock boot partition (about 512 MB) is too small for the video, so it is made bigger on the way.
            if (layout.AddedBytes > 0)
            {
                Report.Message($"Enlarging the boot partition by {layout.AddedBytes / 1_048_576} MiB to fit the player files.");
            }

            var imageBytes = Image.ExtractSize == 0 ? 0 : Image.ExtractSize + layout.AddedBytes;
            if (imageBytes > disk.SizeBytes)
            {
                throw new InvalidOperationException($"The image needs {imageBytes / 1e9:0.0} GB but the card is {disk.SizeBytes / 1e9:0.0} GB.");
            }

            (sha, length) = platform.Write(disk, layout, imageBytes, cancel);
            sourceSha = layout.SourceSha256;
        }

        if (Image.ExtractSha256 is not null && sourceSha != Image.ExtractSha256)
        {
            throw new InvalidDataException("The image decompressed to different bytes than were published. Delete the cached image and try again.");
        }

        if (Settings.VerifyAfterWrite)
        {
            if (platform.ReadBackSha256(disk, length, cancel) != sha)
            {
                throw new IOException("The card does not read back what was written. It may be failing; try another card.");
            }

            Report.Message("Verified: the card matches the image.");
        }

        var boot = platform.MountBootPartition(disk, Settings);
        BootPartition.Prepare(boot, Settings, answers, Payload);
        platform.Eject(disk, boot);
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
        var deploy = Path.Combine(root, "deploy");
        var hostSource = Path.Combine(root, "src", "VideoLoop.Host");
        var video = Path.GetFullPath(Settings.VideoPath, root);

        // The script comes from deploy/ in the repository, so the card always gets the current one.
        foreach (var name in RequiredDeployFiles)
        {
            var path = Path.Combine(deploy, name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"{name} is missing from the repository: {path}", path);
            }
        }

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
        // is in this list.
        var files = RequiredDeployFiles
            .Select(n => (Path.Combine(deploy, n), n))
            .Append((video, VideoNameOnCard))
            .ToList();
        return new Payload(files, appSettings);
    }

    private static string FindRepositoryRoot()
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
