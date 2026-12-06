# raspberry_pi-fireplace

A full-screen, animated wood fireplace with crackling audio for the Raspberry Pi 4B, written in C# on .NET 11.

![preview](docs/preview.png)

- **Everything is procedural.** The bricks, logs, flames, sparks and embers are drawn by code, and the roar, crackles and pops are synthesised live. There are no image or audio files, so nothing needs licensing.
- **No desktop needed.** SDL2 draws straight to the HDMI output through DRM/KMS and plays sound through ALSA.
- **Self-contained.** `dotnet publish` produces one `linux-arm64` binary, so the Pi needs no .NET install.
- **Pops and sparks are in sync.** When a loud pop plays, a burst of sparks flies up.

Start with [docs/SETUP.md](docs/SETUP.md) for the OS choice, flashing, install and troubleshooting.

## Quick start

On any computer with the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0):

```bash
./scripts/publish.sh            # builds out/linux-arm64
scp -r out/linux-arm64 pi@fireplace.local:~/fireplace
ssh pi@fireplace.local 'cd fireplace && sudo ./install.sh ./Fireplace'
```

To try it on a desktop (needs `libsdl2`): `dotnet run --project src/Fireplace -- --windowed`

## Options

`--windowed`, `--size WxH`, `--render WxH` (default 480x270; 640x360 looks sharper), `--volume 0..1` (or `FIREPLACE_VOLUME`), `--no-audio`, `--fps`, `--audio-device`, `--video-driver`, `--audio-driver`. Esc or Q quits.

## Make a video and sound file

`src/Fireplace.Export` renders the same fire offline into a seamlessly looping MP4 with audio (needs ffmpeg). See section 10 of [docs/SETUP.md](docs/SETUP.md).

```bash
dotnet run --project src/Fireplace.Export -c Release -- --seconds 600 --out fireplace.mp4
```

For a photo-real look, `src/Fireplace.Blender` renders a simulated fire in Blender. See section 11 of [docs/SETUP.md](docs/SETUP.md). This part is experimental.

`src/Fireplace.Unreal` does the same with Unreal Engine 5 (Niagara Fluids fire, Lumen lighting, Movie Render Queue). See section 12 of [docs/SETUP.md](docs/SETUP.md). Also experimental.

