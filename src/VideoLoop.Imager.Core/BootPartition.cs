using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VideoLoop.Imager;

/// <summary>
/// After the image is written, the card's small FAT32 boot partition is mounted (it is the only one Windows
/// and macOS can write; the main partition is ext4). Everything the first boot needs goes there: the
/// cloud-init files at the top, and the player files in a "videoloop" folder that firstboot.sh installs
/// from and then cleans up.
/// </summary>
public static class BootPartition
{
    /// <summary>
    /// The marker file in the "videoloop" folder that tells firstboot.sh not to switch on the read-only overlay
    /// file system (see <see cref="ImagerSettings.ReadOnlyOverlay"/>).
    /// </summary>
    public const string NoOverlayFile = "no-overlay.txt";

    /// <summary>
    /// The marker file in the "videoloop" folder that tells the image's fan-selftest.sh not to spin the fan at boot
    /// (see <see cref="ImagerSettings.FanSelfTest"/>).
    /// </summary>
    public const string NoFanSelfTestFile = "no-fan-self-test.txt";

    /// <summary>The card's provenance record in the "videoloop" folder (see <see cref="Provenance"/>).</summary>
    public const string ProvenanceFile = "provenance.json";

    /// <summary>Text files the Pi reads must have Linux line endings, or bash and systemd choke on the "\r".</summary>
    private static readonly string[] TextExtensions = [".sh", ".service", ".conf", ".json", ".txt"];

    /// <summary>True when the folder is a Raspberry Pi boot partition: cmdline.txt and config.txt are on every one.</summary>
    public static bool Looks(string folder)
    {
        return File.Exists(Path.Combine(folder, "cmdline.txt")) && File.Exists(Path.Combine(folder, "config.txt"));
    }

    /// <summary>Copies the player files, writes the cloud-init files and applies the boot options.</summary>
    public static void Prepare(string root, ImagerSettings s, CardAnswers answers, Payload payload)
    {
        var folder = Path.Combine(root, CloudInit.PayloadFolder);
        Directory.CreateDirectory(folder);

        // Check the space first: running out half way leaves a card that boots into a broken install.
        var needed = payload.TotalBytes();
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (needed > free)
        {
            throw new IOException(
                $"The boot partition has {free / 1e6:0} MB free but the player files need {needed / 1e6:0} MB.");
        }

        foreach (var (source, name) in payload.Files)
        {
            CopyFile(source, Path.Combine(folder, name));
        }

        WriteText(Path.Combine(folder, "appsettings.json"), AppSettings(payload.HostAppSettings, s));
        WriteText(Path.Combine(folder, "asound.conf"), AsoundConf(s));

        // firstboot.sh switches on the read-only overlay unless this file is there. Removed again when the
        // setting is on, so a card prepared twice follows the latest choice.
        var noOverlay = Path.Combine(folder, NoOverlayFile);
        if (s.ReadOnlyOverlay)
        {
            File.Delete(noOverlay);
        }
        else
        {
            WriteText(noOverlay, "Present: Video Loop's first boot leaves the root file system writable (no read-only overlay).\nDelete this file before the first boot to switch the overlay on.\n");
        }

        // Read at every boot by fan-selftest.sh, so it can also be deleted or added later on a PC. Removed when the
        // setting is on, like the overlay marker.
        var noFanSelfTest = Path.Combine(folder, NoFanSelfTestFile);
        if (s.FanSelfTest)
        {
            File.Delete(noFanSelfTest);
        }
        else
        {
            WriteText(noFanSelfTest, "Present: Video Loop does not spin the fan for 5 s at boot (fan self-test off).\nDelete this file to switch the test on again.\n");
        }

        WriteText(Path.Combine(root, "user-data"), CloudInit.UserData(s, answers));
        WriteText(Path.Combine(root, "meta-data"), CloudInit.MetaData(answers));
        var network = CloudInit.NetworkConfig(s, answers);
        if (network is not null)
        {
            WriteText(Path.Combine(root, "network-config"), network);
        }

        ApplyBootOptions(root, s);
    }

    /// <summary>
    /// The host's own appsettings.json from src/VideoLoop.Host, with the player settings from imager.json
    /// laid over it, so every other setting keeps its tested default.
    /// </summary>
    private static string AppSettings(string hostAppSettings, ImagerSettings s)
    {
        var json = JsonNode.Parse(File.ReadAllText(hostAppSettings), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!.AsObject();
        var player = json["Player"] as JsonObject ?? new JsonObject();
        json["Player"] = player;
        player["AudioDevice"] = $"alsa/hdmi:CARD=vc4hdmi{s.HdmiPort},DEV=0";

        // mpv's volume runs 0-100 (higher boosts and distorts), so keep it inside that.
        player["Volume"] = Math.Clamp(s.Volume, 0, 100);
        if (!s.Audio)
        {
            // --aid=no tells mpv to ignore the clip's sound track entirely. Added to the host's own arguments,
            // which the picture needs (--gpu-context=drm).
            if (player["ExtraArguments"] is JsonArray extraArguments)
            {
                extraArguments.Add((JsonNode)"--aid=no");
            }
            else
            {
                player["ExtraArguments"] = new JsonArray("--aid=no");
            }
        }

        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Same as deploy/asound.conf, pointing at the chosen HDMI socket.</summary>
    private static string AsoundConf(ImagerSettings s)
    {
        return $$"""
            # Written by the Video Loop imager: all ALSA sound goes to HDMI {{s.HdmiPort}}.
            pcm.!default {
                type plug
                slave.pcm "hdmi:CARD=vc4hdmi{{s.HdmiPort}},DEV=0"
            }
            ctl.!default {
                type hw
                card vc4hdmi{{s.HdmiPort}}
            }

            """;
    }

    /// <summary>
    /// config.txt is the Pi firmware's settings file; cmdline.txt is the Linux kernel's command line and
    /// must stay a single line.
    /// </summary>
    private static void ApplyBootOptions(string root, ImagerSettings s)
    {
        // Settings under [all] apply to every Pi model, whatever section the file ended in. The imager's blocks are
        // taken out first and put back last, in the order auto-detect, boot options, shutdown, fan, so a card prepared
        // twice still has exactly one of each, at the end.
        var path = Path.Combine(root, "config.txt");
        var text = WithoutLegacyBootOptions(File.ReadAllText(path));
        text = WithoutBlock(text, AutoDetectBlockStart, AutoDetectBlockEnd, null);
        text = WithoutSettings(text, AutoDetectKeys);
        text = WithoutBlock(text, BootOptionsBlockStart, BootOptionsBlockEnd, null);
        text = WithoutBlock(text, FanBlockStart, FanBlockEnd, s.FanControl ? FanOverlay : null);
        text = WithoutBlock(text, ShutdownBlockStart, ShutdownBlockEnd, s.ShutdownButton ? ShutdownOverlay : null);
        text = text.TrimEnd('\n') + "\n";
        text += "\n" + AutoDetectBlock();
        var bootOptions = BootOptionsBlock(s);
        if (bootOptions is not null)
        {
            text += "\n" + bootOptions;
        }

        if (s.ShutdownButton)
        {
            text += "\n" + ShutdownBlock(s);
        }

        if (s.FanControl)
        {
            text += "\n" + FanBlock(s);
        }

        WriteText(path, text);

        // Always mask Raspberry Pi OS's first-boot user wizard (cloud-init already creates the account). Masking
        // from cloud-init is too late (already queued, red "[FAILED]" on screen); systemd.mask= on the kernel
        // command line applies before any unit starts. firstboot.sh also masks it on disk for later boots.
        var options = new List<string> { "systemd.mask=userconfig.service" };
        if (s.QuietBoot)
        {
            // quiet + loglevel=3: only errors on screen. logo.nologo: no raspberries. vt.global_cursor_default=0:
            // no blinking cursor before mpv takes the screen. consoleblank=0: never blank the screen.
            options.AddRange(["quiet", "loglevel=3", "logo.nologo", "vt.global_cursor_default=0", "consoleblank=0"]);
            // splash: show the image's loading screen (Plymouth) until the video starts. cmdline.txt also has a serial
            // console, for which Plymouth would fall back to plain text; plymouth.ignore-serial-consoles prevents that.
            options.AddRange(["splash", "plymouth.ignore-serial-consoles"]);
        }

        // cmdline.txt must stay one line; an option already there (a card prepared twice) is not added again.
        var cmdlinePath = Path.Combine(root, "cmdline.txt");
        var line = File.ReadAllText(cmdlinePath).ReplaceLineEndings(" ").Trim();
        foreach (var option in options)
        {
            if (!line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(option))
            {
                line += " " + option;
            }
        }

        WriteText(cmdlinePath, line + "\n");
    }

    /// <summary>First line of the imager's camera / display auto-detect block in config.txt.</summary>
    public const string AutoDetectBlockStart = "# videoloop: auto-detect off";

    /// <summary>Last line of the imager's camera / display auto-detect block in config.txt.</summary>
    public const string AutoDetectBlockEnd = "# videoloop: end auto-detect off";

    /// <summary>The firmware's auto-detect settings; stock Raspberry Pi OS sets both to 1.</summary>
    private static readonly string[] AutoDetectKeys = ["camera_auto_detect", "display_auto_detect"];

    /// <summary>First line of the imager's quiet boot / Bluetooth block in config.txt.</summary>
    public const string BootOptionsBlockStart = "# videoloop: boot options";

    /// <summary>Last line of the imager's quiet boot / Bluetooth block in config.txt.</summary>
    public const string BootOptionsBlockEnd = "# videoloop: end boot options";

    /// <summary>Header of the unmarked section earlier imager versions appended on every run.</summary>
    private const string LegacyBootOptionsHeader = "# Added by the Video Loop imager";

    /// <summary>The only lines earlier imager versions wrote under <see cref="LegacyBootOptionsHeader"/>.</summary>
    private static readonly string[] LegacyBootOptionLines = ["disable_splash=1", "dtoverlay=disable-bt"];

    /// <summary>First line of the imager's fan block in config.txt.</summary>
    public const string FanBlockStart = "# videoloop: fan control";

    /// <summary>Last line of the imager's fan block in config.txt.</summary>
    public const string FanBlockEnd = "# videoloop: end fan control";

    /// <summary>First line of the imager's shutdown button block in config.txt.</summary>
    public const string ShutdownBlockStart = "# videoloop: shutdown button";

    /// <summary>Last line of the imager's shutdown button block in config.txt.</summary>
    public const string ShutdownBlockEnd = "# videoloop: end shutdown button";

    private const string FanOverlay = "gpio-fan";

    private const string ShutdownOverlay = "gpio-shutdown";

    /// <summary>
    /// The fan block for config.txt: the firmware's gpio-fan overlay switches the pin high above the temperature
    /// and low again 10 °C below it.
    /// </summary>
    internal static string FanBlock(ImagerSettings s)
    {
        // The overlay takes the temperature in millidegrees Celsius (70 °C = 70000).
        var milliDegrees = s.FanOnTemperatureC * 1000;
        return $"{FanBlockStart}\n[all]\ndtoverlay={FanOverlay},gpiopin={s.FanGpioPin},temp={milliDegrees}\n{FanBlockEnd}\n";
    }

    /// <summary>
    /// The auto-detect block for config.txt, always written: the firmware does not look for a camera or a DSI display
    /// and load overlays for them. The player uses neither; HDMI is not affected.
    /// </summary>
    internal static string AutoDetectBlock()
    {
        // 0 = off.
        var lines = string.Concat(AutoDetectKeys.Select(key => $"{key}=0\n"));
        return $"{AutoDetectBlockStart}\n[all]\n{lines}{AutoDetectBlockEnd}\n";
    }

    /// <summary>The quiet boot and Bluetooth block for config.txt, or null when both options are off.</summary>
    internal static string? BootOptionsBlock(ImagerSettings s)
    {
        var lines = new StringBuilder();
        if (s.QuietBoot)
        {
            // No rainbow square from the firmware at power-on.
            lines.Append("disable_splash=1\n");
        }

        if (s.DisableBluetooth)
        {
            lines.Append("dtoverlay=disable-bt\n");
        }

        if (lines.Length == 0)
        {
            return null;
        }

        return $"{BootOptionsBlockStart}\n[all]\n{lines}{BootOptionsBlockEnd}\n";
    }

    /// <summary>
    /// The shutdown button block for config.txt: the gpio-shutdown overlay shuts down cleanly when the pin is pulled
    /// low. Its defaults (active_low=1, gpio_pull=up) suit a button to ground. On GPIO 3 a press also wakes a halted Pi.
    /// </summary>
    internal static string ShutdownBlock(ImagerSettings s)
    {
        return $"{ShutdownBlockStart}\n[all]\ndtoverlay={ShutdownOverlay},gpio_pin={s.ShutdownButtonGpioPin}\n{ShutdownBlockEnd}\n";
    }

    /// <summary>
    /// config.txt with Linux line endings and without the imager's block between <paramref name="start"/> and
    /// <paramref name="end"/> from an earlier run. With <paramref name="replacedOverlay"/>, other dtoverlay lines
    /// for that overlay go too, so the new block replaces them instead of adding a second one.
    /// </summary>
    internal static string WithoutBlock(string config, string start, string end, string? replacedOverlay)
    {
        var kept = new List<string>();
        var inBlock = false;
        foreach (var line in config.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed == start)
            {
                inBlock = true;
                continue;
            }

            if (inBlock)
            {
                if (trimmed == end)
                {
                    inBlock = false;
                }

                continue;
            }

            if (replacedOverlay is not null && IsOverlayLine(trimmed, replacedOverlay))
            {
                continue;
            }

            kept.Add(line);
        }

        return string.Join("\n", kept);
    }

    /// <summary>
    /// config.txt without the unmarked sections earlier imager versions appended on every run: the header line, the
    /// "[all]" right after it and the known lines that follow. The same lines anywhere else are left alone.
    /// </summary>
    internal static string WithoutLegacyBootOptions(string config)
    {
        var lines = config.ReplaceLineEndings("\n").Split('\n');
        var kept = new List<string>();
        var i = 0;
        while (i < lines.Length)
        {
            if (lines[i].Trim() != LegacyBootOptionsHeader)
            {
                kept.Add(lines[i]);
                i++;
                continue;
            }

            // The old section started with a blank line; drop it too so no gap is left behind.
            if (kept.Count > 0 && kept[^1].Trim().Length == 0)
            {
                kept.RemoveAt(kept.Count - 1);
            }

            i++;
            if (i < lines.Length && lines[i].Trim() == "[all]")
            {
                i++;
            }

            while (i < lines.Length && LegacyBootOptionLines.Contains(lines[i].Trim()))
            {
                i++;
            }
        }

        return string.Join("\n", kept);
    }

    /// <summary>
    /// config.txt with Linux line endings and without any active "key=value" line for <paramref name="keys"/>, in
    /// whatever section it is. Commented-out lines and longer names are kept.
    /// </summary>
    internal static string WithoutSettings(string config, string[] keys)
    {
        // Text before the first "=" is the key.
        var kept = config.ReplaceLineEndings("\n").Split('\n').Where(line => !keys.Contains(line.Split('=')[0].Trim()));
        return string.Join("\n", kept);
    }

    /// <summary>True for "dtoverlay=&lt;overlay&gt;" with or without parameters (",gpiopin=..."), not for longer names.</summary>
    private static bool IsOverlayLine(string trimmed, string overlay)
    {
        var compact = trimmed.Replace(" ", "", StringComparison.Ordinal);
        return compact == $"dtoverlay={overlay}" || compact.StartsWith($"dtoverlay={overlay},", StringComparison.Ordinal);
    }

    /// <summary>
    /// Writes the card's provenance record to videoloop/provenance.json. firstboot.sh copies it to
    /// /opt/videoloop/provenance.json; this copy stays on the boot partition so it can be read on a PC.
    /// </summary>
    public static void WriteProvenance(string root, string json)
    {
        var folder = Path.Combine(root, CloudInit.PayloadFolder);
        Directory.CreateDirectory(folder);
        WriteText(Path.Combine(folder, ProvenanceFile), json);
    }

    private static void CopyFile(string source, string target)
    {
        if (TextExtensions.Contains(Path.GetExtension(source), StringComparer.OrdinalIgnoreCase))
        {
            WriteText(target, File.ReadAllText(source));
        }
        else
        {
            File.Copy(source, target, overwrite: true);
        }
    }

    /// <summary>Writes UTF-8 without a byte-order mark and with Linux (LF) line endings.</summary>
    private static void WriteText(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}

/// <summary>The files that go into the "videoloop" folder on the boot partition.</summary>
/// <param name="Files">Source file and the name it gets on the card: the video.</param>
/// <param name="HostAppSettings">The host's appsettings.json (src/VideoLoop.Host) the card's copy is based on.</param>
public sealed record Payload(IReadOnlyList<(string Source, string Name)> Files, string HostAppSettings)
{
    public long TotalBytes()
    {
        // 1 MB headroom for the small generated files and FAT32's per-file cluster overhead.
        return Files.Sum(f => new FileInfo(f.Source).Length) + 1_000_000;
    }
}
