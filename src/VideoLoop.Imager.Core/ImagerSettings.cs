using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoLoop.Imager;

/// <summary>
/// Everything the imager needs to know that is the same for every card. Read from imager.json (copy
/// imager.example.json and edit it). Secrets are deliberately NOT here: the Wi-Fi password and the optional
/// login password are typed in at run time and only ever written to the SD card, never to a file on the PC.
/// </summary>
public sealed class ImagerSettings
{
    // ---------------------------------------------------------------- OS image

    /// <summary>
    /// The image to write: a local .img/.img.xz path or an https:// URL; empty = newest videoloop image from
    /// <see cref="ImageRepository"/>'s GitHub releases (cached, and checked against the .sha256 published with it).
    /// A local file or URL must have a "&lt;image&gt;.sha256" next to it unless <see cref="AllowUnverifiedImage"/>.
    /// </summary>
    public string ImagePath { get; set; } = "";

    /// <summary>
    /// Write an <see cref="ImagePath"/> image that has no "&lt;image&gt;.sha256" to check it against. Set only by
    /// the --allow-unverified option, never from imager.json, so skipping the check is always a choice made for
    /// one run and not a setting left behind. Recorded in each card's provenance.json (checks).
    /// </summary>
    [JsonIgnore]
    public bool AllowUnverifiedImage { get; set; } = false;

    /// <summary>
    /// The GitHub repository ("owner/name") whose releases hold the prebuilt Video Loop image (Raspberry Pi OS with
    /// mpv and the player already installed). Used when <see cref="ImagePath"/> is empty.
    /// </summary>
    public string ImageRepository { get; set; } = ReleaseImage.DefaultRepository;

    /// <summary>
    /// Pin one release of <see cref="ImageRepository"/> by its git tag (for example "image-v1.2.0"), so every card
    /// in a batch gets exactly the same image even if a newer release is published meanwhile. Empty = the newest
    /// published release. A pinned tag may be a prerelease (useful for testing an rc); it is an error if no
    /// release has that tag or the release has no image with a .sha256. Cannot be combined with
    /// <see cref="ImagePath"/>. The --image-tag option sets it.
    /// </summary>
    public string ImageTag { get; set; } = "";

    /// <summary>
    /// Where downloaded images are kept, so a second card does not download again. A relative path is taken from
    /// the repository root (the folder holding VideoLoop.slnx, found the same way as for <see cref="VideoPath"/>
    /// and the out/cards records; the current folder outside the repository). The default keeps the cache in
    /// out/cache next to out/cards, which git ignores, and never in the user profile, so everything the imager
    /// writes on this PC stays in one place that is easy to find, inspect and delete.
    /// </summary>
    public string CacheFolder { get; set; } = Path.Combine("out", "cache");

    /// <summary>Read the whole card back after writing and compare its SHA-256 with the image's.</summary>
    public bool VerifyAfterWrite { get; set; } = true;

    // ---------------------------------------------------------------- what goes on the card

    /// <summary>
    /// The video to loop. Any format mpv plays; it is installed on the Pi as /opt/videoloop/video.mkv.
    /// A relative path is taken from the repository root, found by walking up from the current folder.
    /// </summary>
    public string VideoPath { get; set; } = "video.mkv";

    // ---------------------------------------------------------------- identity

    /// <summary>
    /// Hostname pattern. {rand} becomes 4 random letters/digits (videoloop-k3x9) and {n} becomes the card number
    /// ("box-{n}" gives box-1, box-2, ...). A new name is suggested for every card; you can still type your own.
    /// </summary>
    public string HostnamePattern { get; set; } = "videoloop-{rand}";

    /// <summary>The login account created on first boot (the player itself runs as its own "videoloop" user).</summary>
    public string UserName { get; set; } = "pi";

    /// <summary>
    /// Ask for a password for <see cref="UserName"/>. When false the account has no password at all and you
    /// log in with the SSH key only. The password is stored on the card as a SHA-512 crypt hash, never plain.
    /// </summary>
    public bool AskForPassword { get; set; } = false;

    // ---------------------------------------------------------------- SSH

    public bool EnableSsh { get; set; } = true;

    /// <summary>
    /// Public key files to allow. "~" means your Windows profile folder. Missing files are skipped with a
    /// warning. Only the PUBLIC key (.pub) is ever read.
    /// </summary>
    public string[] SshPublicKeyFiles { get; set; } = ["~/.ssh/id_ed25519.pub", "~/.ssh/id_rsa.pub"];

    /// <summary>Allow SSH log-in with a password as well as with keys.</summary>
    public bool SshPasswordLogin { get; set; } = false;

    // ---------------------------------------------------------------- network

    /// <summary>Wi-Fi network name. Leave empty for wired Ethernet only.</summary>
    public string WifiSsid { get; set; } = "";

    /// <summary>
    /// Two-letter country code (ISO 3166). The Pi's Wi-Fi stays switched off until this is set, because it
    /// decides which channels and power levels are legal.
    /// </summary>
    public string WifiCountry { get; set; } = "US";

    /// <summary>Set to true for a network that does not broadcast its name.</summary>
    public bool WifiHidden { get; set; } = false;

    // ---------------------------------------------------------------- locale

    public string Timezone { get; set; } = "America/Chicago";

    public string KeyboardLayout { get; set; } = "us";

    // ---------------------------------------------------------------- player

    /// <summary>Which micro-HDMI socket the TV is on: 0 is the one next to the USB-C power socket, 1 the other.</summary>
    public int HdmiPort { get; set; } = 0;

    /// <summary>Send the video's sound to the TV over HDMI. False plays the video silently.</summary>
    public bool Audio { get; set; } = true;

    /// <summary>mpv volume, 0 to 100 (mpv allows up to 130, which distorts on most TVs).</summary>
    public int Volume { get; set; } = 60;

    // ---------------------------------------------------------------- system

    /// <summary>
    /// Install unattended-upgrades so security fixes install by themselves. Needs network, and only makes sense
    /// with <see cref="ReadOnlyOverlay"/> false: with the overlay on, every update is written to RAM and thrown away
    /// at the next restart, so the Pi would download the same updates again after every power-on and never keep
    /// one. The combination is refused (see <see cref="Check"/>).
    /// </summary>
    public bool AutoUpdates { get; set; } = false;

    /// <summary>
    /// After a successful first boot, switch on Raspberry Pi OS's read-only overlay file system: the root file
    /// system is mounted read-only and all writes go to RAM and are lost at power-off, which protects the SD
    /// card from wear and from corruption when the power is pulled. The boot partition stays writable. False
    /// writes videoloop/no-overlay.txt, which tells firstboot.sh to leave the root file system writable.
    /// </summary>
    public bool ReadOnlyOverlay { get; set; } = true;

    /// <summary>Hide the rainbow square, the Raspberry logos and the scrolling boot text.</summary>
    public bool QuietBoot { get; set; } = true;

    /// <summary>Switch Bluetooth off (nothing here uses it, and it frees the good UART).</summary>
    public bool DisableBluetooth { get; set; } = true;

    /// <summary>
    /// Disks bigger than this are never offered, so an external backup drive cannot be picked by mistake.
    /// 64 GB comfortably covers SD cards bought for a Pi; raise it if you use a bigger card.
    /// </summary>
    public int MaxDiskSizeGb { get; set; } = 64;

    // ---------------------------------------------------------------- checking

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> for settings that contradict each other, before anything is
    /// downloaded or written.
    /// </summary>
    public void Check()
    {
        if (AutoUpdates && ReadOnlyOverlay)
        {
            throw new InvalidOperationException(
                "AutoUpdates is true but so is ReadOnlyOverlay. Automatic updates need network, and with the read-only " +
                "overlay every update is written to RAM and lost at the next restart, so none would ever be kept. " +
                "Set AutoUpdates to false (the default), or set ReadOnlyOverlay to false to keep the root file system " +
                "writable and let updates stay.");
        }
    }

    // ---------------------------------------------------------------- loading and saving

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>
    /// Reads settings from a JSON file. A key that is not a setting is skipped with a warning: it is usually a
    /// typo ("Volumne"), wrong capitalisation ("volume"; names are case-sensitive) or a setting from an older
    /// version, and silently ignoring it would write cards with a default the user did not choose. Keys
    /// starting with "//" are comments and are skipped without a warning.
    /// </summary>
    public static ImagerSettings Load(string path)
    {
        var json = File.ReadAllText(path);
        foreach (var key in UnknownKeys(json))
        {
            Report.Warning($"{Path.GetFileName(path)}: '{key}' is not a setting and is ignored (names are case-sensitive; see imager.example.json).");
        }

        return JsonSerializer.Deserialize<ImagerSettings>(json, JsonOptions) ?? new ImagerSettings();
    }

    /// <summary>
    /// The top-level keys in <paramref name="json"/> that do not name a setting, in file order. Comment keys
    /// (starting with "//") are left out. Compared case-sensitively, exactly as the JSON reader matches them.
    /// Properties that are never read from the file ([JsonIgnore], such as <see cref="AllowUnverifiedImage"/>)
    /// count as unknown, so putting one in imager.json gives a warning instead of being silently ignored.
    /// </summary>
    public static IReadOnlyList<string> UnknownKeys(string json)
    {
        var known = typeof(ImagerSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var documentOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        using var document = JsonDocument.Parse(json, documentOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The settings file must hold one JSON object ({ ... }).");
        }

        return document.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .Where(name => !name.StartsWith("//", StringComparison.Ordinal) && !known.Contains(name))
            .ToList();
    }

    /// <summary>Writes the settings. They hold no secrets, so this is safe to keep on the PC.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
