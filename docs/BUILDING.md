# Changing and building Video Loop

To make a card from a finished release, see the [guide](GUIDE.md) instead.

## How the parts fit together

- **Prep** (`src/VideoLoop.Prep`) turns a clip into a smooth loop with ffmpeg, on your PC.
- **The image** (`deploy/build-image.sh`) is Raspberry Pi OS Lite with mpv, the host and the first-boot script already installed.
- **The imager** (`src/VideoLoop.Imager`) writes the image to a card and adds your video and settings to its boot partition.
- **First boot** (`deploy/firstboot.sh`) copies the video and settings into place, switches on the overlay and restarts once. `videoloop-setup.service` runs it at every boot until setup is done.
- **The host** (`src/VideoLoop.Host`) starts mpv at every boot, checks it and restarts it if it stops.
- **The overlay** keeps the main partition read-only and sends writes to memory. The boot partition stays writable for the logs.

## Run the tests

This works in PowerShell and in Linux, and needs only the .NET 11 SDK:

```bash
dotnet test VideoLoop.slnx -c Release
```

GitHub runs the same tests on every pull request, and build warnings count as errors. It also checks the shell scripts, which you can do in Linux or WSL:

```bash
shellcheck deploy/*.sh deploy/tests/*.sh
bash deploy/tests/latest-base-image-test.sh
```

Passing tests don't prove that a change works on a Pi. Try it on a real one.

## Build an image in WSL

### Set up once

1. Install Ubuntu 24.04 from PowerShell:

   ```powershell
   wsl --install -d Ubuntu-24.04
   ```

2. In Ubuntu, install the tools. The backports feed is needed because Ubuntu 24.04 has .NET 11 only there.

   ```bash
   sudo add-apt-repository -y ppa:dotnet/backports
   sudo apt update
   sudo apt install -y dotnet-sdk-11.0 qemu-user-static binfmt-support \
     curl jq xz-utils e2fsprogs fdisk util-linux git
   ```

3. Clone into the Linux file system, **not under `/mnt/c`**. There the build is many times slower, and the file permissions the image needs don't work.

   ```bash
   git clone https://github.com/NelsonLamprecht/videoloop-raspberrypi.git ~/videoloop-raspberrypi
   cd ~/videoloop-raspberrypi
   ```

4. Check that Ubuntu can run Pi programs:

   ```bash
   cat /proc/sys/fs/binfmt_misc/qemu-aarch64
   ```

   It must say `enabled`, and the `flags:` line must contain `F`. Without the F, the build fails with "No such file or directory". To fix it, run `sudo systemctl restart systemd-binfmt` and check again.

If `systemctl` says that systemd is not running, add these lines to `/etc/wsl.conf`. Then run `wsl --shutdown` in PowerShell and open Ubuntu again.

```ini
[boot]
systemd=true
```

### Build

```bash
dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o artifacts/pi
sudo deploy/build-image.sh --host artifacts/pi --out out --version 1.0.0-local
```

The image and its `.sha256` and `.manifest.txt` files land in `out/`. If the build can't attach the image, run `sudo modprobe loop` and try again. `deploy/build-image.sh --help` lists the options.

### Write it to a card

The imager runs on Windows, not in WSL. `wslpath -w out` prints the Windows path of the folder. Copy the `.img.xz`, `.sha256` and `.manifest.txt` files to `out` in your Windows copy of the repository.

Then, in PowerShell as administrator:

```powershell
dotnet run --project src/VideoLoop.Imager -- --video out/loop.mkv --os-image out/<image>.img.xz
```

## Build on GitHub without a release

1. Open **Actions > image > Run workflow** and choose the branch.
2. When it is done, download the image artifact from the run. It is kept for 7 days.
3. Unzip it and pass the `.img.xz` file to the imager with `--os-image`. Keep the `.sha256` file next to it.

## Make a release

1. Merge the change into `main`. The workflow refuses a tag on any other commit.
2. Push a tag, and only the tag:

   ```bash
   git fetch origin
   git tag image-v1.2.0-rc1 origin/main
   git push origin image-v1.2.0-rc1
   ```

3. The workflow runs the tests, builds the image, collects the source code and publishes the release.

A tag with a `-` after the version, such as `-rc1`, becomes a prerelease. The imager skips it unless you name it with `--image-tag`. Test an `-rc` on a real Pi before you tag the full version.

**Never publish from GitHub's Releases page.** That creates an empty release that can't take the image, and you then need a new version number. A published image is also never replaced: to fix one, tag a new version.

## Pin the base image

By default, each build starts from the latest Raspberry Pi OS Lite (64-bit). To start from the same one every time, fill in `deploy/base-image.env` and commit it:

- **Today's latest:** run the command below. It needs `curl` and `jq`.
- **The one an earlier release used:** copy that release's `.base-image.env` file over `deploy/base-image.env`.

```bash
deploy/latest-base-image.sh --write
```

To go back to the latest, empty the values again. To ignore the pin for one build, add `--latest` to the `build-image.sh` command.

## Check a release

GitHub signs a record that a file was built by this repository's workflow. Check a download with the [GitHub CLI](https://cli.github.com/):

```bash
gh attestation verify <image>.img.xz --repo NelsonLamprecht/videoloop-raspberrypi
```

It shows the commit and workflow that built the file, and fails if the file was changed. For the source code files, see [SOURCE-OFFER.md](SOURCE-OFFER.md).

## GitHub repository settings

The imager trusts the releases, so protect them. Set these once, as the repository owner:

| Setting | Where | What to choose |
| --- | --- | --- |
| Immutable releases | **Settings > General > Releases** | Enable release immutability |
| Release tags | **Settings > Rules > Rulesets**, new tag ruleset | Active, pattern `image-v*`. Restrict creations, updates and deletions. Bypass: repository admin. |
| `main` branch | **Settings > Rules > Rulesets**, new branch ruleset | Active, default branch. Require a pull request and the status checks `dotnet` and `shellcheck`. |
