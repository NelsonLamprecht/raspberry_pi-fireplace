# Video Loop for Raspberry Pi

Write an SD card, put it in a Raspberry Pi 4 and turn it on. It plays one video in a smooth loop, full screen with sound, with no network and no desktop.

## What you need

- A Raspberry Pi 4 and an SD card of at most 64 GB (you can raise that limit)
- A Windows PC with the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- [ffmpeg](https://ffmpeg.org/download.html), only to prepare a clip: `winget install Gyan.FFmpeg`
- [Git LFS](https://git-lfs.com/), only for the default clip `video.mkv`: run `git lfs install`, then `git lfs pull`

## How to make a card

Run the commands in PowerShell from the repository root.

**1. Prepare a clip.** This hides the loop point and converts the clip to a format the Pi plays well.

```powershell
dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv --codec hevc
```

**2. Write the card.** Open PowerShell as administrator. Replace the tag with one from the [releases page](https://github.com/NelsonLamprecht/videoloop-raspberrypi/releases).

```powershell
dotnet run --project src/VideoLoop.Imager -- --video out/loop.mkv --image-tag image-vX.Y.Z-rcN
```

> All releases so far are prereleases. The imager skips those unless you name one, so you need `--image-tag` until there is a full release.

For Wi-Fi, SSH or another time zone, [fill in `imager.json`](docs/GUIDE.md#write-a-card) first.

**3. Power on.** Put the card in the Pi and connect the TV to the micro-HDMI port next to the USB-C power port. You see "Loading", then a setup screen with a progress bar, then one restart, then the video. Later boots go straight from "Loading" to the video.

## If something is wrong

Put the card in a PC and open the `videoloop` folder on its boot partition. `firstboot-log.txt` covers the first boot and `events.log` covers playback. Then see [Troubleshooting](docs/GUIDE.md#troubleshooting).

## More

- [docs/GUIDE.md](docs/GUIDE.md): making and running cards, logs, troubleshooting and all settings
- [docs/BUILDING.md](docs/BUILDING.md): tests, building the image and making a release

## What is in the repository

| Folder | What it is |
| --- | --- |
| `src/VideoLoop.Prep` | Prepares a clip |
| `src/VideoLoop.Imager` | Writes the card (command line) |
| `src/VideoLoop.Imager.Core` | The imager's working parts |
| `src/VideoLoop.Host` | Runs on the Pi, starts the player and watches it |
| `tests/` | Tests that need no Pi, SD card or ffmpeg |
| `deploy/` | Builds the SD card image, plus the scripts and services in it |
| `.github/` | Checks, image builds and releases on GitHub |
| `docs/` | The guides and the source code offer |
| `out/` | Your prepared clips, downloaded images and card records (not in git) |

## Status

Works: a Pi 4 in an NComputing RX420 case, with image rc11, plays a 1080p60 HEVC clip with hardware decoding.

Not yet confirmed on a real Pi:

- long runs
- a 4K TV
- the case's power button on GPIO 3
- changes made since rc11

## Future ideas

Ideas, not commitments. None of this exists yet. Today, each card can already hold a different video.

**First principle:** every player works fully without a network, as today. A network only adds updates.

**Goal:** several players in different places, each with the same or a different video, such as menu boards.

- **Remote updates:** one online list says which player shows which video. Each player fetches a new video, checks it, and only then switches. If anything fails, it keeps the old one. It reports now and then what it plays.
- **Schedules:** swap whole prebuilt videos by time of day, such as breakfast, lunch and a default. Download them ahead of time. The Pi 4 has no battery-backed clock, so it plays the default until it knows the time. Each place needs its own time zone.
- **Dynamic content (from an API):** build the video once centrally and distribute it, not on each Pi. The Pi could draw small changing text over the video (not tried yet).
- **Always offline places:** load new videos from a USB stick. Add a clock module for schedules.

Possible steps:

1. Test networking on one Pi.
2. Fetch a new video from online storage.
3. Add the list for many players.
4. Add schedules.
5. Add reporting.

Before building a web dashboard or a price editor, compare existing signage products.

## Licenses

Video Loop's own code is under the [MIT license](LICENSE). The SD card image also contains open-source software under other licenses, including GPL and LGPL (the Linux kernel, mpv, FFmpeg and more), plus Raspberry Pi's redistributable firmware. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Every image release carries the complete corresponding source code as `videoloop-<version>-sources.tar.part-*` files on the same GitHub release. [docs/SOURCE-OFFER.md](docs/SOURCE-OFFER.md) has the written offer that goes with it.
