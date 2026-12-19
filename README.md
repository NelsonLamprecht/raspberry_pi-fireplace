# Video Loop for Raspberry Pi

Turn a Raspberry Pi 4B into a single-purpose video loop player: on boot it plays one video full screen on a loop on the HDMI output, with sound, and nothing else. The example clip is a fireplace, but any video works.

Use any clip, for example a fireplace such as a free one from [Pexels](https://www.pexels.com/video/burning-logs-in-a-fireplace-13270910/). A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and keeps the clip's own sound looped with the same cross-fade. The Pi then runs a small .NET host from boot that plays it with `mpv` straight to the screen, with no desktop, and restarts the player if it ever stops.

```bash
# 1. on your PC (needs the .NET SDK and ffmpeg)
dotnet run --project src/VideoLoop.Prep -c Release -- --input pexels-loop.mp4 --out loop.mp4

# 2. build the Pi host, copy to the Pi and install
./deploy/publish.sh   # Windows: .\deploy\publish.ps1
scp -r artifacts/pi loop.mp4 <user>@<host>.local:~/
ssh <user>@<host>.local 'cd pi && chmod +x install.sh VideoLoopHost && sudo ./install.sh ../loop.mp4 ./VideoLoopHost'
```

Step by step, with settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

Or skip the manual install: the **imager** writes Raspberry Pi OS straight to an SD card with the player, your video, Wi-Fi and SSH already set up, and mpv bundled so the first boot needs no network. It runs on Windows, macOS and Linux, with a window or on the command line: **[docs/IMAGER.md](docs/IMAGER.md)**.

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/VideoLoop.Prep` | The C# tool that prepares a clip: seamless loop, 1080p H.264, sound |
| `src/VideoLoop.Host` | The .NET service that runs on the Pi: starts mpv full screen on a loop, watches it, restarts it |
| `src/VideoLoop.Imager.Gui` | The imager with a window (Avalonia: Windows, macOS, Linux) |
| `src/VideoLoop.Imager` | The same imager on the command line (`videoloop-imager`) |
| `src/VideoLoop.Imager.Core` | What both imagers share: OS download, package bundling, disk writing, first-boot files |
| `tests/VideoLoop.Imager.Tests` | Tests for the imager parts that need no SD card |
| `deploy/` | The systemd service, HDMI sound setting, installer and publish scripts for the Pi |
| `docs/VIDEO.md` | The setup guide |
| `docs/IMAGER.md` | The imager guide |

## Status

The tool was built and tested on a PC with sample clips (the loop point and the sound level were checked). It has not been run on real Raspberry Pi hardware yet, so treat the first boot as a test; see the troubleshooting section of the guide.
