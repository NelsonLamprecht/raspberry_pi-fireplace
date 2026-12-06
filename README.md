# raspberry_pi-fireplace

Turn a Raspberry Pi 4B into a fireplace: on boot it shows a full-screen fire on the HDMI output, with crackling sound, and nothing else.

![preview](docs/preview.png)

There are two ways to get the fire. Pick one.

## Option 1 (recommended): a real fireplace video on a loop

Use a real clip (for example a free one from Pexels). A small C# tool prepares it for the Pi: it blends the end into the start so the loop has no visible jump, converts it to 1080p H.264, and adds crackling sound if the clip is silent. The Pi then plays it full screen from boot with `mpv`, with no desktop.

```bash
dotnet run --project src/Fireplace.Video -c Release -- --input pexels-fireplace.mp4 --out fireplace.mp4
scp fireplace.mp4 deploy/install-video.sh deploy/fireplace-video.service deploy/asound.conf <user>@<host>.local:~/
ssh <user>@<host>.local 'chmod +x install-video.sh && sudo ./install-video.sh ./fireplace.mp4'
```

Step by step, with settings and troubleshooting: **[docs/VIDEO.md](docs/VIDEO.md)**.

## Option 2: a generated fire

A .NET 11 app that draws and animates the fire itself in real time, with synthesised crackle and sparks that fly when a pop is heard. It needs no video file and nothing to license, but it looks stylised rather than photographic. SDL2 draws straight to HDMI through DRM/KMS, and `dotnet publish` makes one self-contained `linux-arm64` file, so the Pi needs no .NET install.

```bash
./scripts/publish.sh            # builds out/linux-arm64
scp -r out/linux-arm64 pi@fireplace.local:~/fireplace
ssh pi@fireplace.local 'cd fireplace && sudo ./install.sh ./Fireplace'
```

Details: **[docs/SETUP.md](docs/SETUP.md)**. To try it on a desktop (needs SDL2): `dotnet run --project src/Fireplace -- --windowed`. Options: `--windowed`, `--size WxH`, `--render WxH`, `--volume 0..1` (or `FIREPLACE_VOLUME`), `--no-audio`, `--fps`. Esc or Q quits.

## What is in the repository

| Path | What it is |
| --- | --- |
| `src/Fireplace.Video` | Prepares a clip: seamless loop, 1080p H.264, sound |
| `src/Fireplace` | The generated-fire app |
| `deploy/` | systemd services, HDMI audio setting and install scripts for both options |
| `docs/` | Setup guides |

## Status

The tooling was built and tested on a PC (the loop seam and sound were checked on sample clips). Neither option has been run on real Raspberry Pi hardware yet, so treat the first boot as a test. See the troubleshooting sections of the guides.
