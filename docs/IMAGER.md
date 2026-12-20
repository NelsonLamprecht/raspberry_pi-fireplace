# Video Loop Imager

The imager turns a blank SD card into a ready video loop player in one step. It writes **Raspberry Pi OS Lite (64-bit)** to the card, then adds the player, your video, and the settings the Pi applies on its first boot (hostname, log-in, SSH, Wi-Fi, time zone). Put the card in the Pi, power it on, and a few minutes later the video plays, with no keyboard, screen setup or network needed.

It runs on **Windows, macOS and Linux**, as a window (`VideoLoopImager`) or on the command line (`videoloop-imager`). Both do the same thing.

> Status: built and unit tested, but **not yet run against a real SD card or Pi**. Treat the first card as a test.

## Before the first run

1. Build the Pi player once: `.\deploy\publish.ps1` on Windows or `./deploy/publish.sh` elsewhere. This makes `artifacts/pi`. Only the program `VideoLoopHost` is taken from there; the scripts (`install.sh`, `firstboot.sh`, `videoloop.service`) come from `deploy/` and `appsettings.json` from `src/VideoLoop.Host`, so they are always current. The imager warns if the host's source is newer than the build.
2. Have the video ready (for example `video.mkv` made by `VideoLoop.Prep`). Any format mpv plays works.
3. Have an SSH key if you want to log in to the Pis: `ssh-keygen -t ed25519` makes `~/.ssh/id_ed25519.pub`.

## Run it

Writing a whole disk needs administrator rights.

| System | Window | Command line |
| --- | --- | --- |
| Windows | `dotnet run --project src/VideoLoop.Imager.Gui` (asks for administrator) | `dotnet run --project src/VideoLoop.Imager` from an administrator terminal |
| macOS | `sudo dotnet run --project src/VideoLoop.Imager.Gui` | `sudo dotnet run --project src/VideoLoop.Imager` |
| Linux | `sudo -E dotnet run --project src/VideoLoop.Imager.Gui` (`-E` keeps your display) | `sudo dotnet run --project src/VideoLoop.Imager` |

`dotnet publish src/VideoLoop.Imager.Gui -c Release -r win-x64` (or `osx-arm64`, `linux-x64`) makes a single program to keep or share.

In the window: choose the video, fill in the Pi's details, pick the SD card, type `ERASE`, press **Write card**. For the next Pi, put in the next card, press **Refresh**, and the hostname has already moved on to the next number.

On the command line, settings come from `imager.json` (copy `src/VideoLoop.Imager/imager.example.json`). Useful options: `--video clip.mp4`, `--list` (show the disks and why any are refused), `--config other.json`. It asks for passwords each time and never saves them.

## What it does

1. **Gets the OS.** It reads the same catalogue the official Raspberry Pi Imager uses, downloads the current Lite 64-bit image, and checks its SHA-256. The download is cached, so the next card does not download again. It refuses images older than Trixie, because those do not use cloud-init. You can also choose a local `.img` or `.img.xz`.
2. **Bundles mpv** (on by default). Your PC has no apt, so the imager does apt's job: it reads the Raspberry Pi and Debian Trixie package lists, works out every package mpv and alsa-utils need, together with any matching upgrades of packages already on the image, downloads those `.deb` files and checks each one's SHA-256. The bundle is a small local package repository and apt picks what it needs from it. They go on the card, so the first boot installs the player **with no network**. Raspberry Pi's own builds of ffmpeg and mpv, which have hardware video decoding, win over Debian's because they have higher versions, just as with apt.
3. **Writes the card** and reads it back to check every byte (this can be switched off to save time).
4. **Sets up the first boot** on the card's boot partition:
   - `user-data`, `network-config`, `meta-data`: the cloud-init files Raspberry Pi OS Trixie reads on first boot (the same ones the official Imager writes).
   - `videoloop/`: the player, the video (as `video.mkv`), `appsettings.json` with your HDMI port and volume, the bundled packages, and `firstboot.sh`, which installs it all and then deletes the large files to free the boot partition.
   - `config.txt` and `cmdline.txt`: quiet boot and Bluetooth off, if chosen.

On the Pi, the first boot's log is in `/var/log/videoloop-firstboot.log`.

## Safety

A mistake here wipes a disk, so the imager only offers a disk when every check passes:

- It must be removable: an SD card reader or USB stick. USB hard disks and SSDs are refused.
- It must not hold the running system or the imager itself. On Windows, Disk 0 is always refused too. On Linux, anything mounted outside `/media`, `/run/media` or `/mnt`, used as swap, or part of LVM, RAID or encryption is refused.
- It must be no bigger than 64 GB (`MaxDiskSizeGb`), so an external backup drive can never be picked.
- You confirm by typing `ERASE` (`ERASE <disk>` on the command line), and the disk is checked again right before writing in case the card was swapped.

Refused disks are still listed, with the reason, so you can see why a reader is not offered.

## Secrets

- The **Wi-Fi password** is never written anywhere. The card holds the 256-bit WPA2 key derived from it, the same one `wpa_passphrase` calculates. That key still lets someone with the card join that one network, but your password, which you may use elsewhere, is not on it.
- The **log-in password** (optional) goes on the card only as a SHA-512 crypt hash, as in `/etc/shadow`. Without one, the account can only be reached with your SSH key.
- Neither is saved on your PC. The window remembers the other settings in your user settings folder; `imager.json` is ignored by git.

## Settings

| Setting | Default | What it does |
| --- | --- | --- |
| `VideoPath` | `video.mkv` | The video to loop |
| `PublishFolder` | `artifacts/pi` | Output of the publish script (only `VideoLoopHost` is used) |
| `ImagePath` | empty | Local image instead of downloading |
| `BundlePackages` | true | Put mpv on the card for an offline first boot |
| `VerifyAfterWrite` | true | Read the card back after writing |
| `HostnamePattern` | `videoloop-{rand}` | `{rand}` = 4 random letters/digits, `{n}` = card counter |
| `UserName` | `pi` | The log-in account |
| `AskForPassword` | false | Also set a password (otherwise SSH key only) |
| `EnableSsh` / `SshPublicKeyFiles` | true / `~/.ssh/id_ed25519.pub`, `~/.ssh/id_rsa.pub` | SSH server and the keys allowed in |
| `WifiSsid` / `WifiCountry` / `WifiHidden` | empty / `US` / false | Empty SSID means Ethernet only |
| `Timezone` / `KeyboardLayout` | `America/Chicago` / `us` | Locale |
| `HdmiPort` | 0 | 0 is the micro-HDMI next to the USB-C power socket |
| `Audio` / `Volume` | true / 60 | Sound over HDMI, 0 to 100 |
| `QuietBoot` | true | No rainbow, logos or boot text |
| `DisableBluetooth` | true | Bluetooth off |
| `AutoUpdates` | false | Installs unattended-upgrades (needs network) |
| `MaxDiskSizeGb` | 64 | Biggest disk ever offered |

## Limits worth knowing

- The bundled packages are matched to the newest packages in the archive, and the base system is assumed to be the one in the image. If Debian has since updated a base library that mpv needs a newer version of, the offline install stops with an error in the log; connect the Pi to a network and run `sudo /boot/firmware/videoloop/install.sh` again. Re-imaging with a fresh download also fixes it.
- The boot partition is 512 MB. The player, a typical video and the packages fit with room to spare, but a very long video may not. The imager checks before writing.
