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
    /// Write an <see cref="ImagePath"/> image with no "&lt;image&gt;.sha256". Only --allow-unverified sets it, never
    /// imager.json, so skipping the check is a per-run choice. Recorded in each card's provenance.json.
    /// </summary>
    [JsonIgnore]
    public bool AllowUnverifiedImage { get; set; } = false;

    /// <summary>
    /// The GitHub repository ("owner/name") whose releases hold the prebuilt Video Loop image (Raspberry Pi OS with
    /// mpv and the player already installed). Used when <see cref="ImagePath"/> is empty.
    /// </summary>
    public string ImageRepository { get; set; } = ReleaseImage.DefaultRepository;

    /// <summary>
    /// Pin one release of <see cref="ImageRepository"/> by tag (e.g. "image-v1.2.0") so a whole batch gets the same
    /// image. Empty = newest published release. May be a prerelease. Not combinable with <see cref="ImagePath"/>.
    /// </summary>
    public string ImageTag { get; set; } = "";

    /// <summary>
    /// Where downloaded images are kept. Relative paths start at the repository root, so by default everything the
    /// imager writes on this PC stays under the git-ignored out/ folder.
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
    /// Install unattended-upgrades. Needs network and <see cref="ReadOnlyOverlay"/> false (with the overlay, updates
    /// go to RAM and are lost at each restart); the combination is refused by <see cref="Check"/>.
    /// </summary>
    public bool AutoUpdates { get; set; } = false;

    /// <summary>
    /// After first boot, switch on the read-only overlay: root writes go to RAM, protecting the card from wear and
    /// power-cut corruption. The boot partition stays writable. False writes videoloop/no-overlay.txt for firstboot.sh.
    /// </summary>
    public bool ReadOnlyOverlay { get; set; } = true;

    /// <summary>
    /// Show a plain loading screen until the video starts instead of the rainbow square, the Raspberry logos and the
    /// scrolling boot text. False boots with text and no loading screen. The loading screen is part of the image; an
    /// older image without it only has the logos and most of the text hidden.
    /// </summary>
    public bool QuietBoot { get; set; } = true;

    /// <summary>Switch Bluetooth off (nothing here uses it, and it frees the good UART).</summary>
    public bool DisableBluetooth { get; set; } = true;

    /// <summary>
    /// Let the Pi's firmware switch a fan on and off by temperature (the gpio-fan overlay in config.txt). Harmless on
    /// a Pi without a fan, so on by default.
    /// </summary>
    public bool FanControl { get; set; } = true;

    /// <summary>
    /// The BCM GPIO pin that switches the fan. 12 = the NComputing RX420 case fan board; the official Raspberry Pi 4
    /// case fan uses 14.
    /// </summary>
    public int FanGpioPin { get; set; } = 12;

    /// <summary>
    /// The fan switches on at this temperature in °C (default 70) and off again about 10 °C lower, so near 60 °C (the
    /// overlay's default hysteresis).
    /// </summary>
    public int FanOnTemperatureC { get; set; } = 70;

    /// <summary>
    /// Spin the fan at full speed for 5 s at every boot, just before the video starts, to show it works. False writes
    /// videoloop/no-fan-self-test.txt for the image's fan-selftest.sh. Does nothing without <see cref="FanControl"/>.
    /// </summary>
    public bool FanSelfTest { get; set; } = true;

    /// <summary>
    /// A button on this pin, held to ground, shuts the Pi down cleanly (the gpio-shutdown overlay in config.txt).
    /// Harmless without a button, so on by default.
    /// </summary>
    public bool ShutdownButton { get; set; } = true;

    /// <summary>
    /// The BCM GPIO pin of the shutdown button. 3 = the NComputing RX420 case power button (not yet confirmed on the
    /// hardware). GPIO 3 is the only pin that can also wake a halted Pi 4; it is I2C SCL, so it clashes with I2C.
    /// </summary>
    public int ShutdownButtonGpioPin { get; set; } = 3;

    /// <summary>BCM GPIO 2 to 27: the GPIO pins on the 40-pin header (0 and 1 are reserved for the HAT EEPROM).</summary>
    public const int MinGpioPin = 2;

    /// <inheritdoc cref="MinGpioPin"/>
    public const int MaxGpioPin = 27;

    /// <summary>40 °C: lower would run the fan almost all the time on a Pi at idle.</summary>
    public const int MinFanOnTemperatureC = 40;

    /// <summary>85 °C: the Pi 4 starts throttling at about 80-85 °C, so higher would be too late.</summary>
    public const int MaxFanOnTemperatureC = 85;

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

        // The pin and temperature only matter when the fan overlay is written.
        if (FanControl && (FanGpioPin < MinGpioPin || FanGpioPin > MaxGpioPin))
        {
            throw new InvalidOperationException(
                $"FanGpioPin is {FanGpioPin}, but it must be a BCM GPIO pin from {MinGpioPin} to {MaxGpioPin}. " +
                "The NComputing RX420 case uses 12, the official Raspberry Pi 4 case fan 14. " +
                "Set FanControl to false (or pass --no-fan) for no fan control.");
        }

        if (FanControl && (FanOnTemperatureC < MinFanOnTemperatureC || FanOnTemperatureC > MaxFanOnTemperatureC))
        {
            throw new InvalidOperationException(
                $"FanOnTemperatureC is {FanOnTemperatureC}, but it must be from {MinFanOnTemperatureC} to {MaxFanOnTemperatureC} °C " +
                $"(the default is {new ImagerSettings().FanOnTemperatureC}).");
        }

        if (ShutdownButton && (ShutdownButtonGpioPin < MinGpioPin || ShutdownButtonGpioPin > MaxGpioPin))
        {
            throw new InvalidOperationException(
                $"ShutdownButtonGpioPin is {ShutdownButtonGpioPin}, but it must be a BCM GPIO pin from {MinGpioPin} to {MaxGpioPin}. " +
                "The default 3 is the only pin that can also wake a halted Pi. " +
                "Set ShutdownButton to false (or pass --no-shutdown-button) for no shutdown button.");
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
    /// Reads settings from a JSON file. Unknown keys (usually typos or wrong case) get a warning rather than being
    /// silently ignored; keys starting with "//" are comments.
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
    /// Top-level keys that do not name a setting, in file order, compared case-sensitively like the JSON reader.
    /// "//" comment keys are skipped; [JsonIgnore] properties count as unknown so they warn too.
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
