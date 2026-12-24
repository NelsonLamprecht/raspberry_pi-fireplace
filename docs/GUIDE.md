# Making and running cards

Run the PC commands in PowerShell from the repository root. Paths on the card, such as `videoloop/events.log`, are on its boot partition, the part a Windows PC can open. On the Pi that partition is `/boot/firmware`.

- [Prepare a clip](#prepare-a-clip)
- [Write a card](#write-a-card)
- [What the screen shows](#what-the-screen-shows)
- [Change the video or settings later](#change-the-video-or-settings-later)
- [Logs and tracing a card](#logs-and-tracing-a-card)
- [Troubleshooting](#troubleshooting)
- [All settings](#all-settings)

## Prepare a clip

Prep blends the end of the clip into the start, scales it to 1080p and keeps its sound. You need ffmpeg on your PATH.

```powershell
# HEVC: a smaller file, confirmed to play with hardware decoding on a Pi 4
dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv --codec hevc

# H.264, the default: faster to encode
dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv

# Smaller still: 30 fps and lower quality
dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv --codec hevc --fps 30 --crf 24

# A 10-minute loop, starting 5 minutes into the clip
dotnet run --project src/VideoLoop.Prep -c Release -- --input clip.mp4 --out out/loop.mkv --length 10m --start 5m
```

- **Always prepare AV1 clips.** The Pi 4 has no AV1 hardware decoder.
- **If you can see the loop point,** use a longer blend, such as `--fade 4`. The default is 2 seconds.
- **Keep the file under 4 GB.** The card's boot partition is FAT32, which cannot hold a bigger file.

Play `out/loop.mkv` on repeat on your PC before you write it. Prep also writes `out/loop.mkv.json`, a record of how the clip was made. See [all Prep options](#clip-preparation-options).

## Write a card

**1. Fill in your settings (optional).** The defaults play the video without a network. For anything else, copy the example and edit it:

```powershell
Copy-Item src/VideoLoop.Imager/imager.example.json imager.json
```

- Wi-Fi: `WifiSsid` and `WifiCountry`
- Remote login: an SSH key. `ssh-keygen -t ed25519` makes one where the imager looks for it.
- Your region: `Timezone` and `KeyboardLayout`

**2. Write the card.** Open PowerShell as administrator:

```powershell
dotnet run --project src/VideoLoop.Imager -- --video out/loop.mkv --image-tag image-vX.Y.Z-rcN
```

Without `--image-tag`, the imager takes the newest full release and skips prereleases. For a batch, set `ImageTag` in `imager.json`, so every card gets the same image.

**3. Answer the questions.** The imager asks for the Wi-Fi password if needed, then the disk and a hostname. It writes the card, reads it back to check it, and offers to write another.

### Which disks it offers

The imager only offers removable disks of up to 64 GB. It always refuses Disk 0, the Windows disk, the disk it runs from, and USB hard disks and SSDs.

You confirm by typing `ERASE` and the disk number, such as `ERASE 3`. **This wipes the whole disk.** To see every disk and why it is refused, use `--list`:

```powershell
dotnet run --project src/VideoLoop.Imager -- --list
```

### How secrets are handled

The card holds a key derived from the Wi-Fi password, not the password itself. That key still lets someone with the card join that network. A login password is stored only as a hash, and neither password is saved on your PC.

## What the screen shows

| When | What you see |
| --- | --- |
| First boot | "Loading", then "Setting up for the first time" with a progress bar while the video is copied. Keep the power on. |
| One restart | "Loading" again. This restart is planned: it switches on the read-only mode that protects the card. |
| Later boots | "Loading", then the video |

- **The fan runs for 5 seconds at every boot,** just before the video, so you can check it works. If the test fails, the video still starts.
- **The green LED** double-blinks during setup and blinks fast if setup failed.
- **If the video has not started after about a minute,** a login prompt replaces "Loading". On the first boot this waits until setup has finished.

## Change the video or settings later

The simplest way is to write the card again.

You can also do it over SSH. The card runs in read-only mode, the overlay, so **changes are lost at the next restart unless you switch the overlay off first**. Copying a large video while it is on also fills the Pi's memory.

**1. Switch the overlay off** on the Pi:

```bash
sudo raspi-config nonint disable_overlayfs
sudo reboot
```

**2. Copy the new video** from your PC, if you have one. Use your own user name and hostname:

```powershell
scp out/loop.mkv pi@<hostname>.local:
```

**3. Make the changes** on the Pi, then switch the overlay on again. Skip the lines you don't need:

```bash
sudo install -m 0644 ~/loop.mkv /opt/videoloop/video.mkv && rm ~/loop.mkv
sudo nano /opt/videoloop/appsettings.json
sudo systemctl restart videoloop    # check that the video plays
sudo raspi-config nonint enable_overlayfs
sudo reboot
```

`findmnt /` shows `overlay` when it is on and `ext4` when it is off. Without SSH, you can switch it off on a PC: delete `overlayroot=tmpfs` from the single line in `cmdline.txt`.

## Logs and tracing a card

| File or command | Where | What it tells you |
| --- | --- | --- |
| `videoloop/firstboot-log.txt` | Card | What the first boot did, and the error if it failed |
| `videoloop/boot2-status.txt` | Card | Whether read-only mode came up after the first restart |
| `videoloop/events.log` | Card | Player starts, stops and reasons, plus a `playback` line every 5 minutes. Survives power cuts. |
| `videoloop/events.log.1` | Card | The older part of that log. Together they cover the last 2 to 4 weeks of playing. |
| `videoloop/provenance.json` | Card, and `out/cards/` on your PC | The image, video, settings and imager version used for this card, without secrets |
| `/opt/videoloop/image-manifest.txt` | Pi, and the GitHub release | The commit, base image and every package in the image |
| `journalctl -u videoloop -b` | Pi | Detailed player messages from this boot only |

To trace a card, open `provenance.json`. `image.releaseTag` names the release and `image.buildCommit` the source code. `video.sha256` should match `sha256sum /opt/videoloop/video.mkv` on the Pi.

### Reading a playback line

```text
2026-12-20T18:09:12Z boot=3f2c9a1e up=338s playback decode=hardware hwdec=drm codec=hevc size=1920x1080 fps=60 display=60Hz dropped=12(+0) decoder-dropped=0(+0) delayed=4(+0) cpu=61.2C arm=1500MHz max=1500MHz throttled=0x0 fan=on
```

| Field | What to look for |
| --- | --- |
| `decode` | `hardware` is good. `cpu` means the video chip is not decoding the clip. |
| `dropped`, `decoder-dropped`, `delayed` | The number in brackets is the change since the last line. At or near `(+0)` means smooth playback. |
| `cpu` | Temperature. The Pi slows down at about 80 to 85 °C. |
| `throttled` | `0x0` means no power or heat problem since boot. See below. |
| `fan` | `on`, `off`, or `none` if fan control is not set up |

For `throttled`, look at the last digit for what is happening now: `1` low voltage, `2` speed capped, `4` throttled, `8` too warm. These add up, so `5` is low voltage and throttled. The digit five places from the right means the same for any time since boot, so `0x50000` is a past problem.

The date can be wrong, because the Pi has no clock battery. Use `boot` and `up` (seconds since power-on) to order lines. A `?` means the value could not be read.

## Troubleshooting

**Writing the card**

- **"No published release":** there is no full release yet. Name a prerelease with `--image-tag`.
- **The card is not offered:** run `--list` to see why.
- **"Could not lock":** close any Explorer window or program that uses the card.
- **"does not read back what was written":** try another card.

**First boot**

- **`FAILED` on screen, or a fast-blinking LED:** read `videoloop/firstboot-log.txt`. Write the card again, or fix the cause and retry on the Pi:

  ```bash
  sudo bash /opt/videoloop/firstboot.sh
  ```

  The video must still be in the card's `videoloop` folder as `video.mkv`. Don't run this after a successful first boot, because the setup removes that file.
- **It keeps restarting:** only one restart is planned. Check the power supply, then `firstboot-log.txt` and `events.log`.

**Picture and sound**

- **Black screen:** read the last lines of `events.log`. `player-stopped` gives the reason.
- **"Loading" does not go away:** delete `splash`, `quiet` and `loglevel=3` from the line in `cmdline.txt` to see the boot text.
- **Choppy video:** read the last `playback` line. If it says `decode=cpu`, prepare the clip as HEVC. Otherwise try `--fps 30` or `--size 1280x720`.
- **4K TV:** the player picks 1080p at 60 Hz if the TV offers it. This is not confirmed on a real TV. To use the TV's own choice, add `"--drm-mode=preferred"` to `ExtraArguments`.
- **No sound:** use the micro-HDMI port next to the power port, or set `HdmiPort` to 1. Check that the clip has sound with `ffprobe out/loop.mkv`. On the Pi, test with `speaker-test -c2 -D default`.

**The Pi**

- **Changes disappear after a restart:** [switch the overlay off](#change-the-video-or-settings-later) first.
- **`throttled` is not `0x0`:** for low voltage, use a better power supply. For heat, check the fan and airflow.
- **The fan does not spin at boot:** run `journalctl -u videoloop-fan-selftest -b`. "no gpio-fan" means fan control is off. If it says the fan was on, check the wiring and `FanGpioPin`.
- **You need a console on the TV:** run `sudo systemctl stop videoloop` over SSH.

## All settings

### Imager settings

Put these in `imager.json` in the repository root. Names are case-sensitive, and the imager warns about unknown ones. An option on the command line overrides the file.

| Setting | Default | Meaning | Option |
| --- | --- | --- | --- |
| **Image and video** | | | |
| `VideoPath` | `video.mkv` | The video to loop, relative to the repository root | `--video <file>` |
| `ImageTag` | empty | Use exactly this release. Empty means the newest full release. | `--image-tag <tag>` |
| `ImagePath` | empty | Use this `.img` or `.img.xz` file or `https://` address instead of a release. Needs a `.sha256` file next to it. Not together with `ImageTag`. | `--os-image <path or url>` |
| `ImageRepository` | `NelsonLamprecht/videoloop-raspberrypi` | The GitHub repository with the releases | |
| `CacheFolder` | `out/cache` | Where downloaded images are kept | |
| `VerifyAfterWrite` | `true` | Read the card back and check it | |
| `MaxDiskSizeGb` | `64` | The biggest disk the imager offers | |
| **Login and network** | | | |
| `HostnamePattern` | `videoloop-{rand}` | Suggested name. `{rand}` is 4 random characters, `{n}` the card number. | |
| `UserName` | `pi` | The login account | |
| `AskForPassword` | `false` | Ask for a login password. Without one, you can only log in with an SSH key. | |
| `EnableSsh` | `true` | Allow SSH | |
| `SshPublicKeyFiles` | `~/.ssh/id_ed25519.pub`, `~/.ssh/id_rsa.pub` | Keys that may log in. Missing files are skipped without a message. | |
| `SshPasswordLogin` | `false` | Allow SSH with a password too. Needs `AskForPassword`. | |
| `WifiSsid` | empty | Wi-Fi name. Empty means no Wi-Fi. | |
| `WifiCountry` | `US` | Two-letter country code for Wi-Fi | |
| `WifiHidden` | `false` | The network does not show its name | |
| `Timezone` | `America/Chicago` | Time zone | |
| `KeyboardLayout` | `us` | Keyboard layout | |
| **Picture and sound** | | | |
| `HdmiPort` | `0` | Sound output: `0` is the port next to USB-C power, `1` the other | |
| `Audio` | `true` | Play the sound | |
| `Volume` | `60` | 0 to 100 | |
| **System** | | | |
| `QuietBoot` | `true` | Show the loading screen instead of boot text | |
| `DisableBluetooth` | `true` | Switch Bluetooth off | |
| `ReadOnlyOverlay` | `true` | Protect the card from wear and power cuts | |
| `AutoUpdates` | `false` | Install security updates. Needs a network and `ReadOnlyOverlay` set to `false`. | |
| **Fan and button** | | | |
| `FanControl` | `true` | Switch a fan by temperature. Harmless without a fan. | `--fan`, `--no-fan` |
| `FanGpioPin` | `12` | Fan pin, GPIO 2 to 27. 12 is the RX420 case, 14 the official Pi 4 case fan. | `--fan-pin <gpio>` |
| `FanOnTemperatureC` | `70` | Fan on at this temperature, 40 to 85 °C. Off about 10 °C lower. | `--fan-temp <celsius>` |
| `FanSelfTest` | `true` | Run the fan for 5 seconds at every boot | `--fan-self-test`, `--no-fan-self-test` |
| `ShutdownButton` | `true` | A button from the pin to ground shuts the Pi down. Harmless without a button. | `--shutdown-button`, `--no-shutdown-button` |
| `ShutdownButtonGpioPin` | `3` | Button pin, GPIO 2 to 27. Only 3 can also wake the Pi, but it clashes with I2C. | `--shutdown-pin <gpio>` |

GPIO 3 is not yet confirmed as the RX420's power button. To check, hold the button and run `pinctrl get 3` on the Pi: it should show `lo`.

These options have no setting in the file:

| Option | Meaning |
| --- | --- |
| `--config <file>` | Use this settings file instead of `imager.json` |
| `--allow-unverified` | Write an `--os-image` that has no `.sha256` file |
| `--list` | Show the disks and stop |
| `--help` | Show the options |

### Player settings

These are in the `Player` section of `/opt/videoloop/appsettings.json` on the Pi. [Switch the overlay off](#change-the-video-or-settings-later) before you edit it. The imager sets `AudioDevice` and `Volume`, and adds `--aid=no` to `ExtraArguments` when `Audio` is `false`.

Settings marked * are not in the file; add them to change them.

| Setting | Default | Meaning |
| --- | --- | --- |
| `VideoPath` | `/opt/videoloop/video.mkv` | The video |
| `MpvPath` | `/usr/bin/mpv` | The player program |
| `AudioDevice` | `alsa/hdmi:CARD=vc4hdmi0,DEV=0` | Sound output. Use `vc4hdmi1` for the other port. |
| `AudioOutput` * | empty | mpv audio driver. Empty lets mpv choose. |
| `Volume` | `100` (the imager writes `60`) | 0 to 100 |
| `VideoOutput` | `gpu` | mpv video output |
| `HardwareDecoding` | `drm,auto-safe` | Decoders to try, in order. `no` uses the processor. |
| `ExtraArguments` | `--gpu-context=drm`, `--profile=fast` | Extra mpv options. Keep the first one: the picture needs it. |
| `Fullscreen` * | `true` | Fill the screen |
| `SocketPath` * | `/run/videoloop/mpv.sock` | How the host talks to mpv |
| `HealthCheckSeconds` * | `5` | Time between checks that the video is moving |
| `ReplyTimeoutSeconds` * | `3` | How long mpv gets to answer a check |
| `MaxMissedChecks` * | `3` | Failed checks in a row before a restart |
| `StartupGraceSeconds` * | `20` | How long mpv gets to start playing |
| `RestartDelaySeconds` * | `1` | Wait before the first restart. Doubles after each failure. |
| `MaxRestartDelaySeconds` * | `60` | Longest wait between restarts |
| `StableAfterSeconds` * | `60` | After playing this long, the wait starts over |
| `EventsLogPath` | `/boot/firmware/videoloop/events.log` | The event log. Empty switches it off. |
| `EventsLogMaxBytes` | `1048576` | Size at which the log moves to `events.log.1`. At least 4096. |
| `DiagnosticsIntervalSeconds` | `300` | Time between `playback` lines, 10 to 86400. `0` switches them off. |

A power cut during a write to `events.log` can, rarely, damage the boot partition. Fewer or no `playback` lines lower that risk.

### Clip preparation options

| Option | Default | Meaning |
| --- | --- | --- |
| `--input <file or url>` | required | The clip to prepare |
| `--out <file>` | `video.mkv` | The result. Set this, or you overwrite the default clip when you run from the repository root. |
| `--fade <seconds>` | `2` | Length of the blend at the loop point |
| `--length <time>` | whole clip | Length of the loop, such as `600`, `10m`, `1m30s` or `10:00` |
| `--start <time>` | `0` | Where in the clip to begin |
| `--audio <mode>` | `keep` | `keep` or `none` |
| `--size <WxH>` | `1920x1080` | Picture size, two even numbers. The clip is cropped to fill it. |
| `--fps <number>` | the clip's own | At most 60 by default, or 30 for sizes above 1080p |
| `--codec <name>` | `h264` | `h264` or `hevc` |
| `--crf <number>` | `18` for H.264, `22` for HEVC | Quality. Lower is better and bigger. |
| `--maxrate <rate>` | the clip's own, 1M to 10M | Peak bitrate, such as `8M` |
| `--preset <name>` | `slow` | Encoder speed, from `veryfast` to `veryslow` |
| `--ffmpeg <path>`, `--ffprobe <path>` | from PATH | Where the ffmpeg programs are |
| `--help` | | Show the options |
