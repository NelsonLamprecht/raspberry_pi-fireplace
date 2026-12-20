using System.Text;

namespace VideoLoop.Imager;

/// <summary>The answers that differ per card or are secret, collected at run time and never saved on the PC.</summary>
/// <param name="Hostname">Network name of this Pi.</param>
/// <param name="PasswordHash">SHA-512 crypt hash of the login password, or null for key-only log-in.</param>
/// <param name="SshKeys">Public keys allowed to log in.</param>
/// <param name="WifiPsk">The 64-hex-digit WPA2 key derived from the Wi-Fi password, or null for wired only.</param>
public sealed record CardAnswers(string Hostname, string? PasswordHash, IReadOnlyList<string> SshKeys, string? WifiPsk);

/// <summary>
/// Writes the three cloud-init files that Raspberry Pi OS Trixie reads from the boot partition on its first
/// boot: user-data (accounts, SSH, locale, what to run), network-config (Wi-Fi, in Netplan format) and
/// meta-data (an instance id; cloud-init only runs once per id). These are the same files the official
/// Raspberry Pi Imager writes. See https://www.raspberrypi.com/news/cloud-init-on-raspberry-pi-os/
/// </summary>
public static class CloudInit
{
    /// <summary>Where the boot partition is mounted on a running Trixie system.</summary>
    public const string BootMount = "/boot/firmware";

    /// <summary>The folder on the boot partition that carries the player files (see BootPartition).</summary>
    public const string PayloadFolder = "videoloop";

    /// <summary>Where deploy/build-image.sh installs the first-boot script inside the Video Loop image.</summary>
    public const string BakedFirstBootScript = "/opt/videoloop/firstboot.sh";

    public static string UserData(ImagerSettings s, CardAnswers a)
    {
        var y = new StringBuilder();

        // cloud-init ignores the file unless this is the very first line.
        y.AppendLine("#cloud-config");
        y.AppendLine($"hostname: {Quote(a.Hostname)}");
        y.AppendLine("manage_etc_hosts: true");
        y.AppendLine($"timezone: {Quote(s.Timezone)}");
        y.AppendLine("keyboard:");
        y.AppendLine("  model: pc105");
        y.AppendLine($"  layout: {Quote(s.KeyboardLayout)}");

        y.AppendLine("users:");
        y.AppendLine($"  - name: {Quote(s.UserName)}");
        // The same groups Raspberry Pi OS gives its first user, so sudo, audio, video and GPIO all work.
        y.AppendLine("    groups: users,adm,dialout,audio,netdev,video,plugdev,cdrom,games,input,gpio,spi,i2c,render,sudo");
        y.AppendLine("    shell: /bin/bash");
        if (a.PasswordHash is null)
        {
            // No password at all: the account can only be reached with an SSH key (or a keyboard plus sudo
            // rules, which need the password, so effectively SSH only). sudo works without a password.
            y.AppendLine("    lock_passwd: true");
            y.AppendLine("    sudo: ALL=(ALL) NOPASSWD:ALL");
        }
        else
        {
            y.AppendLine("    lock_passwd: false");
            y.AppendLine($"    passwd: {Quote(a.PasswordHash)}");
            y.AppendLine("    sudo: ALL=(ALL:ALL) ALL");
        }

        if (a.SshKeys.Count > 0)
        {
            y.AppendLine("    ssh_authorized_keys:");
            foreach (var key in a.SshKeys)
            {
                y.AppendLine($"      - {Quote(key)}");
            }
        }

        // enable_ssh is Raspberry Pi's own cloud-init option: it switches the SSH server on at first boot.
        y.AppendLine($"enable_ssh: {Bool(s.EnableSsh)}");
        y.AppendLine($"ssh_pwauth: {Bool(s.SshPasswordLogin && a.PasswordHash is not null)}");

        if (s.AutoUpdates)
        {
            // Only offered when the Pi has network. Security updates install by themselves overnight.
            y.AppendLine("packages:");
            y.AppendLine("  - unattended-upgrades");
        }

        // runcmd runs once, as root, at the end of the first boot. The image already holds mpv, the host, the
        // service and the first-boot script itself (baked in by deploy/build-image.sh, so the card runs the script
        // recorded in the image's manifest, not a copy from this PC). The script copies in the video and this
        // card's settings from the payload folder, then the video starts and starts again at every boot.
        //
        // An image built before the script was baked in has no /opt/videoloop/firstboot.sh. Rather than fail
        // silently inside cloud-init, say so on the screen and in firstboot-log.txt on the boot partition, the
        // same places firstboot.sh reports its own failures.
        var folder = $"{BootMount}/{PayloadFolder}";
        var command =
            $"if [ -f {BakedFirstBootScript} ]; then exec bash {BakedFirstBootScript} {folder}; fi; " +
            $"echo 'Video Loop first boot: FAILED - this image has no {BakedFirstBootScript}; write the card with a newer Video Loop image.' " +
            $"| tee {folder}/firstboot-log.txt /dev/tty1; exit 1";
        y.AppendLine("runcmd:");
        y.AppendLine($"  - [ bash, -c, {Quote(command)} ]");
        return y.ToString();
    }

    /// <summary>Netplan configuration for Wi-Fi, or null when the Pi will be wired.</summary>
    public static string? NetworkConfig(ImagerSettings s, CardAnswers a)
    {
        if (string.IsNullOrEmpty(s.WifiSsid) || a.WifiPsk is null)
        {
            return null;
        }

        var y = new StringBuilder();
        y.AppendLine("network:");
        y.AppendLine("  version: 2");
        y.AppendLine("  wifis:");
        // Raspberry Pi OS manages the network with NetworkManager; netplan hands this over to it.
        y.AppendLine("    renderer: NetworkManager");
        y.AppendLine("    wlan0:");
        y.AppendLine("      dhcp4: true");
        // optional: boot does not wait for Wi-Fi, so the video starts even if the router is off.
        y.AppendLine("      optional: true");
        y.AppendLine($"      regulatory-domain: {Quote(s.WifiCountry.ToUpperInvariant())}");
        y.AppendLine("      access-points:");
        y.AppendLine($"        {Quote(s.WifiSsid)}:");
        y.AppendLine($"          password: {Quote(a.WifiPsk)}");
        if (s.WifiHidden)
        {
            y.AppendLine("          hidden: true");
        }

        return y.ToString();
    }

    /// <summary>
    /// cloud-init runs its "once per instance" steps again whenever the instance id changes, so each card
    /// gets a fresh one. That way re-imaging a card always reapplies the settings.
    /// </summary>
    public static string MetaData(CardAnswers a)
    {
        return $"instance-id: {a.Hostname}-{DateTime.UtcNow:yyyyMMddHHmmss}\n";
    }

    /// <summary>
    /// Double-quoted YAML string. Only backslash and double quote need escaping inside double quotes;
    /// control characters never come from our inputs.
    /// </summary>
    private static string Quote(string value)
    {
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static string Bool(bool value)
    {
        return value ? "true" : "false";
    }
}
