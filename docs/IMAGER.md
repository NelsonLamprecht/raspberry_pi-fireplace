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
| `--os-image <path\|url>` | Write this `.img` or `.img.xz` (a local file or an `https://` URL) instead of a release image (overrides `ImagePath`). It must have `<image>.sha256` next to it |
| `--allow-unverified` | Write an `--os-image` that has no `.sha256` anyway. Only on the command line, never from `imager.json`; each card's `provenance.json` records it (`checks.unverifiedImageAllowed`, `checks.imageSha256Checked`) |
| `--image-tag image-v1.2.0` | Write the image from exactly this release instead of the newest (overrides `ImageTag`; see [Pinning a release](#pinning-a-release)) |
| `--fan` / `--no-fan` | Switch automatic fan control on or off (overrides `FanControl`) |
| `--fan-pin 12` | BCM GPIO pin of the fan, 2 to 27 (overrides `FanGpioPin`) |
| `--fan-temp 70` | Temperature in °C the fan switches on at, 40 to 85 (overrides `FanOnTemperatureC`) |
| `--fan-self-test` / `--no-fan-self-test` | Spin the fan for 5 s at every boot to show it works, or not (overrides `FanSelfTest`) |
| `--shutdown-button` / `--no-shutdown-button` | Switch the clean-shutdown button on or off (overrides `ShutdownButton`) |
| `--shutdown-pin 3` | BCM GPIO pin of the shutdown button, 2 to 27 (overrides `ShutdownButtonGpioPin`) |
| `--config other.json` | Use this settings file. When given, it must exist: the imager stops rather than carry on with the defaults |
| `--list` | Show the disks and why any are refused |
| `--help` | Show the options |

Anything else on the command line is an error, and a key in `imager.json` that is not a setting (a typo, or wrong capitalisation: names are case-sensitive) is reported as a warning, so a mistake never silently writes cards with a default you did not choose. The first line of output is the imager's version and the commit it was built from. It asks for passwords each time and never saves them.

## What it does

1. **Gets the image.** It asks GitHub for the newest published release in `ImageRepository` that has a `videoloop-*.img.xz` and its `.sha256` (drafts and prereleases are skipped), or for the release named by `ImageTag`, downloads the image and checks it against the `.sha256`. The download is cached in `out/cache` in the repository (`CacheFolder`; never in your user profile), so the next card does not download again. It also reads the image's `.manifest.txt` (see [Provenance](#provenance-tracing-a-card)), which gives the image's uncompressed size and SHA-256. With `--os-image` (or `ImagePath`) it writes that local file or `https://` URL instead (plain `http://` is refused: anyone on the network path could swap both the image and its checksum). It is checked against `<image>.sha256` next to it and read with `<image>.manifest.txt` when that is there too. Without a `.sha256` the imager stops, unless `--allow-unverified` is given.
2. **Writes the card** and reads it back to check every byte (this can be switched off to save time). On the way, the boot partition is made bigger when the video would not fit on the stock one (about 512 MB). With the manifest, a card that is too small is refused before anything is written, and the decompressed image is checked against the published uncompressed SHA-256 (images released before manifests existed skip both checks, with a warning).
3. **Sets up the first boot** on the card's boot partition. Only this card's own files are added; the player, mpv and the first-boot script are already in the image.
   - `user-data`, `network-config`, `meta-data`: the cloud-init files Raspberry Pi OS Trixie reads on first boot (the same ones the official Imager writes). `user-data` runs the image's own `/opt/videoloop/firstboot.sh`, never a script from your PC.
   - `videoloop/`: the video (as `video.mkv`), `appsettings.json` with your HDMI port, volume and sound choice, `asound.conf` for that HDMI port, and `provenance.json`, the record of how this card was written. `firstboot.sh` installs nothing: it copies these into place, enables the player, deletes `video.mkv` from the boot partition, then switches on the [read-only overlay](#read-only-overlay) and restarts the Pi once; the video starts after that restart (see [What the screen shows](#what-the-screen-shows)). On a card written with a stock Raspberry Pi OS image, or with a Video Loop image older than the baked-in first-boot script, it stops with a clear message.
   - `config.txt` and `cmdline.txt`: camera and DSI display auto-detection off, always (`camera_auto_detect=0` and `display_auto_detect=0` in a `# videoloop: auto-detect off` block, replacing the stock `=1` lines; HDMI is not affected), quiet boot with the loading screen, and Bluetooth off, if chosen (`splash` and other options in `cmdline.txt`; `disable_splash=1` and `dtoverlay=disable-bt` in a `# videoloop: boot options` block, before the shutdown and fan blocks; the unmarked `# Added by the Video Loop imager` sections older imagers added on every run are removed), and fan control (on by default): a `dtoverlay=gpio-fan,gpiopin=12,temp=70000` line in a `# videoloop: fan control` block at the end of `config.txt`. Preparing a card again replaces the block (and any other `dtoverlay=gpio-fan` line) rather than adding a second one. The shutdown button (on by default) works the same way: a `dtoverlay=gpio-shutdown,gpio_pin=3` line in a `# videoloop: shutdown button` block just before the fan block.
   - `videoloop/no-overlay.txt`, only when `ReadOnlyOverlay` is false: tells `firstboot.sh` to leave the root file system writable.
   - `videoloop/no-fan-self-test.txt`, only when `FanSelfTest` is false: tells the image's boot-time fan test to leave the fan alone. It is read at every boot, so it can also be added or deleted later on a PC.

4. **Keeps a record** of the card on your PC as `out/cards/<UTC time>-<hostname>.json` in the repository (`out/` is ignored by git), the same JSON as the card's `provenance.json`. Run with `sudo` on macOS or Linux, these files belong to root.

On the Pi, the first boot's log is in `/var/log/videoloop-firstboot.log`, and a copy is left on the boot partition as `videoloop/firstboot-log.txt`, so it can be read on a PC. It starts with the image's manifest (commit and base image) and the card's `provenance.json`.

## What the screen shows

With `QuietBoot` on (the default) the Pi shows a plain loading screen, white on black, from a few seconds after power-on until the video starts:

1. **First boot:** "Loading", then "Setting up for the first time" and "Please keep the power on" while `firstboot.sh` runs, with a progress bar while the video is copied. The bar follows what is really on the card, so it can move in steps.
2. **One restart:** "Loading" again. This restart is planned, not a crash: the [read-only overlay](#read-only-overlay) can only start with a fresh boot. The video does not start before it. With `ReadOnlyOverlay` false there is no restart, and the video starts as soon as it is copied.
3. **Every later boot:** "Loading" until the video starts.

If the first boot fails, the loading screen closes and the `FAILED` line and the login prompt appear. If the player has not started 60 seconds after power-on (on the first boot: once the setup has finished), the loading screen closes too and the login prompt appears.

Set `QuietBoot` to false to see the boot text instead; there is no loading screen then. On a card that is already written, delete the word `splash` from the single line in `cmdline.txt` on the boot partition to switch off just the loading screen, and `quiet` and `loglevel=3` as well to see the boot text.

The loading screen is part of the image (Plymouth, with the theme in `deploy/splash`), so it needs an image release that includes it. To change the wording, edit `deploy/splash/make-images.py`, run it and build a new image.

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
| Image manifest | `<image>.manifest.txt` on the GitHub release, and `/opt/videoloop/image-manifest.txt` inside the image | The git commit the image was built from (`-dirty` if the tree had uncommitted changes), `ci` or `local` build and a link to the Actions run, build time, the Raspberry Pi OS base image's URL, SHA-256s, release date and whether it was the latest or a pinned one (see [The base image](#the-base-image)), the SHA-256 of each Video Loop file copied in (host program, first-boot script, service), and every installed package with its version. The release copy also has the image's uncompressed size and SHA-256. |
| Card provenance | `videoloop/provenance.json` on the boot partition, `/opt/videoloop/provenance.json` on the Pi, and `out/cards/<UTC time>-<hostname>.json` on the PC that wrote it | The imager's version and commit, when the card was written (UTC), the release tag, download URL and SHA-256s of the image and the commit it was built from, the video's file name, size and SHA-256, which checks ran, and every imager setting. Secrets are never in it: the Wi-Fi password, the login password and the SSH keys are only marked `set` or `not set`. Paths on your PC (the cache folder, SSH key paths, folders) are left out. |
| First-boot log | `videoloop/firstboot-log.txt` on the boot partition, `/var/log/videoloop-firstboot.log` on the Pi | The manifest's commit line, the card provenance and what the first boot did |
| Overlay check | `videoloop/boot2-status.txt` on the boot partition | Written once, on the boot after the first boot: whether `/` is the read-only overlay (`findmnt /`, `raspi-config`), whether the player is running, which systemd units failed, and the swap in use |
| Event log | `videoloop/events.log` (and `events.log.1`) on the boot partition | One line per player start, restart and failure, kept across power cuts ([VIDEO.md](VIDEO.md#the-event-log-player-restarts-after-a-power-cut)) |
| Diagnostics log | `videoloop/diagnostics.log` (and `diagnostics.log.1`) on the boot partition | One line every 5 minutes while playing: hardware or software decoding, dropped frames, temperature, clock, throttling and fan; the last 3 to 6 days of playing ([VIDEO.md](VIDEO.md#the-diagnostics-log-gpu-decoding-and-dropped-frames)). Needs an image release that includes it |
| Player start record | `journalctl -u videoloop` on the Pi | At every start: the host's version and commit, the image's commit, the player settings and, about a minute later, the video's size and SHA-256 |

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

At the end of a successful first boot (video copied in, player enabled), `firstboot.sh` switches on Raspberry Pi OS's own overlay file system with `raspi-config nonint enable_overlayfs` and restarts the Pi once, before the video starts for the first time. From then on:

- The root file system (`/`) is mounted **read-only**. Every write (logs, temporary files, anything you change) goes to a layer in RAM and is **thrown away at power-off or restart**.
- That protects the SD card: almost nothing is written to the root file system, so it does not wear out, and pulling the power cannot corrupt it. A video loop player is often switched off at the wall, so this matters. The FAT boot partition is the exception: it stays writable, and the player appends a line to `videoloop/events.log` there at every start or restart and to `videoloop/diagnostics.log` every 5 minutes, so a power cut in the instant of such a write can, rarely, damage that partition. Setting `DiagnosticsLogPath` to `""` stops the regular writes (see [VIDEO.md](VIDEO.md#the-diagnostics-log-gpu-decoding-and-dropped-frames)).
- The player's logs (`journalctl -u videoloop`) only cover the current boot: the journal is kept in RAM, capped at 32 MB (`/etc/systemd/journald.conf.d/videoloop.conf`). Player starts, restarts and failures are also kept across power cuts in `videoloop/events.log` on the boot partition (see [VIDEO.md](VIDEO.md#the-event-log-player-restarts-after-a-power-cut)).
- The **boot partition stays writable** (the overlay's optional read-only boot partition is not used), so `videoloop/firstboot-log.txt`, `config.txt` and `cmdline.txt` can still be read and edited from a PC.
- **Swap is compressed RAM (zram) only**, never a file on the card (`/etc/rpi/swap.conf.d/50-videoloop.conf`): with the overlay on, a swap file would itself sit in RAM. A drop-in for `systemd-remount-fs.service` makes it use the classic mount call, because the newer one fails on an overlay root and takes swap down with it.

It needs nothing from the network: the image already has the `overlayroot` package and an initramfs built with it (`deploy/build-image.sh` checks this), so `raspi-config` only adds `overlayroot=tmpfs` to `cmdline.txt`. If the image lacks `overlayroot`, or `raspi-config` fails, first boot still succeeds and the log says the overlay was not switched on.

To leave it off: set `ReadOnlyOverlay` to false in `imager.json` before writing the card. On a card that is already written but has not booted yet, create an empty `videoloop/no-overlay.txt` on its boot partition.

**Is it on?** Without logging in: on a PC, open `videoloop/boot2-status.txt` on the boot partition. The image writes it once, on the boot after the first boot (`videoloop-boot-status.service`, switched on by `firstboot.sh` just before the overlay), with the output of `findmnt /`, `raspi-config nonint get_overlay_now`, the kernel command line, whether the player is running, the systemd units that failed to start (`systemctl --failed`) and the swap in use (`swapon --show`). Delete the file to have it written again at the next boot. Logged in: run `findmnt /`: the file system type (FSTYPE) is `overlay` when it is on and `ext4` when it is off. `sudo raspi-config nonint get_overlay_now` prints `0` when it is on now and `1` when it is off (`get_overlay_conf` says the same about the next boot). `cmdline.txt` on the boot partition contains `overlayroot=tmpfs` when it is set for the next boot.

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

The image is built by the GitHub Actions workflow `.github/workflows/image.yml`, which first runs the tests, then `deploy/build-image.sh` on an arm64 runner (`ubuntu-24.04-arm`). It starts from the latest Raspberry Pi OS Lite (64-bit) image, or the one pinned in `deploy/base-image.env` (see [The base image](#the-base-image)), installs mpv, alsa-utils, overlayroot (for the [read-only overlay](#read-only-overlay)), Plymouth (for the [loading screen](#what-the-screen-shows)), `VideoLoopHost` and the first-boot script, and produces `videoloop-<version>-<release date>-arm64-lite.img.xz` with its `.sha256`, `.manifest.txt` (see [Provenance](#provenance-tracing-a-card)) and `.base-image.env`.

- **A release:** merge the change into `main`, then push a tag `image-vX.Y.Z` on a commit that is on `main` (for example `git tag image-v1.0.0 origin/main && git push origin image-v1.0.0`). The workflow attaches the image, its `.sha256`, its `.manifest.txt` and its `.base-image.env` to a GitHub release with that tag, and the imager picks it up from then on (or pin it with `ImageTag`). A tag containing `-` (for example `image-v1.0.0-rc1`) becomes a prerelease, which the imager ignores unless pinned, so it is a safe way to test. Pushing the tag is the whole release: the workflow builds, then creates and publishes the release. Don't create or publish the release on GitHub's **Releases** page: that creates the tag together with an immutable empty release that can never take the image, so the workflow refuses it within the first minute and you have to tag a new version. The release is refused when the tag's commit is not on `main`, and when the release already has files: a published image is never replaced. To publish again on purpose, delete the release on GitHub (cards already written still name the old SHA-256 in their provenance) or, better, tag a new version.
- **A test build:** run the workflow by hand (Actions > image > Run workflow). The image is kept as a build artifact for 7 days instead of a release; download it and pass it with `--os-image`. The Run workflow button only appears once `image.yml` is on the default branch (`main`).
- **On your own machine:** on arm64 Linux, or on x86-64 Linux with `qemu-user-static` (binfmt for aarch64) set up:

  ```bash
  dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o artifacts/pi
  sudo deploy/build-image.sh --host artifacts/pi --out out --version 1.0.0-local
  ```

  It also needs `curl`, `jq`, `xz`, `sfdisk`, `e2fsck` and `resize2fs`. `--base-image <file.img.xz>` starts from a Raspberry Pi OS image you already have; it must be checked, with `--base-sha256 <hex>` or a `<file>.sha256` next to it (or knowingly skipped with `--allow-unverified-base`), and it must contain cloud-init (`/etc/cloud`). `--help` lists the options. A local build records `builder: local` and the commit from `git` in its manifest, with `-dirty` added when there are uncommitted changes, so it is never mistaken for a release. On Windows, build in WSL: see [Building and testing in WSL](#building-and-testing-in-wsl).

The build stops rather than produce an image that would fail quietly on the Pi: it checks that `overlayroot` is inside `/boot/firmware/initramfs8` (and `initramfs_2712` when present), the initramfs files the Pi's firmware actually loads, so the read-only overlay really comes up, and it checks the same files for the loading screen.

### The base image

Nothing has to be prepared before a build: while `deploy/base-image.env` pins nothing (its values are empty, as committed), `deploy/build-image.sh` looks up the latest Raspberry Pi OS Lite (64-bit) image in Raspberry Pi's OS list (the one Raspberry Pi Imager uses) through `deploy/latest-base-image.sh`, downloads it and checks it against its published SHA-256 (and, when published, the SHA-256 of the decompressed image). The committed file is never changed by a build.

Every image records the base it was built from, whichever way it was chosen:

- its manifest has `base-image-mode` (`latest`, `pinned` or `local`), `base-image-verified`, `base-image-url`, `base-image-sha256`, `base-release-date` and `base-extract-sha256`;
- `<image>.base-image.env`, published on the release next to the image (and attested with it), holds those values in the format of `deploy/base-image.env`.

To rebuild an image from exactly the same base, copy its `.base-image.env` over `deploy/base-image.env` and commit it. From then on every build starts from that image, checks it against those SHA-256s and records `base-image-mode: pinned`; two builds of the same commit start from the same bytes. To pin whatever is latest today instead, run `deploy/latest-base-image.sh --write` and commit the result. Empty the four values again to go back to the latest image. A file with only some of the values filled in stops the build with an explanation.

`deploy/latest-base-image.sh` runs on Linux, macOS or Git Bash on Windows with `curl` and `jq` (on Windows: `winget install jqlang.jq`, then open a new Git Bash):

```bash
deploy/latest-base-image.sh           # print a base-image.env pinning the latest image
deploy/latest-base-image.sh --write   # overwrite deploy/base-image.env with it; then commit it
```

`sudo deploy/build-image.sh ... --latest` uses the latest image even when `deploy/base-image.env` pins one.

### Building and testing in WSL

`deploy/build-image.sh` runs in WSL 2 on Windows the same way it runs in CI, with the arm64 programs emulated by qemu:

1. **Use WSL 2 with Ubuntu 24.04** (`wsl --install -d Ubuntu-24.04` in PowerShell). `binfmt-support` needs systemd to register qemu at start-up. Current Ubuntu installs normally have it on: check with `systemctl is-system-running` (anything but `offline` is fine). Only if it is off, put these lines in `/etc/wsl.conf` inside Ubuntu, then run `wsl --shutdown` in PowerShell and open Ubuntu again.

   ```ini
   [boot]
   systemd=true
   ```

2. **Install the tools and the .NET 11 SDK.** On Ubuntu 24.04, .NET 11 is only in Ubuntu's backports feed (see [Microsoft's instructions for Ubuntu](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu)):

   ```bash
   sudo add-apt-repository -y ppa:dotnet/backports
   sudo apt update
   sudo apt install -y dotnet-sdk-11.0
   sudo apt install -y qemu-user-static binfmt-support curl jq xz-utils e2fsprogs fdisk util-linux git
   ```

3. **Work in the Linux file system**, not under `/mnt/c`: clone the repository into your WSL home folder (`git clone https://github.com/NelsonLamprecht/videoloop-raspberrypi.git ~/videoloop-raspberrypi`). On `/mnt/c` the image work is many times slower, and the file permissions and ownership the image needs do not work.

4. **Run the tests** from the repository root: `dotnet test VideoLoop.slnx -c Release`. This needs no image and no qemu, and also works in PowerShell on Windows.

5. **Check the arm64 emulation:** `cat /proc/sys/fs/binfmt_misc/qemu-aarch64` must say `enabled` and its `flags:` line must contain `F`. The F ("fix binary") flag makes the kernel load the emulator once, up front, so it still works inside the image's chroot, where `/usr/bin/qemu-aarch64-static` does not exist. Without it, every command in the chroot fails with "No such file or directory". If it is missing, run `sudo systemctl restart systemd-binfmt` and look again.

6. **Check loop devices:** the script attaches the image with `losetup`. `sudo losetup -f` must print a device such as `/dev/loop0`; if it prints an error, run `sudo modprobe loop`.

7. **Build** from the repository root:

   ```bash
   dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o artifacts/pi
   sudo deploy/build-image.sh --host artifacts/pi --out out --version 1.0.0-local
   ```

   The image, its `.sha256`, its `.manifest.txt` and its `.base-image.env` land in `out/` in the repository (ignored by git). From Windows they are at `\\wsl$\Ubuntu-24.04\home\<you>\videoloop-raspberrypi\out`; pass the `.img.xz` to the imager with `--os-image`, and it finds the `.sha256` next to it.

   The 800 MB release image is not downloaded at all. The Raspberry Pi OS base image is downloaded once to `out/cache` and reused until Raspberry Pi publishes a newer one (or, with a pinned `deploy/base-image.env`, until the pin changes). Packages such as mpv are downloaded on every build. The qemu emulation makes the build slower than the 5 to 6 minutes it takes on GitHub's arm64 runner. To rebuild after a change, run `git pull` and repeat the two commands.

### Checking a release image

Every release image, its manifest, its `.base-image.env`, the source bundle's `videoloop-<version>-sources.SHA256SUMS` and the `.sources.txt` carry a [GitHub artifact attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations): a record, signed by GitHub, that those exact bytes were built by this repository's `image` workflow from a given commit. With the [GitHub CLI](https://cli.github.com/):

```bash
gh attestation verify videoloop-1.0.0-2025-05-13-arm64-lite.img.xz --repo NelsonLamprecht/videoloop-raspberrypi
```

It prints the workflow, the commit and the tag the file was built from, and fails for a file that was not built there (or was changed afterwards). The same works for the `.manifest.txt`, the `.base-image.env`, the `.sources.txt` and the `-sources.SHA256SUMS`; the source parts are not attested one by one, but once the `SHA256SUMS` verifies, `sha256sum -c` on it vouches for every part (see [SOURCE-OFFER.md](SOURCE-OFFER.md)).

### Who can publish an image

The GitHub release is what the imager trusts, so control who can create `image-v*` tags. On GitHub: **Settings > Rules > Rulesets > New ruleset > New tag ruleset**. Name it (for example "image tags"), set **Enforcement status** to Active, add the target **Include by pattern** `image-v*`, tick **Restrict creations**, **Restrict updates** and **Restrict deletions**, and under **Bypass list** add **Repository admin**. Then only admins can create a release tag, and nobody can move or delete one to swap the image behind it. Together with the workflow's checks (tests pass, the commit is on `main`, an existing release is never overwritten), every release image comes from reviewed code on `main`.

### Repository settings

Two settings on GitHub, made once by the repository owner, complete the checks in the workflows:

- **Immutable releases:** **Settings > General > Releases**, tick **Enable release immutability** (if your repository has the option). Once a release is published, its files and its tag can then no longer be changed or replaced, by anyone, so the image behind a tag is fixed for good.
- **Protect `main`:** **Settings > Rules > Rulesets > New ruleset > New branch ruleset**. Target the default branch, set **Enforcement status** to Active, tick **Require a pull request before merging** and **Require status checks to pass**, and add the checks from `ci.yml` (`dotnet` and `shellcheck`). Since a release can only be cut from a commit on `main`, every release image then comes from reviewed code that built and passed its tests.

## Safety

A mistake here wipes a disk, so the imager only offers a disk when every check passes:

- It must be removable: an SD card reader or USB stick. USB hard disks and SSDs are refused.
- It must not hold the running system or the imager itself. On Windows, Disk 0 is always refused too. On Linux, anything mounted outside `/media`, `/run/media` or `/mnt`, used as swap, or part of LVM, RAID or encryption is refused.
- It must be no bigger than 64 GB (`MaxDiskSizeGb`), so an external backup drive can never be picked.
- You confirm by typing `ERASE <disk>`, and the disk is checked again right before writing in case the card was swapped: same size and the same serial number or other identifier (Linux: the card's serial for a built-in SD slot, otherwise the reader's; Windows: the drive's serial and Plug and Play ID; macOS: what `diskutil` reports, its UUID and device path). A USB reader usually reports its own serial, not the card's, so there a swapped card of the same size is only caught by the size check.

Refused disks are still listed, with the reason, so you can see why a reader is not offered.

## Secrets

- The **Wi-Fi password** is never written anywhere. The card holds the 256-bit WPA2 key derived from it, the same one `wpa_passphrase` calculates. That key still lets someone with the card join that one network, but your password, which you may use elsewhere, is not on it.
- The **log-in password** (optional) goes on the card only as a SHA-512 crypt hash, as in `/etc/shadow`. Without one, the account can only be reached with your SSH key.
- Neither is saved on your PC. The other settings live in `imager.json`, which is ignored by git.

## Settings

| Setting | Default | What it does |
| --- | --- | --- |
| `VideoPath` | `video.mkv` | The video to loop |
| `ImagePath` | empty | A local `.img`/`.img.xz` or an `https://` URL to write instead of the newest release image (`--os-image` sets it). It needs a `<image>.sha256` next to it unless `--allow-unverified` is passed |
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
| `QuietBoot` | true | A loading screen until the video starts, and no rainbow, logos or boot text (see [What the screen shows](#what-the-screen-shows)). False shows the boot text instead |
| `DisableBluetooth` | true | Bluetooth off |
| `FanControl` | true | The firmware switches a fan on above `FanOnTemperatureC` and off 10 °C below it (`gpio-fan` overlay). Harmless on a Pi without a fan; `--no-fan` or false leaves `config.txt` without it |
| `FanGpioPin` | 12 | BCM GPIO pin that switches the fan, 2 to 27. 12 is the fan board in the NComputing RX420 case; the official Raspberry Pi 4 case fan uses GPIO 14 (`--fan-pin 14`) |
| `FanOnTemperatureC` | 70 | Temperature in °C the fan switches on at, 40 to 85; it switches off about 10 °C lower (~60 °C) |
| `FanSelfTest` | true | At every boot, just before the video starts, the fan runs at full speed for 5 s so you can see or hear that it works (`videoloop-fan-selftest.service`, enabled in the image so it runs from the first boot; it skips itself when there is no `gpio-fan` overlay). Check it with `journalctl -u videoloop-fan-selftest`. `--no-fan-self-test` or false writes `videoloop/no-fan-self-test.txt`. Needs an image built with the service (a release newer than this setting) |
| `ShutdownButton` | true | A button from `ShutdownButtonGpioPin` to ground shuts the Pi down cleanly (`gpio-shutdown` overlay); on GPIO 3, pressing it again while halted wakes the Pi. Harmless without a button; `--no-shutdown-button` or false leaves `config.txt` without it |
| `ShutdownButtonGpioPin` | 3 | BCM GPIO pin of the button, 2 to 27. 3 is meant to be the NComputing RX420 case's power button, not yet confirmed: hold the button and run `pinctrl get 3`, which reads `lo` while it is pressed. GPIO 3 is the only pin that can wake a halted Pi 4. It is also I2C SCL, so it clashes with I2C (`dtparam=i2c_arm=on`); pick another pin (losing wake) if you need I2C |
| `AutoUpdates` | false | Installs unattended-upgrades (needs network). Only allowed with `ReadOnlyOverlay` false: with the overlay on, every update would be written to RAM and lost at the next restart, so the imager refuses the combination before touching a card |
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

## Troubleshooting

- **First boot FAILED** (fast-blinking LED, a `FAILED` line above the login prompt): read `videoloop/firstboot-log.txt` on the boot partition from a PC. It ends with the error, then the player's status and the end of cloud-init's log. A failed first boot never switches the read-only overlay on, so whatever you fix over SSH or on the keyboard is kept.
- **Retrying a failed first boot by hand:** fix the cause (for example put a missing `video.mkv` back into `videoloop/` on the boot partition), then log in on the Pi and run

  ```bash
  sudo bash /opt/videoloop/firstboot.sh
  ```

  It reads the same `videoloop/` folder on the boot partition (pass another folder as its argument if needed), writes a fresh `firstboot-log.txt`, and on success switches on the overlay and restarts once, exactly as the first boot would have. Running it again after a success is harmless but restarts the Pi. Writing the card again with the imager is the clean alternative.
- **The overlay did not come up:** `videoloop/boot2-status.txt` says `ext4` instead of `overlay` under `findmnt /`. `firstboot-log.txt` says why it was not switched on (no `overlayroot` in the image, or `raspi-config` failed). See [Read-only overlay](#read-only-overlay).
- **"Failed to start systemd-remount-fs" or "Dependency failed" for swap at boot:** images up to `image-v1.0.0-rc8` show this with the overlay on. The video is unaffected; only swap is off. Newer images fix it: write the card again with a newer image.
- **The fan does not spin at boot:** `journalctl -u videoloop-fan-selftest -b` says what the 5 s fan test did: `no gpio-fan, skipping` means the `gpio-fan` overlay is missing from `config.txt` (`FanControl` off) or did not load; `off` means `videoloop/no-fan-self-test.txt` is on the boot partition. If it says the fan was on but nothing moved, check the wiring and `FanGpioPin`. An image older than the setting has no such service.
- **What happened before a power cut:** `videoloop/events.log` on the boot partition; the journal starts empty at every boot. `videoloop/diagnostics.log` next to it shows how playback was going (decoding, dropped frames, temperature, throttling).
- **The Pi restarts by itself during the first boot:** that is the one planned restart; see [What the screen shows](#what-the-screen-shows). If it keeps restarting, it is something else: check the power supply, and read `videoloop/firstboot-log.txt` and `videoloop/events.log` on the boot partition.
- **"Loading" never goes away, or never appears:** a login prompt should replace it after about a minute. To see what the Pi is doing, delete `splash`, `quiet` and `loglevel=3` from `cmdline.txt` on the boot partition. If it never appears, the image may be older than the loading screen.

## Limits worth knowing

- The card gets whatever Raspberry Pi OS and mpv were current when the release image was built. For newer ones, build a new release.
- An image given with `--os-image` is assumed to be a Video Loop image built from Raspberry Pi OS Trixie or newer. A stock Raspberry Pi OS image writes fine, but its first boot stops with an error because the player is not installed.
