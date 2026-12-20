namespace VideoLoop.Imager;

/// <summary>
/// The steps both the command-line tool and the GUI run: prepare everything that does not touch a card
/// (check files, get the OS image, bundle packages), then write and set up one card at a time.
/// </summary>
public sealed class ImagerJob(ImagerSettings settings)
{
    /// <summary>The solution file marks the repository root, which relative paths in the settings start from.</summary>
    private const string SolutionFile = "VideoLoop.slnx";

    /// <summary>
    /// Files taken from the publish folder. Only the built program: everything else in that folder is a copy of
    /// a source file, and a copy that is days old silently puts old scripts on the card (it happened: a stale
    /// firstboot.sh looked for loop.mp4 after the video had been renamed video.mkv, so nothing was installed).
    /// </summary>
    private static readonly string[] RequiredPublishFiles = ["VideoLoopHost"];

    /// <summary>
    /// Scripts copied straight from the repository's deploy/ folder. They are source files, not build output,
    /// so the repository's copy is always the current one.
    /// </summary>
    private static readonly string[] RequiredDeployFiles = ["install.sh", "videoloop.service", "firstboot.sh"];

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

            // The image's real package list, so the bundle holds exactly what apt on the Pi will need. Without it
            // (null) the bundle falls back to assuming the base system is complete and new enough, which failed on
            // a real Pi: mpv's dependencies needed newer versions of packages the image already had.
            var installed = await InstalledPackages.LoadAsync(Image, Settings.CacheFolder, cancel);
            await OfflinePackages.FetchAsync(Settings.CacheFolder, debFolder, installed, cancel);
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
        var deploy = Path.Combine(root, "deploy");
        var hostSource = Path.Combine(root, "src", "VideoLoop.Host");
        var video = Path.GetFullPath(Settings.VideoPath, root);

        // The built program is the one thing that has to come from the publish folder.
        foreach (var name in RequiredPublishFiles)
        {
            if (!File.Exists(Path.Combine(publish, name)))
            {
                throw new FileNotFoundException($"{name} is missing from {publish}. Build it first with deploy/publish.ps1 (or publish.sh).");
            }
        }

        // The scripts always come from deploy/, never from the publish folder, so an old build cannot
        // put old scripts on the card.
        foreach (var name in RequiredDeployFiles)
        {
            var path = Path.Combine(deploy, name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"{name} is missing from the repository: {path}", path);
            }
        }

        // publish only copies appsettings.json verbatim, so the source copy is the same file without the risk
        // of being out of date.
        var appSettings = Path.Combine(hostSource, "appsettings.json");
        if (!File.Exists(appSettings))
        {
            throw new FileNotFoundException($"appsettings.json is missing from the repository: {appSettings}", appSettings);
        }

        if (!File.Exists(video))
        {
            throw new FileNotFoundException($"Video not found: {video}");
        }

        WarnIfPublishIsStale(publish, hostSource);

        // asound.conf is generated from the settings and appsettings.json is rewritten from them, so neither
        // is in this list.
        var files = RequiredPublishFiles
            .Select(n => (Path.Combine(publish, n), n))
            .Concat(RequiredDeployFiles.Select(n => (Path.Combine(deploy, n), n)))
            .Append((video, VideoNameOnCard))
            .ToList();
        return new Payload(files, appSettings, null);
    }

    /// <summary>
    /// Warns when the host's source changed after the Pi program was last built. The program still comes from
    /// the publish folder, so a forgotten rebuild would put old player code on the card. Only a warning: the
    /// timestamps can be wrong (a fresh checkout touches every file) and the old build may be what is wanted.
    /// </summary>
    private static void WarnIfPublishIsStale(string publish, string hostSource)
    {
        if (!Directory.Exists(hostSource))
        {
            return;
        }

        var built = File.GetLastWriteTimeUtc(Path.Combine(publish, "VideoLoopHost"));
        var extensions = new[] { ".cs", ".csproj", ".json" };

        // bin/ and obj/ hold build output, which is always newer than the last publish and says nothing.
        var newer = Directory.EnumerateFiles(hostSource, "*", SearchOption.AllDirectories)
            .Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !IsUnderBuildOutput(Path.GetRelativePath(hostSource, f)))
            .FirstOrDefault(f => File.GetLastWriteTimeUtc(f) > built);
        if (newer is not null)
        {
            Report.Warning($"The Pi program in {publish} is older than its source ({Path.GetFileName(newer)} changed since). Run deploy/publish.ps1 (or publish.sh) again.");
        }
    }

    private static bool IsUnderBuildOutput(string relativePath)
    {
        var first = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return first.Equals("bin", StringComparison.OrdinalIgnoreCase) || first.Equals("obj", StringComparison.OrdinalIgnoreCase);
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
