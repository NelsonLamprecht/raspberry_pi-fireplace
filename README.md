# raspberry_pi-fireplace

Turn a Raspberry Pi 4B into a fireplace: on boot it plays a fireplace video full screen on a loop on the HDMI output, with crackling sound, and nothing else.

Use any fireplace clip, for example a free one from [Pexels](https://www.pexels.com/video/burning-logs-in-a-fireplace-13270910/). A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and adds crackling sound if the clip is silent. The Pi then plays it with `mpv` straight to the screen from boot, with no desktop.

```bash
# 1. on your PC (needs the .NET SDK and ffmpeg)
dotnet run --project src/Fireplace.Video -c Release -- --input pexels-fireplace.mp4 --out fireplace.mp4

# 2. copy to the Pi and install
scp fireplace.mp4 deploy/install-video.sh deploy/fireplace-video.service deploy/asound.conf <user>@<host>.local:~/
ssh <user>@<host>.local 'chmod +x install-video.sh && sudo ./install-video.sh ./fireplace.mp4'
```

Step by step, with settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/Fireplace.Video` | The C# tool that prepares a clip: seamless loop, 1080p H.264, sound |
| `deploy/` | The systemd service, HDMI sound setting and installer for the Pi |
| `docs/VIDEO.md` | The setup guide |

## Status

The tool was built and tested on a PC with sample clips (the loop point and the sound level were checked). It has not been run on real Raspberry Pi hardware yet, so treat the first boot as a test; see the troubleshooting section of the guide.
