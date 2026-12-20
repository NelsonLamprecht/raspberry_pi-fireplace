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
            // --aid=no tells mpv to ignore the clip's sound track entirely.
            player["ExtraArguments"] = new JsonArray("--aid=no");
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
        var config = new StringBuilder();
        if (s.QuietBoot)
        {
            // No rainbow square from the firmware at power-on.
            config.AppendLine("disable_splash=1");
        }

        if (s.DisableBluetooth)
        {
            config.AppendLine("dtoverlay=disable-bt");
        }

        if (config.Length > 0)
        {
            // Settings under [all] apply to every Pi model, whatever section the file ended in.
            var path = Path.Combine(root, "config.txt");
            var existing = File.ReadAllText(path).ReplaceLineEndings("\n").TrimEnd('\n');
            WriteText(path, existing + "\n\n# Added by the Video Loop imager\n[all]\n" + config.ToString().ReplaceLineEndings("\n"));
        }

        // Always: keep Raspberry Pi OS's legacy first-boot user wizard (userconfig.service) from ever starting.
        // Our cloud-init user-data already creates the account, so the wizard has nothing to do; left alone it
        // prompts on tty1, and every attempt to stop it from cloud-init came too late (systemd had already
        // queued it) and printed a red "[FAILED] Failed to start userconfig.service" on a real Pi.
        // systemd.mask= on the kernel command line is applied by systemd's generators before any unit starts,
        // so the wizard is never queued and nothing is printed. firstboot.sh also masks it on disk for later boots.
        var options = new List<string> { "systemd.mask=userconfig.service" };
        if (s.QuietBoot)
        {
            // quiet + loglevel=3: only errors on screen. logo.nologo: no raspberries. vt.global_cursor_default=0:
            // no blinking cursor before mpv takes the screen. consoleblank=0: never blank the screen.
            options.AddRange(["quiet", "loglevel=3", "logo.nologo", "vt.global_cursor_default=0", "consoleblank=0"]);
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
        // 1 MB on top for the small generated files and FAT32's per-file overhead.
        return Files.Sum(f => new FileInfo(f.Source).Length) + 1_000_000;
    }
}
