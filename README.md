# Video Loop for Raspberry Pi

Turn a Raspberry Pi 4B into a single-purpose video loop player: on boot it plays one video full screen on a loop on the HDMI output, with sound, and nothing else.

Use any video clip. A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and keeps the clip's own sound looped with the same cross-fade. The Pi then runs a small .NET host from boot that plays it with `mpv` straight to the screen, with no desktop, and restarts the player if it ever stops.

Quick start, from the repository root on your PC (needs the .NET 11 SDK; Prep also needs ffmpeg):

1. **Prepare the clip** with Prep. The output goes to `out/`, which git ignores; Prep creates the folder.

   ```bash
   dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv
   ```

2. **Write an SD card** with the imager. Optionally copy `src/VideoLoop.Imager/imager.example.json` to `imager.json` in the repository root first and fill in your settings (Wi-Fi name and country, time zone, SSH keys); it is ignored by git. The imager downloads the newest `image-v*` release image (or the release pinned with `ImageTag`), writes it to the card with your video and settings, and reads it back to check it. Writing a disk needs administrator rights.

   Windows, in PowerShell run as administrator:

   ```powershell
   dotnet run --project src/VideoLoop.Imager -- --video out/loop.mkv
   ```

   Linux or macOS:

   ```bash
   sudo dotnet run --project src/VideoLoop.Imager -- --video out/loop.mkv
   ```

   Add `--config <file>` for another settings file, `--image-tag image-vX.Y.Z` to pin a release, `--no-fan` to leave out automatic fan control (on by default: GPIO 12, the NComputing RX420 case's fan board, at 70 °C (off again near 60 °C); `--fan-pin 14` suits the official Pi 4 case fan, `--fan-temp` changes the temperature; the fan also runs for 5 s at every boot to show it works, `--no-fan-self-test` leaves that out), `--no-shutdown-button` to leave out the clean-shutdown/wake button (on by default: GPIO 3, meant to be the RX420's power button but not yet confirmed; `--shutdown-pin` changes it), or `--list` to see which disks it offers.

3. **Put the card in the Pi and power it on.** The first boot needs no network: it sets up the card, restarts once, and the loop starts. From then on the root file system runs read-only (writes go to RAM), so pulling the power cannot corrupt it. The small FAT boot partition stays writable and keeps, readable on any PC: `videoloop/provenance.json` (how the card was written), `videoloop/firstboot-log.txt` (what the first boot did), `videoloop/boot2-status.txt` (whether the read-only overlay came up), `videoloop/events.log` (player starts and restarts, kept across power cuts) and `videoloop/diagnostics.log` (every 5 minutes: hardware or software decoding, dropped frames, temperature, throttling; about 512 KB at most with its older half). Because the player appends to `events.log` at every start or restart, and to `diagnostics.log` every 5 minutes, a power cut in the instant of such a write can, rarely, damage the boot partition; `DiagnosticsLogPath` set to `""` [switches the regular writes off](docs/VIDEO.md#the-diagnostics-log-gpu-decoding-and-dropped-frames).

The imager runs on Windows, macOS and Linux. Settings, safety checks, building the image, and the alternative of installing by hand on an existing Raspberry Pi OS: **[docs/IMAGER.md](docs/IMAGER.md)**. Preparing clips, player settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

Every card is traceable: the image carries a manifest (git commit, base image, every package and version), and the imager writes a `provenance.json` (imager version, release, image and video SHA-256s, settings without secrets) to each card and to `out/cards/` in the repository. Pin a release with `ImageTag` so a whole batch of cards is identical. See [Provenance](docs/IMAGER.md#provenance-tracing-a-card) and [Pinning a release](docs/IMAGER.md#pinning-a-release).

## Preparing a clip

Prepare any clip the Pi cannot decode in hardware, such as AV1 (the Pi 4 has no AV1 hardware decoder). From the repository root, in PowerShell; the output goes to `out\`, which git ignores:

```powershell
# H.264 (the default)
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv

# HEVC: smaller file, decoded in hardware on the Pi 4 and Pi 5
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc

# smaller still: lower frame rate, higher CRF (default CRF is 18 for H.264, 22 for HEVC)
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc --fps 30 --crf 24
```

Then pass it to the imager with `--video .\out\loop.mkv` (or set `VideoPath` in `imager.json`). More examples: [docs/VIDEO.md](docs/VIDEO.md#preparing-a-clip-examples).

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/VideoLoop.Prep` | The C# tool that prepares a clip: seamless loop, 1080p H.264, sound |
| `src/VideoLoop.Host` | The .NET service that runs on the Pi: starts mpv full screen on a loop, watches it, restarts it |
| `src/VideoLoop.Imager` | The imager, on the command line (`videoloop-imager`: Windows, macOS, Linux) |
| `src/VideoLoop.Imager.Core` | The imager's working parts: image download, disk writing, first-boot files |
| `tests/VideoLoop.Host.Tests` | Tests for the Pi host that need no mpv or Pi: restart backoff, settings checks, the event log |
| `tests/VideoLoop.Imager.Tests` | Tests for the imager parts that need no SD card, including the Linux disk rules against a fake `/sys` |
| `tests/VideoLoop.Prep.Tests` | Tests for the clip preparation tool that need no ffmpeg |
| `deploy/` | The systemd service, HDMI sound setting, installer and publish scripts for the Pi, the first-boot script and boot-2 overlay check (baked into the image), the journal setting, `build-image.sh`, which builds the SD card image and its manifest, `base-image.env`, which can pin the Raspberry Pi OS image it starts from (empty by default: the build uses the latest one), and `latest-base-image.sh`, which looks up that latest image |
| `.github/workflows/ci.yml` | Builds (warnings are errors), tests and shellchecks every pull request and every push to `main` |
| `.github/workflows/image.yml` | Tests, then builds the SD card image and attaches it with its `.sha256` and `.manifest.txt` to a release (with a signed build attestation) when an `image-vX.Y.Z` tag on a `main` commit is pushed, then publishes the release (push only the tag; don't create the release on the Releases page) |
| `.github/dependabot.yml` | Weekly updates for the workflows' actions, which are pinned by commit SHA |
| `Directory.Build.props` | Shared build settings: style rules as warnings, and the version (`0.1.0`) stamped with the git commit (`0.1.0+<commit>`, `-dirty` for uncommitted changes), which the host logs and the imager records on every card |
| `global.json` | Pins the .NET SDK to the 11.0 band (any newer 11.0 feature release is used) |
| `out/` | Not in git: local output, such as clips made by Prep (`out/loop.mkv`), `out/cards/`, the imager's record of every card written, and `out/cache/`, its downloaded images |
| `docs/VIDEO.md` | The setup guide |
| `docs/IMAGER.md` | The imager guide |

## Licenses

Video Loop's own code is under the [MIT license](LICENSE). The SD card image also contains open-source software under other licenses, including GPL and LGPL (the Linux kernel, mpv, FFmpeg and more), plus Raspberry Pi's redistributable firmware: see **[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)**. Every image release carries the complete corresponding source code as `videoloop-<version>-sources.tar.part-*` files on the same GitHub release (collected by `deploy/collect-sources.sh`), and [docs/SOURCE-OFFER.md](docs/SOURCE-OFFER.md) has the written offer that goes with it.

## Status

The tool was built and tested on a PC with sample clips (the loop point and the sound level were checked). It has not been run on real Raspberry Pi hardware yet, so treat the first boot as a test; see the troubleshooting section of the guide.
