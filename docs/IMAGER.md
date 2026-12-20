# Video Loop Imager

The imager turns a blank SD card into a ready video loop player in one step. It writes the **Video Loop image** to the card: Raspberry Pi OS Lite (64-bit) with mpv, the sound tools and the player already installed, built by GitHub Actions (see [Building the image](#building-the-image)). Then it adds your video and the settings the Pi applies on its first boot (hostname, log-in, SSH, Wi-Fi, time zone). Put the card in the Pi, power it on, and a few minutes later the video plays, with no keyboard, screen setup or network needed.

It runs on **Windows, macOS and Linux**, on the command line (`videoloop-imager`). Windows needs nothing extra (no WSL).

> Status: built and unit tested, but **not yet run against a real SD card or Pi**. Treat the first card as a test.

## Before the first run

1. Make sure there is an image to write. The imager takes the newest release image from GitHub, so **the first release must be built before the imager can run** (see [Building the image](#building-the-image)). Without one it stops with "No published release ... has a videoloop-\*.img.xz with a .sha256"; pass `--os-image` to use an image you have elsewhere.
2. Have the video ready: the default clip `video.mkv` in the repository (the default `VideoPath`), or one you made with `VideoLoop.Prep`, such as `out/loop.mkv` (pass `--video out/loop.mkv` or set `VideoPath`). Any format mpv plays works.
3. Have an SSH key if you want to log in to the Pis: `ssh-keygen -t ed25519` makes `~/.ssh/id_ed25519.pub`.

## Run it

Writing a whole disk needs administrator rights.

| System | Command |
| --- | --- |
| Windows | `dotnet run --project src/VideoLoop.Imager` from an administrator terminal |
| macOS | `sudo dotnet run --project src/VideoLoop.Imager` |
| Linux | `sudo dotnet run --project src/VideoLoop.Imager` |

`dotnet publish src/VideoLoop.Imager -c Release -r win-x64` (or `osx-arm64`, `linux-x64`) makes a single program to keep or share.

Settings come from `imager.json` (copy `src/VideoLoop.Imager/imager.example.json`). Options:

| Option | What it does |
| --- | --- |
| `--video clip.mp4` | Loop this video (overrides `VideoPath`) |
| `--os-image <path\|url>` | Write this `.img` or `.img.xz` instead of a release image (overrides `ImagePath`) |
| `--image-tag image-v1.2.0` | Write the image from exactly this release instead of the newest (overrides `ImageTag`; see [Pinning a release](#pinning-a-release)) |
| `--config other.json` | Use this settings file. When given, it must exist: the imager stops rather than carry on with the defaults |
| `--list` | Show the disks and why any are refused |
| `--help` | Show the options |

Anything else on the command line is an error, and a key in `imager.json` that is not a setting (a typo, or wrong capitalisation: names are case-sensitive) is reported as a warning, so a mistake never silently writes cards with a default you did not choose. The first line of output is the imager's version and the commit it was built from. It asks for passwords each time and never saves them.

## What it does

1. **Gets the image.** It asks GitHub for the newest published release in `ImageRepository` that has a `videoloop-*.img.xz` and its `.sha256` (drafts and prereleases are skipped), or for the release named by `ImageTag`, downloads the image and checks it against the `.sha256`. The download is cached in `out/cache` in the repository (`CacheFolder`; never in your user profile), so the next card does not download again. It also reads the image's `.manifest.txt` (see [Provenance](#provenance-tracing-a-card)), which gives the image's uncompressed size and SHA-256. With `--os-image` (or `ImagePath`) it writes that local file or URL instead; it is checked against `<image>.sha256` and read with `<image>.manifest.txt` when they sit next to it, and otherwise written with a warning.
2. **Writes the card** and reads it back to check every byte (this can be switched off to save time). On the way, the boot partition is made bigger when the video would not fit on the stock one (about 512 MB). With the manifest, a card that is too small is refused before anything is written, and the decompressed image is checked against the published uncompressed SHA-256 (images released before manifests existed skip both checks, with a warning).
3. **Sets up the first boot** on the card's boot partition. Only this card's own files are added; the player, mpv and the first-boot script are already in the image.
   - `user-data`, `network-config`, `meta-data`: the cloud-init files Raspberry Pi OS Trixie reads on first boot (the same ones the official Imager writes). `user-data` runs the image's own `/opt/videoloop/firstboot.sh`, never a script from your PC.
   - `videoloop/`: the video (as `video.mkv`), `appsettings.json` with your HDMI port, volume and sound choice, `asound.conf` for that HDMI port, and `provenance.json`, the record of how this card was written. `firstboot.sh` installs nothing: it copies these into place, switches the player on, deletes `video.mkv` from the boot partition, then switches on the [read-only overlay](#read-only-overlay) and restarts the Pi once. On a card written with a stock Raspberry Pi OS image, or with a Video Loop image older than the baked-in first-boot script, it stops with a clear message.
   - `config.txt` and `cmdline.txt`: quiet boot and Bluetooth off, if chosen.
   - `videoloop/no-overlay.txt`, only when `ReadOnlyOverlay` is false: tells `firstboot.sh` to leave the root file system writable.

4. **Keeps a record** of the card on your PC as `out/cards/<UTC time>-<hostname>.json` in the repository (`out/` is ignored by git), the same JSON as the card's `provenance.json`. Run with `sudo` on macOS or Linux, these files belong to root.

On the Pi, the first boot's log is in `/var/log/videoloop-firstboot.log`, and a copy is left on the boot partition as `videoloop/firstboot-log.txt`, so it can be read on a PC. It starts with the image's manifest (commit and base image) and the card's `provenance.json`.

## Pinning a release

By default every run takes the newest release, so if a release is published halfway through a batch, the later cards get a different image. To make a batch identical, set `ImageTag` in `imager.json` (or pass `--image-tag`) to the release's tag, for example `"ImageTag": "image-v1.2.0"`. Then:

- exactly that release's image is written, every time, until you change the setting;
- a prerelease can be pinned too (useful to test an `-rc` on a few cards); unpinned runs never pick one;
- if no release has that tag, or it has no image with a `.sha256`, the imager stops before touching a card.

`ImageTag` and `ImagePath` (`--os-image`) cannot both be set. The releases are listed on the repository's GitHub page under **Releases**.

## Provenance: tracing a card

Every card can be traced to the exact commit, image, package set, video and settings it was made from. Four records, all plain text:

| Record | Where | What it says |
| --- | --- | --- |
| Image manifest | `<image>.manifest.txt` on the GitHub release, and `/opt/videoloop/image-manifest.txt` inside the image | The git commit the image was built from (`-dirty` if the tree had uncommitted changes), `ci` or `local` build and a link to the Actions run, build time, the Raspberry Pi OS base image's URL and SHA-256, the SHA-256 of each Video Loop file copied in (host program, first-boot script, service), and every installed package with its version. The release copy also has the image's uncompressed size and SHA-256. |
| Card provenance | `videoloop/provenance.json` on the boot partition, `/opt/videoloop/provenance.json` on the Pi, and `out/cards/<UTC time>-<hostname>.json` on the PC that wrote it | The imager's version and commit, when the card was written (UTC), the release tag, download URL and SHA-256s of the image and the commit it was built from, the video's file name, size and SHA-256, which checks ran, and every imager setting. Secrets are never in it: the Wi-Fi password, the login password and the SSH keys are only marked `set` or `not set`. Paths on your PC (the cache folder, SSH key paths, folders) are left out. |
| First-boot log | `videoloop/firstboot-log.txt` on the boot partition, `/var/log/videoloop-firstboot.log` on the Pi | The manifest's commit line, the card provenance and what the first boot did |
| Player start record | `journalctl -u videoloop` on the Pi | At every start: the host's version and commit, the image's commit, the player settings, and the video's size and SHA-256 |

**Reading a card on a PC:** open `videoloop/provenance.json` on the boot partition. `image.releaseTag` names the release, `image.sha256` matches that release's `.sha256`, and `image.buildCommit` is the commit to look at (`git show <commit>`).

**On the Pi** (over SSH):

```bash
cat /opt/videoloop/provenance.json                      # how this card was written
sed '/^\[packages\]$/q' /opt/videoloop/image-manifest.txt  # what the image was built from
sed '1,/^\[packages\]$/d' /opt/videoloop/image-manifest.txt  # every package and version
journalctl -u videoloop -b | grep -E 'Video Loop host|Video /'  # what is running and playing now
```

To check that the video on the Pi is still the one that was written, compare `sha256sum /opt/videoloop/video.mkv` with `video.sha256` in the provenance.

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

The image is built by the GitHub Actions workflow `.github/workflows/image.yml`, which first runs the tests, then `deploy/build-image.sh` on an arm64 runner (`ubuntu-24.04-arm`). It starts from the current Raspberry Pi OS Lite (64-bit), installs mpv, alsa-utils, overlayroot (for the [read-only overlay](#read-only-overlay)), `VideoLoopHost` and the first-boot script, and produces `videoloop-<version>-<release date>-arm64-lite.img.xz` with its `.sha256` and `.manifest.txt` (see [Provenance](#provenance-tracing-a-card)).

- **A release:** merge the change into `main`, then push a tag `image-vX.Y.Z` on a commit that is on `main` (for example `git tag image-v1.0.0 origin/main && git push origin image-v1.0.0`). The workflow attaches the image, its `.sha256` and its `.manifest.txt` to a GitHub release with that tag, and the imager picks it up from then on (or pin it with `ImageTag`). A tag containing `-` (for example `image-v1.0.0-rc1`) becomes a prerelease, which the imager ignores unless pinned, so it is a safe way to test. The release is refused when the tag's commit is not on `main`, and when the release already has files: a published image is never replaced. To publish again on purpose, delete the release on GitHub (cards already written still name the old SHA-256 in their provenance) or, better, tag a new version.
- **A test build:** run the workflow by hand (Actions > image > Run workflow). The image is kept as a build artifact for 7 days instead of a release; download it and pass it with `--os-image`. The Run workflow button only appears once `image.yml` is on the default branch (`main`).
- **On your own machine:** on arm64 Linux, or on x86-64 Linux with `qemu-user-static` (binfmt for aarch64) set up:

  ```bash
  dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o artifacts/pi
  sudo deploy/build-image.sh --host artifacts/pi --out out --version 1.0.0-local
  ```

  It also needs `curl`, `jq`, `xz`, `sfdisk`, `e2fsck` and `resize2fs`. `--base-image <file.img.xz>` starts from a Raspberry Pi OS image you already have; `--help` lists the options. A local build records `builder: local` and the commit from `git` in its manifest, with `-dirty` added when there are uncommitted changes, so it is never mistaken for a release.

### Who can publish an image

The GitHub release is what the imager trusts, so control who can create `image-v*` tags. On GitHub: **Settings > Rules > Rulesets > New ruleset > New tag ruleset**. Name it (for example "image tags"), set **Enforcement status** to Active, add the target **Include by pattern** `image-v*`, tick **Restrict creations**, **Restrict updates** and **Restrict deletions**, and under **Bypass list** add **Repository admin**. Then only admins can create a release tag, and nobody can move or delete one to swap the image behind it. Together with the workflow's checks (tests pass, the commit is on `main`, an existing release is never overwritten), every release image comes from reviewed code on `main`.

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
| `ImageRepository` | `NelsonLamprecht/videoloop-raspberrypi` | The GitHub repository (`owner/name`) whose releases hold the image |
| `ImageTag` | empty | Pin one release by its tag (for example `image-v1.2.0`) so a batch of cards is identical; empty = the newest release (`--image-tag` sets it; see [Pinning a release](#pinning-a-release)) |
| `CacheFolder` | `out/cache` | Where downloaded images are kept. A relative path is taken from the repository root (the folder holding `VideoLoop.slnx`), so the cache sits next to `out/cards` and is ignored by git; delete it to free the space |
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

## Alternative: manual install on an existing Raspberry Pi OS

Instead of writing a Video Loop image, you can install the player on a Pi that already runs Raspberry Pi OS Lite (64-bit) with SSH switched on. From the repository root on your PC (needs the .NET 11 SDK; the Pi needs no .NET):

```bash
./deploy/publish.sh   # Windows: .\deploy\publish.ps1
scp -r artifacts/pi out/loop.mkv <user>@<host>.local:~/
ssh <user>@<host>.local 'cd pi && chmod +x install.sh VideoLoopHost && sudo ./install.sh ../loop.mkv ./VideoLoopHost'
```

`publish` builds the host for the Pi and gathers it with the installer, service and sound setting into `artifacts/pi`; `out/loop.mkv` is the clip made by Prep. The installer needs network on the Pi (it installs mpv with `apt`). A Pi installed this way does not get the read-only overlay or a `provenance.json`. What the installer does, and how to replace the clip later: [VIDEO.md, section 4](VIDEO.md#4-install-on-the-pi).

## Limits worth knowing

- The card gets whatever Raspberry Pi OS and mpv were current when the release image was built. For newer ones, build a new release.
- An image given with `--os-image` is assumed to be a Video Loop image built from Raspberry Pi OS Trixie or newer. A stock Raspberry Pi OS image writes fine, but its first boot stops with an error because the player is not installed.
