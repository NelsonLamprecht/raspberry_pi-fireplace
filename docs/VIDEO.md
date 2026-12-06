# Play a real fireplace video on the Pi, on a loop

This is the realistic option: a real fireplace clip (for example a free one from Pexels), prepared so it loops without a visible jump and plays from boot on the Pi's HDMI output, with sound.

Two steps: **prepare** the clip on your PC (section 2), then **install** it on the Pi (section 4). Sections 1 and 3 are one-time setup.

## 0. The clip

Pexels videos are free to use under the [Pexels license](https://www.pexels.com/license/). Please read it yourself before relying on it. This repository does not contain the clip, and `*.mp4` files are git-ignored so nobody commits one by accident.

1. Open the clip page in your browser: <https://www.pexels.com/video/burning-logs-in-a-fireplace-13270910/>
2. Use **Free Download** and pick a size. 1920x1080 (HD) is enough, because the Pi plays 1080p; a 4K download only makes the preparation slower.
3. Save it next to the repository, for example as `pexels-fireplace.mp4`.

Longer clips hide the loop better. If the clip is short, the repetition is easier to notice, although the loop point itself is blended away.

## 1. One-time setup on your PC

- Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
- Install [ffmpeg](https://ffmpeg.org/download.html) so that both `ffmpeg` and `ffprobe` are on your PATH. On Windows: `winget install Gyan.FFmpeg`, then reopen the terminal.

## 2. Prepare the clip

From the repository folder:

```bash
dotnet run --project src/Fireplace.Video -c Release -- --input pexels-fireplace.mp4 --out fireplace.mp4
```

What it does, and what it prints first:

1. **Reads the clip**: length, frame rate, size, and whether it has sound.
2. **Makes it loop.** The last 2 seconds are cross-dissolved into the first 2 seconds, and those first 2 seconds are then removed. When the player jumps from the end back to the start, the picture carries on smoothly. Change the length with `--fade 3`.
3. **Fits it to the Pi**: scales and crops to 1920x1080 and encodes H.264 High profile, level 4.1, 4:2:0, at most 10 Mbit/s. The Pi 4 can decode this (in hardware when the player manages it, otherwise on its four CPU cores).
4. **Sound.** If the clip has its own sound, it is kept and looped with the same cross-fade. If it is silent, which is common for stock footage, crackling fire sound is generated with the same synthesiser as the live app and looped without a click. Choose with `--audio keep`, `--audio synth` or `--audio none`. The generated level is `--volume 0.8`.

Other options: `--crf 16` (better quality, bigger file), `--preset veryfast` (quicker, bigger file), `--size 1280x720`. Run it with `--help` for the full list.

Preview `fireplace.mp4` on your PC with any video player set to repeat, and listen to the loop point.

> Want your own crackle recording instead of the generated one? Add it to the clip yourself first with ffmpeg, then use `--audio keep`.

## 3. One-time setup of the Pi

Use **Raspberry Pi OS Lite (64-bit)**. The reasons and the flashing steps are in [SETUP.md](SETUP.md) sections 1 and 2: in Raspberry Pi Imager choose Raspberry Pi 4, then Raspberry Pi OS Lite (64-bit), and in the customisation step set a hostname, user, Wi-Fi and enable SSH.

Plug the Pi into the TV's HDMI input (on a Pi 4, port **HDMI 0**, the micro-HDMI connector closest to the USB-C power port, gives sound with the default settings) and power it on.

## 4. Install on the Pi

Copy the video and the install files over, then run the installer:

```bash
scp fireplace.mp4 deploy/install-video.sh deploy/fireplace-video.service deploy/asound.conf <user>@<hostname>.local:~/
ssh <user>@<hostname>.local
chmod +x install-video.sh && sudo ./install-video.sh ./fireplace.mp4
```

The installer:

- installs `mpv` (the player) and the sound tools,
- creates an unprivileged `fireplace` user,
- puts the clip at `/opt/fireplace/fireplace.mp4`,
- makes HDMI the default sound output (`/etc/asound.conf`),
- installs and starts `fireplace-video.service`, which runs on every boot, restarts if it ever crashes, and turns off the login prompt on the screen.

The video should start within a few seconds. After a reboot it comes back by itself. A normal Pi OS Lite boot takes roughly 15 to 25 seconds before the video appears.

To replace the clip later: copy the new file to `/opt/fireplace/fireplace.mp4` and run `sudo systemctl restart fireplace-video`.

## 5. Settings

| What | How |
| --- | --- |
| Volume | The TV's volume is the easiest. In software: edit `--volume=100` in `/etc/systemd/system/fireplace-video.service` (0 to 100), then `sudo systemctl daemon-reload && sudo systemctl restart fireplace-video`. |
| Other HDMI port | Change `vc4hdmi0` to `vc4hdmi1` in both `/etc/asound.conf` and the service file. |
| Stop it, to get a console | `sudo systemctl stop fireplace-video` over SSH. |
| Turn it off for good | `sudo systemctl disable --now fireplace-video` |

### Optional: a cleaner boot (hide the Pi's boot messages)

Not needed, and not tested here. If you want less text before the video appears, add the following to the single line in `/boot/firmware/cmdline.txt` (keep it all on one line, separated by spaces) and reboot:

```
quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0
```

and add `disable_splash=1` as a line in `/boot/firmware/config.txt`.

## 6. Troubleshooting

This setup was assembled to the documentation but **has not been run on real Pi hardware yet**, so please treat the first boot as a test.

- **Black screen:** `journalctl -u fireplace-video -b` shows mpv's messages. Make sure `/boot/firmware/config.txt` has `dtoverlay=vc4-kms-v3d` (the default) and not `vc4-fkms-v3d`.
- **"No such hwdec" or video choppy:** try `mpv --hwdec=help` and `mpv --vo=help` on the Pi to see what your mpv supports. As a test, run it by hand over SSH after `sudo systemctl stop fireplace-video`: `sudo -u fireplace mpv --vo=drm --fullscreen --loop-file=inf /opt/fireplace/fireplace.mp4`. If it only stutters, prepare a lighter clip with `--size 1280x720`.
- **No sound:** `aplay -l` should list `vc4hdmi0` and `vc4hdmi1`. Test with `speaker-test -c2 -D default`. Check the TV input and that the clip has an audio track: `ffprobe fireplace.mp4`.
- **Permission denied on /dev/dri:** `id fireplace` should list `video` and `render`.
- **A visible jump at the loop point:** raise `--fade` (for example 3 or 4) when preparing, or use a longer source clip.
- **Prepare step fails:** it prints ffmpeg's message. Missing `ffprobe` or `ffmpeg` is the usual cause (see section 1).

## 7. The generated-fire alternative

The live generated fire from the first version of this project is still in the repository and described in [SETUP.md](SETUP.md). It needs no video file, but it looks stylised. `install-video.sh` switches its service off, and `install.sh` switches the video off again.
