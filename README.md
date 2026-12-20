# Video Loop for Raspberry Pi

Turn a Raspberry Pi 4B into a single-purpose video loop player: on boot it plays one video full screen on a loop on the HDMI output, with sound, and nothing else.

Use any video clip you have the rights to: one you filmed yourself, or one with a free licence, such as from [Pexels](https://www.pexels.com/videos/). A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and keeps the clip's own sound looped with the same cross-fade. The Pi then runs a small .NET host from boot that plays it with `mpv` straight to the screen, with no desktop, and restarts the player if it ever stops.

```bash
# 1. on your PC (needs the .NET SDK and ffmpeg); output goes to out/, which git ignores
mkdir -p out
dotnet run --project src/VideoLoop.Prep -c Release -- --input pexels-loop.mp4 --out out/loop.mkv

# 2. build the Pi host, copy to the Pi and install
./deploy/publish.sh   # Windows: .\deploy\publish.ps1
scp -r artifacts/pi out/loop.mkv <user>@<host>.local:~/
ssh <user>@<host>.local 'cd pi && chmod +x install.sh VideoLoopHost && sudo ./install.sh ../loop.mkv ./VideoLoopHost'
```

Step by step, with settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

Or skip the manual install: the **imager** writes a prebuilt Raspberry Pi OS image with the player and mpv preinstalled straight to an SD card, adds your video, Wi-Fi and SSH settings, and the first boot needs no network. Once set up, the card runs read-only (writes go to RAM), so pulling the power cannot corrupt it. The image is built by GitHub Actions and published as a release. It runs on the command line on Windows, macOS and Linux: **[docs/IMAGER.md](docs/IMAGER.md)**.

Every card is traceable: the image carries a manifest (git commit, base image, every package and version), and the imager writes a `provenance.json` (imager version, release, image and video SHA-256s, settings without secrets) to each card and to `out/cards/` in the repository. Pin a release with `ImageTag` so a whole batch of cards is identical. See [Provenance](docs/IMAGER.md#provenance-tracing-a-card) and [Pinning a release](docs/IMAGER.md#pinning-a-release).

## Preparing a clip

Prepare any clip the Pi cannot decode in hardware, such as AV1 (the Pi 4 has no AV1 hardware decoder). From the repository root, in PowerShell; the output goes to `out\`, which git ignores:

```powershell
mkdir -Force out

# H.264 (the default)
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv

# HEVC: smaller file, decoded in hardware on the Pi 4 and Pi 5
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc

# smaller still: lower frame rate, higher CRF (default CRF is 18 for H.264, 22 for HEVC)
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc --fps 30 --crf 24
```

Then choose `out\loop.mkv` as the **Video file** in the imager (`--video .\out\loop.mkv`). More examples: [docs/VIDEO.md](docs/VIDEO.md#preparing-a-clip-examples).

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/VideoLoop.Prep` | The C# tool that prepares a clip: seamless loop, 1080p H.264, sound |
| `src/VideoLoop.Host` | The .NET service that runs on the Pi: starts mpv full screen on a loop, watches it, restarts it |
| `src/VideoLoop.Imager` | The imager, on the command line (`videoloop-imager`: Windows, macOS, Linux) |
| `src/VideoLoop.Imager.Core` | The imager's working parts: image download, disk writing, first-boot files |
| `tests/VideoLoop.Imager.Tests` | Tests for the imager parts that need no SD card |
| `tests/VideoLoop.Prep.Tests` | Tests for the clip preparation tool that need no ffmpeg |
| `deploy/` | The systemd service, HDMI sound setting, installer and publish scripts for the Pi, the first-boot script (baked into the image), and `build-image.sh`, which builds the SD card image and its manifest |
| `.github/workflows/ci.yml` | Builds (warnings are errors), tests and shellchecks every pull request and every push to `main` |
| `.github/workflows/image.yml` | Tests, then builds the SD card image and attaches it with its `.sha256` and `.manifest.txt` to a release when an `image-vX.Y.Z` tag on a `main` commit is pushed |
| `Directory.Build.props` | Shared build settings: style rules as warnings, and the version (`0.1.0`) stamped with the git commit (`0.1.0+<commit>`, `-dirty` for uncommitted changes), which the host logs and the imager records on every card |
| `global.json` | Pins the .NET SDK to the 11.0 band (any newer 11.0 feature release is used) |
| `out/` | Not in git: local output, such as clips made by Prep (`out/loop.mkv`), `out/cards/`, the imager's record of every card written, and `out/cache/`, its downloaded images |
| `docs/VIDEO.md` | The setup guide |
| `docs/IMAGER.md` | The imager guide |

## Status

The tool was built and tested on a PC with sample clips (the loop point and the sound level were checked). It has not been run on real Raspberry Pi hardware yet, so treat the first boot as a test; see the troubleshooting section of the guide.
