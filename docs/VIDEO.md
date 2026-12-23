# Play any video on a loop on the Pi

Video Loop turns a Pi into a single-purpose looping video player. Any video works. The clip is prepared so it loops without a visible jump and plays from boot on the Pi's HDMI output, with sound.

Two steps: **prepare** the clip on your PC (section 2), then **install** it on the Pi (section 4). Sections 1 and 3 are one-time setup.

## 0. The clip

Use any video clip. The repository includes one default clip, `video.mkv`, stored with [Git LFS](https://git-lfs.com/). After cloning, run `git lfs install` and `git lfs pull` to download it; without Git LFS, `video.mkv` is only a small text pointer file, not a playable video. Any other `*.mp4`, `*.mov` or `*.mkv` file is git-ignored so nobody commits one by accident; to add another clip on purpose you would have to force-add it (`git add -f`).

1. Get the clip in any format ffmpeg reads. 1920x1080 is enough, because the Pi plays 1080p; a 4K source only makes the preparation slower.
2. Save it next to the repository, for example as `clip.mp4`.

Longer clips hide the loop better. If the clip is short, the repetition is easier to notice, although the loop point itself is blended away.

## 1. One-time setup on your PC

- Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
- Install [ffmpeg](https://ffmpeg.org/download.html) so that both `ffmpeg` and `ffprobe` are on your PATH. On Windows: `winget install Gyan.FFmpeg`, then reopen the terminal.

## 2. Prepare the clip

From the repository folder (the output goes to `out/`, which git ignores; the tool creates the folder if it is missing):

```bash
dotnet run --project src/VideoLoop.Prep -c Release -- --input pexels-loop.mp4 --out out/loop.mkv
```

A long clip? `--length 10m` makes a 10-minute loop from the start of it; add `--start 5m` to begin elsewhere.

What it does, and what it prints first:

1. **Reads the clip**: length, frame rate, size, codec, video bitrate, and whether it has sound.
2. **Makes it loop.** The last 2 seconds are cross-dissolved into the first 2 seconds, and those first 2 seconds are then removed. When the player jumps from the end back to the start, the picture carries on smoothly. Change the length with `--fade 3`.
3. **Fits it to the Pi**: scales and crops to 1920x1080 and encodes H.264 High profile, level 4.2, 4:2:0. The frame rate is kept as filmed up to 60 fps (a 120 fps clip becomes 60 fps); for sizes bigger than 1920x1080 it is capped at 30 fps instead. Level 4.2 is the H.264 level for 1080p at 60 fps, and the Pi 4 can decode it (in hardware when the player manages it, otherwise on its four CPU cores). Choose a rate yourself with `--fps 30`, for example to make a smaller file.

   **Bitrate cap.** The peak bitrate is the clip's own video bitrate, at most 10 Mbit/s and at least 1 Mbit/s. Re-encoding cannot add detail that is not in the clip, so spending more bits than the clip had would only make a bigger file. When the output has fewer pixels per second than the clip (for example 4K to 1080p, or 60 to 30 fps), the cap is lowered by the same ratio. If the clip's bitrate is unknown, the cap is 10 Mbit/s. The tool prints the cap it chose (`Peak bitrate: 4.2 Mbit/s (the clip's own rate; --maxrate to change)`); set your own with `--maxrate 8M`.

   **HEVC.** `--codec hevc` encodes HEVC (H.265) Main profile, level 4.1 instead, which gives a noticeably smaller file at the same quality but takes longer to encode. The Pi 4 and the Pi 5 both have a hardware HEVC decoder. The Pi 5 has no H.264 hardware decoder at all, so HEVC is the better choice there. The default player settings try mpv's `drm` hardware decoder first and let the GPU draw the picture, which should keep 1080p60 HEVC smooth (not yet confirmed on a real Pi). If playback is choppy, see [Troubleshooting](#6-troubleshooting).
4. **Sound.** If the clip has its own sound, it is kept and looped with the same cross-fade, so there is no click at the loop point. A silent clip, which is common for stock footage, gives a silent loop. Use `--audio none` to drop the clip's sound on purpose.

While it encodes, it shows a progress line with the percentage, the encoded time, the speed and an estimate of the time left (`Encoding: 42.3%  16:22 / 38:42  speed 2.1x  ETA 9m 05s`).

Other options: `--codec hevc` (smaller file, slower encode), `--crf 16` (better quality, bigger file; the default is 18 for H.264 and 22 for HEVC), `--maxrate 8M` (peak bitrate; the default is the clip's own bitrate, at most 10M), `--preset veryfast` (quicker, bigger file), `--size 1280x720`, `--fps 30`, `--length 10m` (length of the finished loop; also `600`, `1m30s` or `10:00`; the tool reads that plus the `--fade` seconds of the clip, and uses the whole clip with a warning if it is shorter), `--start 5m` (where in the clip to begin; same forms, default the beginning). Run it with `--help` for the full list.

Next to the clip, Prep writes `out/loop.mkv.json`: a record of how it was made (the source's file name, size and SHA-256, every option, the frame rate, CRF and peak bitrate it chose, the exact ffmpeg command and ffmpeg's version, Prep's version and commit, and the time in UTC). The output is made bit-exact, so running Prep again on the same source with the same options and the same ffmpeg gives the same file, which the output SHA-256 in the record lets you check. Paths on your PC are cut down to file names in the record.

Preview `out/loop.mkv` on your PC with any video player set to repeat, and listen to the loop point.

### Preparing a clip: examples

Run these from the repository root. They are written for Windows PowerShell; on Linux or macOS use `/` instead of `\`. Everything after `--` goes to the tool, not to `dotnet`. They read the default clip `video.mkv` and write to `out\`, which git ignores; the tool creates that folder if it is missing.

**When you need to prepare a clip.** The Pi plays a file smoothly only if it can decode it in hardware. A source in a codec the Pi has no decoder for needs preparing; the main example is **AV1**, because the Pi 4 has no AV1 hardware decoder. Preparing re-encodes the clip to H.264 or HEVC, which the Pi can play.

Default H.264 (no `--codec`):

```powershell
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv
```

HEVC, which gives a smaller file and is decoded in hardware on both the Pi 4 and the Pi 5 (the Pi 5 has no H.264 hardware decoder):

```powershell
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc
```

**A smaller file.** Two options trade quality for size:

- `--fps 30` lowers the frame rate (by default the clip's own rate is kept, up to 60 fps at 1080p).
- `--crf 24` raises the CRF. A higher CRF gives a smaller file at lower quality. The default is 18 for H.264 and 22 for HEVC.

Both together, with HEVC:

```powershell
dotnet run --project .\src\VideoLoop.Prep -c Release -- --input .\video.mkv --out .\out\loop.mkv --codec hevc --fps 30 --crf 24
```

**Then write the card.** Pass the clip to the imager with `--video .\out\loop.mkv` (or set `VideoPath` in `imager.json`); see [IMAGER.md](IMAGER.md).

## 3. One-time setup of the Pi

Use **Raspberry Pi OS Lite (64-bit)** (Debian 13 "Trixie"). It has no desktop, uses about 2 GB of the 16 GB card, and the Pi's video and HDMI sound drivers work out of the box, so it is the least work to get right. Ubuntu Server 26.04 LTS for Raspberry Pi should also work with the same steps (it uses `apt` and systemd too), but it is heavier and boots slower.

1. Install Raspberry Pi Imager on your PC and choose **Raspberry Pi 4**, then **Raspberry Pi OS Lite (64-bit)**.
2. In the customisation step set a hostname (for example `videoloop`), a user and password, Wi-Fi if needed, and **enable SSH**.
3. Write the card, put it in the Pi and connect it to the TV.

Plug the Pi into the TV's HDMI input (on a Pi 4, port **HDMI 0**, the micro-HDMI connector closest to the USB-C power port, gives sound with the default settings) and power it on.

## 4. Install on the Pi

A small .NET program, the **video loop host**, starts at boot, launches `mpv` full screen on a loop, checks on it every few seconds, and restarts it if it exits or freezes (waiting a little longer after each repeated failure, up to a minute).

On your PC, build the host for the Pi (needs the .NET 11 SDK; the Pi needs no .NET install). From the repository root:

```powershell
.\deploy\publish.ps1        # Windows (on Linux or macOS: ./deploy/publish.sh)
```

This gathers everything the Pi needs into `artifacts/pi`. Copy that folder and the video over (here the clip prepared in step 2; to use the default clip as it is, copy `video.mkv` and pass `../video.mkv` instead), then run the installer:

```bash
scp -r artifacts/pi out/loop.mkv <user>@<hostname>.local:~/
ssh <user>@<hostname>.local
cd pi && chmod +x install.sh VideoLoopHost && sudo ./install.sh ../loop.mkv ./VideoLoopHost
```

The installer:

- installs `mpv` (the player) and the sound tools,
- creates an unprivileged `videoloop` user,
- puts the clip at `/opt/videoloop/video.mkv`, the host at `/opt/videoloop/VideoLoopHost` and its settings at `/opt/videoloop/appsettings.json` (an existing settings file is kept),
- makes HDMI the default sound output (`/etc/asound.conf`),
- installs and starts `videoloop.service`, which runs the host on every boot and turns off the login prompt on the screen,
- installs `videoloop-fan-selftest.service`, which runs the fan at full speed for 5 s at every boot, just before the video starts, so you can see or hear that it works. It needs the `gpio-fan` overlay in `/boot/firmware/config.txt` (the imager writes it) and skips itself without it; an empty `/boot/firmware/videoloop/no-fan-self-test.txt` switches it off.

The video should start within a few seconds. After a reboot it comes back by itself. A normal Pi OS Lite boot takes roughly 15 to 25 seconds before the video appears.

To replace the clip later: copy the new file to `/opt/videoloop/video.mkv` and run `sudo systemctl restart videoloop`. To update the host, run the publish step and the installer again.

## 5. Settings

Settings are in `/opt/videoloop/appsettings.json`, in the `Player` section. After editing, run `sudo systemctl restart videoloop`.

| What | How |
| --- | --- |
| Volume | The TV's volume is the easiest. In software: `Volume` (0 to 100). |
| Other HDMI port | Change `vc4hdmi0` to `vc4hdmi1` in `AudioDevice` and in `/etc/asound.conf`. |
| Another clip | `VideoPath`. |
| Restart behaviour | `HealthCheckSeconds`, `MaxMissedChecks`, `RestartDelaySeconds`, `MaxRestartDelaySeconds` and the others are explained in `src/VideoLoop.Host/PlayerOptions.cs`. |
| Event log | `EventsLogPath` (default `/boot/firmware/videoloop/events.log`; empty switches it off) and `EventsLogMaxBytes` (default 262144, 256 KB). See [The event log](#the-event-log-player-restarts-after-a-power-cut). |
| Diagnostics log | `DiagnosticsLogPath` (default `/boot/firmware/videoloop/diagnostics.log`; empty switches it off), `DiagnosticsLogMaxBytes` (default 262144, 256 KB) and `DiagnosticsIntervalSeconds` (default 300, at least 10). See [The diagnostics log](#the-diagnostics-log-gpu-decoding-and-dropped-frames). |
| Stop it, to get a console | `sudo systemctl stop videoloop` over SSH. |
| Turn it off for good | `sudo systemctl disable --now videoloop` |

### Optional: a cleaner boot (hide the Pi's boot messages)

Not needed, and not tested here. If you want less text before the video appears, add the following to the single line in `/boot/firmware/cmdline.txt` (keep it all on one line, separated by spaces) and reboot:

```
quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0
```

and add `disable_splash=1` as a line in `/boot/firmware/config.txt`. The loading screen of a card written with the imager is part of its image; `install.sh` does not add it.

## 6. Troubleshooting

This setup was assembled to the documentation but **has not been run on real Pi hardware yet**, so please treat the first boot as a test.

- **Is first boot done?** The screen shows "Setting up for the first time" with a progress bar, then "Loading" while the Pi restarts once, then the video (see [What the screen shows](IMAGER.md#what-the-screen-shows)); with `QuietBoot` off it shows `[Video Loop]` progress lines instead. The green LED double-blinks (heartbeat) while setting up, blinks fast if first boot failed, and returns to normal (disk activity) when done. On later boots a `Video Loop first boot: OK` or `FAILED` line appears above the login prompt; on failure read `videoloop/firstboot-log.txt` on the card's boot partition from a PC.
- **Later status:** log in and run `journalctl -u videoloop -f` to follow the player's messages live.
- **Is the fan working?** It runs for 5 s at every boot, just before the video starts. `journalctl -u videoloop-fan-selftest -b` shows what the test did (`no gpio-fan, skipping` = no fan overlay in `config.txt`). The service is part of the image, so a card needs an image release that includes it.
- **Changes disappear after a restart (card written with the imager):** the image switches on a read-only overlay after first boot, so writes go to RAM. Switch it off with `sudo raspi-config nonint disable_overlayfs` and restart before changing anything; see [Read-only overlay](IMAGER.md#read-only-overlay).
- **Black screen:** `journalctl -u videoloop -b` shows the host's messages (it logs every start, restart and the reason) and mpv's. Make sure `/boot/firmware/config.txt` has `dtoverlay=vc4-kms-v3d` (the default) and not `vc4-fkms-v3d`.
- **Is it decoding on the GPU? Is it smooth?** Read the last lines of `videoloop/diagnostics.log` on the boot partition, on a PC or with `tail /boot/firmware/videoloop/diagnostics.log`. `decode=hardware` means the Pi's video chip decodes the clip, `decode=cpu` means software. A `(+0)` or close to it after `dropped=` on every line means it plays smoothly. See [The diagnostics log](#the-diagnostics-log-gpu-decoding-and-dropped-frames).
- **"No such hwdec" or video choppy:** try `mpv --hwdec=help` and `mpv --vo=help` on the Pi to see what your mpv supports. As a test, run mpv by hand over SSH after `sudo systemctl stop videoloop`: `sudo -u videoloop mpv --vo=gpu --gpu-context=drm --profile=fast --hwdec=drm,auto-safe --fullscreen --loop-file=inf /opt/videoloop/video.mkv`. These are the default settings: the GPU draws the picture, `--profile=fast` keeps its work light (cheaper scaling, no dithering), and `auto-safe` takes over for clips the `drm` decoder cannot play, such as H.264. They have not been confirmed on a real Pi yet. To go back to the old ones, set `"VideoOutput": "drm"` and `"HardwareDecoding": "auto-safe"` in `/opt/videoloop/appsettings.json` and remove both `"--gpu-context=drm"` and `"--profile=fast"` from `ExtraArguments`. You can set `HardwareDecoding` to `no` in `appsettings.json` to compare. If it only stutters, prepare a lighter clip with `--size 1280x720`.
- **4K TV:** the player switches the output to 1080p at 60 Hz if the TV offers it, because a Pi 4 otherwise picks 4K at 30 Hz, which loses half the frames of a 60 fps clip. Not yet confirmed on a real 4K TV. To turn it off, add `"--drm-mode=preferred"` to `ExtraArguments`. This is part of the host program, so unlike the settings it needs a new image.
- **No sound:** `aplay -l` should list `vc4hdmi0` and `vc4hdmi1`. Test with `speaker-test -c2 -D default`. Check the TV input and that the clip has an audio track: `ffprobe video.mkv`.
- **What happened before the power was pulled?** The journal is kept in RAM (see below), so it starts empty at every boot. Read `videoloop/events.log` on the boot partition instead, on a PC or with `cat /boot/firmware/videoloop/events.log`; see [The event log](#the-event-log-player-restarts-after-a-power-cut).
- **Keeps restarting:** the log line "Player stopped after ..." gives the reason (mpv exited with a code, or did not answer or advance). A "video file not found" message means `VideoPath` is wrong.
- **Permission denied on /dev/dri:** `id videoloop` should list `video` and `render`.
- **A visible jump at the loop point:** raise `--fade` (for example 3 or 4) when preparing, or use a longer source clip.
- **Prepared file is bigger than the source:** the peak bitrate is capped at the clip's own bitrate (the `Peak bitrate:` line shows the cap), but a short clip can still come out a little bigger, and a clip whose bitrate ffprobe cannot read gets the 10 Mbit/s default. For a smaller file use `--codec hevc`, a higher `--crf` (20 to 23), `--fps 30` for a 60 fps clip, or a lower `--maxrate`.
- **Prepare step fails:** it prints ffmpeg's message. Missing `ffprobe` or `ffmpeg` is the usual cause (see section 1).

### The event log: player restarts after a power cut

On a card written with the imager the system journal lives in RAM (`/etc/systemd/journald.conf.d/videoloop.conf`: `Storage=volatile`, at most 32 MB), because the read-only overlay keeps the root file system in RAM anyway. That means `journalctl` only ever shows the current boot. So the host also appends one line per event to `videoloop/events.log` on the boot partition, which stays writable and survives power cuts:

```
2026-12-20T18:04:11Z boot=3f2c9a1e up=37s host-started version=0.1.0+3f2c...
2026-12-20T18:04:12Z boot=3f2c9a1e up=38s mpv-started pid=812
2026-12-20T21:17:40Z boot=3f2c9a1e up=11645s player-stopped ran=11628s restart=1 in=1s reason=mpv exited with code 1
```

- The date is the Pi's clock, which can be wrong without network (the Pi 4 has no battery-backed clock). `boot=` (the start of the boot ID) groups the lines of one boot and `up=` (seconds since power-on) orders them, and both are always right.
- Events: `host-started`, `mpv-started`, `player-stopped` (with how long it ran, the restart number, the wait and the reason) and `host-stopping`.
- When the file reaches 256 KB (`EventsLogMaxBytes`; several thousand lines) it becomes `events.log.1`, replacing the older one, and a new `events.log` starts.
- The player runs as the unprivileged `videoloop` user, which cannot write to the boot partition, so systemd opens exactly these two files for it (`OpenFile=` in `videoloop.service`; `firstboot.sh` creates them). With a different `EventsLogPath`, the `videoloop` user must be able to write there.
- Writing never affects playback: a failure is logged once in the journal and otherwise ignored. A Pi set up by hand with `install.sh` has no `/boot/firmware/videoloop` folder, so there the event log stays off after that one warning.
- The boot partition is FAT and stays writable, so a power cut in the instant a line is being written can, rarely, damage that partition. This log writes only one short line per player event; the [diagnostics log](#the-diagnostics-log-gpu-decoding-and-dropped-frames) writes every 5 minutes, so it carries more of that risk. Set both `EventsLogPath` and `DiagnosticsLogPath` to `""` to have the player write nothing to the card at all.

### The diagnostics log: GPU decoding and dropped frames

About 1 minute after the player starts, and then every 5 minutes (`DiagnosticsIntervalSeconds`), the host appends one line to `videoloop/diagnostics.log` on the boot partition:

```
2026-12-22T18:09:12Z boot=3f2c9a1e up=338s playback decode=hardware hwdec=v4l2m2m-copy codec=h264 size=1920x1080 fps=60 display=60Hz dropped=12(+3) decoder-dropped=0(+0) delayed=4(+1) cpu=61.2C arm=1500MHz max=1500MHz throttled=0x0 fan=on
```

The date, `boot=` and `up=` are the same as in the event log. The rest:

| Field | Meaning |
| --- | --- |
| `decode`, `hwdec` | `decode=hardware`: the Pi's video chip decodes the clip. `decode=cpu`: software decoding (`hwdec=no`). `-copy` in `hwdec` means finished frames are copied to memory before being shown. |
| `codec`, `size`, `fps`, `display` | The clip's codec, picture size and frame rate, and the screen's refresh rate. |
| `dropped` | Frames mpv's video output dropped. |
| `decoder-dropped` | Frames the decoder dropped. |
| `delayed` | Frames shown late. |
| `cpu` | Processor temperature in °C. |
| `arm`, `max` | The processor clock now, and the highest clock allowed: 1500 with `arm_boost=0`, 1800 with boost on a Pi 4 that supports it. |
| `throttled` | `0x0`: no throttling or low voltage since boot. Otherwise a sum of the bits below. |
| `fan` | `on`, `off`, or `none` (no `gpio-fan` overlay). |

- The three frame counts give the total since mpv started, then in brackets the change since the previous line. mpv's own counters restart at every loop, so the host checks them every 5 seconds and adds them up. A steady `(+0)`, or close to it, means smooth playback.
- `throttled` bits: `0x1` low voltage now, `0x2` clock capped now, `0x4` throttled now, `0x8` soft temperature limit now. The same bits shifted by 16 (`0x10000`, `0x20000`, `0x40000`, `0x80000`) mean it has happened since boot.
- `?` means a value could not be read. `mpv=not-answering` replaces the mpv values if the player did not answer.
- Past 256 KB (`DiagnosticsLogMaxBytes`) the file becomes `diagnostics.log.1`, replacing the older one, so the two never take more than about 512 KB. At roughly 240 bytes a line and 288 lines a day, one file holds about 3 days, so the last 3 to 6 days of playing are kept. A shorter interval keeps less.
- It writes far more often than the event log, so a power cut is more likely to land on a write and, rarely, damage the FAT boot partition. Set `DiagnosticsLogPath` to `""` to switch it off, or raise `DiagnosticsIntervalSeconds`.
- A card needs an image release that includes this version of the player.

