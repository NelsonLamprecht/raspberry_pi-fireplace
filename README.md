# raspberry_pi-fireplace

Turn a Raspberry Pi 4B into a fireplace: on boot it plays a fireplace video full screen on a loop on the HDMI output, with crackling sound, and nothing else.

Use any fireplace clip, for example a free one from [Pexels](https://www.pexels.com/video/burning-logs-in-a-fireplace-13270910/). A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and adds crackling sound if the clip is silent. The Pi then runs a small .NET host from boot that plays it with `mpv` straight to the screen, with no desktop, and restarts the player if it ever stops.

```bash
# 1. on your PC (needs the .NET SDK and ffmpeg)
dotnet run --project src/Fireplace.Video -c Release -- --input pexels-fireplace.mp4 --out fireplace.mp4

# 2. build the Pi host, copy to the Pi and install
./deploy/publish.sh   # Windows: .\deploy\publish.ps1
scp -r artifacts/pi fireplace.mp4 <user>@<host>.local:~/
ssh <user>@<host>.local 'cd pi && chmod +x install-video.sh FireplaceHost && sudo ./install-video.sh ../fireplace.mp4 ./FireplaceHost'
```

Step by step, with settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/Fireplace.Video` | The C# tool that prepares a clip: seamless loop, 1080p H.264, sound |
| `src/Fireplace.Host` | The .NET service that runs on the Pi: starts mpv full screen on a loop, watches it, restarts it |
| `deploy/` | The systemd service, HDMI sound setting, installer and publish scripts for the Pi |
| `docs/VIDEO.md` | The setup guide |

## Status

The tool was built and tested on a PC with sample clips (the loop point and the sound level were checked). It has not been run on real Raspberry Pi hardware yet, so treat the first boot as a test; see the troubleshooting section of the guide.
