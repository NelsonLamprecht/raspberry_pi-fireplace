namespace VideoLoop.Imager;

/// <summary>
/// The steps both the command-line tool and the GUI run: prepare everything that does not touch a card
/// (check files, get the OS image, bundle packages), then write and set up one card at a time.
/// </summary>
public sealed class ImagerJob(ImagerSettings settings)
{
    /// <summary>The solution file marks the repository root, which relative paths in the settings start from.</summary>
    private const string SolutionFile = "VideoLoop.slnx";

    /// <summary>Files from the publish folder the Pi cannot do without.</summary>
    private static readonly string[] RequiredPublishFiles = ["VideoLoopHost", "install.sh", "videoloop.service", "asound.conf"];

    /// <summary>Name the video gets on the card; install.sh installs it as /opt/videoloop/video.mkv.</summary>
    private const string VideoNameOnCard = "video.mkv";

    public ImagerSettings Settings { get; } = settings;

    public OsImageInfo? Image { get; private set; }

    public Payload? Payload { get; private set; }

    /// <summary>Checks the files, downloads (or finds) the OS image and the packages. Touches no disk.</summary>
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

        if (Settings.BundlePackages)
        {
            var debFolder = Path.Combine(Settings.CacheFolder, "bundle");
            if (Directory.Exists(debFolder))
            {
                Directory.Delete(debFolder, recursive: true);
            }

            await OfflinePackages.FetchAsync(Settings.CacheFolder, debFolder, cancel);
            Payload = Payload with { DebFolder = debFolder };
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
            throw new InvalidDataException("The image decompressed to different bytes than Raspberry Pi published. Delete the cached image and try again.");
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
        Report.Message("The first boot takes a few minutes: it sets itself up, installs the player, then the video starts.");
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
        var publish = Path.GetFullPath(Settings.PublishFolder, root);
        var video = Path.GetFullPath(Settings.VideoPath, root);
        foreach (var name in RequiredPublishFiles)
        {
            if (!File.Exists(Path.Combine(publish, name)))
            {
                throw new FileNotFoundException($"{name} is missing from {publish}. Build it first with deploy/publish.ps1 (or publish.sh).");
            }
        }

        if (!File.Exists(video))
        {
            throw new FileNotFoundException($"Video not found: {video}");
        }

        // firstboot.sh is copied by the publish scripts; fall back to the repository's copy.
        var firstBoot = Path.Combine(publish, "firstboot.sh");
        if (!File.Exists(firstBoot))
        {
            firstBoot = Path.Combine(root, "deploy", "firstboot.sh");
        }

        if (!File.Exists(firstBoot))
        {
            throw new FileNotFoundException("firstboot.sh not found in the publish folder or deploy/.");
        }

        var appSettings = Path.Combine(publish, "appsettings.json");
        if (!File.Exists(appSettings))
        {
            appSettings = Path.Combine(root, "src", "VideoLoop.Host", "appsettings.json");
        }

        // asound.conf and appsettings.json are generated from the settings, so only the rest is copied.
        var files = RequiredPublishFiles
            .Where(n => n != "asound.conf")
            .Select(n => (Path.Combine(publish, n), n))
            .Append((firstBoot, "firstboot.sh"))
            .Append((video, VideoNameOnCard))
            .ToList();
        return new Payload(files, appSettings, null);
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
