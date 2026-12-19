using System.Text.Json;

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
    /// A local .img or .img.xz to write instead of downloading. Leave empty to download the latest
    /// Raspberry Pi OS Lite 64-bit (cached, and checked against the SHA-256 that Raspberry Pi publishes).
    /// </summary>
    public string ImagePath { get; set; } = "";

    /// <summary>Where downloaded images are kept, so a second card does not download again.</summary>
    public string CacheFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoLoopImager");

    /// <summary>
    /// Put mpv and every package it needs on the card, so the first boot installs them with no network.
    /// When false the Pi downloads them with apt on first boot, which needs Wi-Fi or Ethernet.
    /// </summary>
    public bool BundlePackages { get; set; } = true;

    /// <summary>Read the whole card back after writing and compare its SHA-256 with the image's.</summary>
    public bool VerifyAfterWrite { get; set; } = true;

    // ---------------------------------------------------------------- what goes on the card

    /// <summary>
    /// The folder made by deploy\publish.ps1. Only the built VideoLoopHost is taken from it; the scripts come from deploy/.
    /// Relative paths are taken from the repository root, found by walking up from the current folder.
    /// </summary>
    public string PublishFolder { get; set; } = "artifacts/pi";

    /// <summary>The video to loop. Any format mpv plays; it is installed on the Pi as /opt/videoloop/video.mkv.</summary>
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

    /// <summary>Install unattended-upgrades so security fixes install by themselves.</summary>
    public bool AutoUpdates { get; set; } = false;

    /// <summary>Hide the rainbow square, the Raspberry logos and the scrolling boot text.</summary>
    public bool QuietBoot { get; set; } = true;

    /// <summary>Switch Bluetooth off (nothing here uses it, and it frees the good UART).</summary>
    public bool DisableBluetooth { get; set; } = true;

    /// <summary>
    /// Disks bigger than this are never offered, so an external backup drive cannot be picked by mistake.
    /// 64 GB comfortably covers SD cards bought for a Pi; raise it if you use a bigger card.
    /// </summary>
    public int MaxDiskSizeGb { get; set; } = 64;

    // ---------------------------------------------------------------- loading and saving

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>Reads settings from a JSON file; unknown keys (such as "//" comments) are ignored.</summary>
    public static ImagerSettings Load(string path)
    {
        return JsonSerializer.Deserialize<ImagerSettings>(File.ReadAllText(path), JsonOptions) ?? new ImagerSettings();
    }

    /// <summary>Writes the settings. They hold no secrets, so this is safe to keep on the PC.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
