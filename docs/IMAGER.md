# Video Loop Imager

The imager turns a blank SD card into a ready video loop player in one step. It writes the **Video Loop image** to the card: Raspberry Pi OS Lite (64-bit) with mpv, the sound tools and the player already installed, built by GitHub Actions (see [Building the image](#building-the-image)). Then it adds your video and the settings the Pi applies on its first boot (hostname, log-in, SSH, Wi-Fi, time zone). Put the card in the Pi, power it on, and a few minutes later the video plays, with no keyboard, screen setup or network needed.

It runs on **Windows, macOS and Linux**, on the command line (`videoloop-imager`). Windows needs nothing extra (no WSL).

> Status: built and unit tested, but **not yet run against a real SD card or Pi**. Treat the first card as a test.

## Before the first run

1. Make sure there is an image to write. The imager takes the newest release image from GitHub, so **the first release must be built before the imager can run** (see [Building the image](#building-the-image)). Without one it stops with "No published release ... has a videoloop-\*.img.xz with a .sha256"; pass `--os-image` to use an image you have elsewhere.
2. Have the video ready (for example `video.mkv` made by `VideoLoop.Prep`). Any format mpv plays works.
3. Have an SSH key if you want to log in to the Pis: `ssh-keygen -t ed25519` makes `~/.ssh/id_ed25519.pub`.

## Run it

Writing a whole disk needs administrator rights.

| System | Command |
| --- | --- |
| Windows | `dotnet run --project src/VideoLoop.Imager` from an administrator terminal |
| macOS | `sudo dotnet run --project src/VideoLoop.Imager` |
| Linux | `sudo dotnet run --project src/VideoLoop.Imager` |

`dotnet publish src/VideoLoop.Imager -c Release -r win-x64` (or `osx-arm64`, `linux-x64`) makes a single program to keep or share.

Settings come from `imager.json` (copy `src/VideoLoop.Imager/imager.example.json`). Useful options: `--video clip.mp4`, `--os-image <path|url>` (write this `.img` or `.img.xz` instead of the newest release image), `--list` (show the disks and why any are refused), `--config other.json`. It asks for passwords each time and never saves them.

## What it does

1. **Gets the image.** It asks GitHub for the newest published release in `ImageRepository` that has a `videoloop-*.img.xz` and its `.sha256` (drafts and prereleases are skipped), downloads the image and checks it against the `.sha256`. The download is cached, so the next card does not download again. With `--os-image` (or `ImagePath`) it writes that local file or URL instead; it is checked against `<image>.sha256` when one sits next to it, and otherwise written with a warning.
2. **Writes the card** and reads it back to check every byte (this can be switched off to save time). On the way, the boot partition is made bigger when the video would not fit on the stock one (about 512 MB).
3. **Sets up the first boot** on the card's boot partition. Only this card's own files are added; the player and mpv are already in the image.
   - `user-data`, `network-config`, `meta-data`: the cloud-init files Raspberry Pi OS Trixie reads on first boot (the same ones the official Imager writes).
   - `videoloop/`: `firstboot.sh`, the video (as `video.mkv`), `appsettings.json` with your HDMI port, volume and sound choice, and `asound.conf` for that HDMI port. `firstboot.sh` installs nothing: it copies these into place, switches the player on, deletes `video.mkv` from the boot partition, then switches on the [read-only overlay](#read-only-overlay) and restarts the Pi once. On a card written with a stock Raspberry Pi OS image it stops with a clear message, because the player is not there.
   - `config.txt` and `cmdline.txt`: quiet boot and Bluetooth off, if chosen.
   - `videoloop/no-overlay.txt`, only when `ReadOnlyOverlay` is false: tells `firstboot.sh` to leave the root file system writable.

On the Pi, the first boot's log is in `/var/log/videoloop-firstboot.log`, and a copy is left on the boot partition as `videoloop/firstboot-log.txt`, so it can be read on a PC.

## Read-only overlay

At the end of a successful first boot (video copied in, player switched on), `firstboot.sh` switches on Raspberry Pi OS's own overlay file system with `raspi-config nonint enable_overlayfs` and restarts the Pi once. From then on:

- The root file system (`/`) is mounted **read-only**. Every write (logs, temporary files, anything you change) goes to a layer in RAM and is **thrown away at power-off or restart**.
- That protects the SD card: almost nothing is written to it, so it does not wear out, and pulling the power cannot corrupt it. A video loop player is often switched off at the wall, so this matters.
- The player's logs (`journalctl -u videoloop`) only cover the current boot.
- The **boot partition stays writable** (the overlay's optional read-only boot partition is not used), so `videoloop/firstboot-log.txt`, `config.txt` and `cmdline.txt` can still be read and edited from a PC.

It needs nothing from the network: the image already has the `overlayroot` package and an initramfs built with it (`deploy/build-image.sh` checks this), so `raspi-config` only adds `overlayroot=tmpfs` to `cmdline.txt`. If the image lacks `overlayroot`, or `raspi-config` fails, first boot still succeeds and the log says the overlay was not switched on.

To leave it off: set `ReadOnlyOverlay` to false in `imager.json` before writing the card. On a card that is already written but has not booted yet, create an empty `videoloop/no-overlay.txt` on its boot partition.

**Is it on?** Log in and run `findmnt /`: the file system type (FSTYPE) is `overlay` when it is on and `ext4` when it is off. `sudo raspi-config nonint get_overlay_now` prints `0` when it is on now and `1` when it is off (`get_overlay_conf` says the same about the next boot). `cmdline.txt` on the boot partition contains `overlayroot=tmpfs` when it is set for the next boot.

**To change the video, the settings or the packages**, switch the overlay off, make the changes, and switch it on again. Over SSH:

```bash
sudo raspi-config nonint disable_overlayfs
sudo reboot
# now / is writable and changes are kept, for example:
#   copy the new clip to /opt/videoloop/video.mkv, edit /opt/videoloop/appsettings.json,
#   or sudo apt update && sudo apt full-upgrade
sudo systemctl restart videoloop
sudo raspi-config nonint enable_overlayfs
sudo reboot
```

Changes made while the overlay is on are lost at the next restart, and copying a large video while it is on fills RAM. Without SSH, take the card to a PC and delete `overlayroot=tmpfs` (and the space after it) from the single line in `cmdline.txt` to switch the overlay off for the next boot; put it back at the start of the line to switch it on again.

## Building the image

The image is built by the GitHub Actions workflow `.github/workflows/image.yml`, which runs `deploy/build-image.sh` on an arm64 runner (`ubuntu-24.04-arm`). It starts from the current Raspberry Pi OS Lite (64-bit), installs mpv, alsa-utils, overlayroot (for the [read-only overlay](#read-only-overlay)) and `VideoLoopHost`, and produces `videoloop-<version>-<release date>-arm64-lite.img.xz` with its `.sha256`.

- **A release:** push a tag `image-vX.Y.Z` (for example `git tag image-v1.0.0 && git push origin image-v1.0.0`). The workflow attaches the image and its `.sha256` to a GitHub release with that tag, and the imager picks it up from then on. A tag containing `-` (for example `image-v1.0.0-rc1`) becomes a prerelease, which the imager ignores, so it is a safe way to test.
- **A test build:** run the workflow by hand (Actions > image > Run workflow). The image is kept as a build artifact for 7 days instead of a release; download it and pass it with `--os-image`. The Run workflow button only appears once `image.yml` is on the default branch (`main`).
- **On your own machine:** on arm64 Linux, or on x86-64 Linux with `qemu-user-static` (binfmt for aarch64) set up:

  ```bash
  dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o artifacts/pi
  sudo deploy/build-image.sh --host artifacts/pi --out out --version 1.0.0-local
  ```

  It also needs `curl`, `jq`, `xz`, `sfdisk`, `e2fsck` and `resize2fs`. `--base-image <file.img.xz>` starts from a Raspberry Pi OS image you already have; `--help` lists the options.

## Safety

A mistake here wipes a disk, so the imager only offers a disk when every check passes:

- It must be removable: an SD card reader or USB stick. USB hard disks and SSDs are refused.
- It must not hold the running system or the imager itself. On Windows, Disk 0 is always refused too. On Linux, anything mounted outside `/media`, `/run/media` or `/mnt`, used as swap, or part of LVM, RAID or encryption is refused.
- It must be no bigger than 64 GB (`MaxDiskSizeGb`), so an external backup drive can never be picked.
- You confirm by typing `ERASE <disk>`, and the disk is checked again right before writing in case the card was swapped.

Refused disks are still listed, with the reason, so you can see why a reader is not offered.

## Secrets

- The **Wi-Fi password** is never written anywhere. The card holds the 256-bit WPA2 key derived from it, the same one `wpa_passphrase` calculates. That key still lets someone with the card join that one network, but your password, which you may use elsewhere, is not on it.
- The **log-in password** (optional) goes on the card only as a SHA-512 crypt hash, as in `/etc/shadow`. Without one, the account can only be reached with your SSH key.
- Neither is saved on your PC. The other settings live in `imager.json`, which is ignored by git.

## Settings

| Setting | Default | What it does |
| --- | --- | --- |
| `VideoPath` | `video.mkv` | The video to loop |
| `ImagePath` | empty | A local `.img`/`.img.xz` or an http(s) URL to write instead of the newest release image (`--os-image` sets it) |
| `ImageRepository` | `NelsonLamprecht/raspberry_pi-fireplace` | The GitHub repository (`owner/name`) whose releases hold the image |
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
| `AutoUpdates` | false | Installs unattended-upgrades (needs network). With the read-only overlay on, updates only last until the next restart, so set `ReadOnlyOverlay` to false if you want them |
| `ReadOnlyOverlay` | true | After a successful first boot, mount the root file system read-only with writes in RAM (see [Read-only overlay](#read-only-overlay)) |
| `MaxDiskSizeGb` | 64 | Biggest disk ever offered |

## Limits worth knowing

- The card gets whatever Raspberry Pi OS and mpv were current when the release image was built. For newer ones, build a new release.
- An image given with `--os-image` is assumed to be a Video Loop image built from Raspberry Pi OS Trixie or newer. A stock Raspberry Pi OS image writes fine, but its first boot stops with an error because the player is not installed.
