# Setup guide: Raspberry Pi 4B fireplace appliance (generated fire)

> **Looking for the realistic version?** Playing a real fireplace video on a loop is covered in [VIDEO.md](VIDEO.md). This guide is for the live generated fire; the OS choice and flashing steps (sections 1 and 2) are the same for both.

## 1. Which OS

**Recommended: Raspberry Pi OS Lite (64-bit, Debian 13 "Trixie").**
It has no desktop, uses about 2 GB of the card, has working HDMI audio and the KMS video driver out of the box, and `libsdl2` is one `apt` away. It fits a 16 GB card with plenty of room.

**Alternative: Ubuntu Server 26.04 LTS for Raspberry Pi (arm64).** It also works with the same steps (use `apt` and the same service file). It is a little heavier, and the first boot is slower because of cloud-init.

You do not need the OS to provide .NET. The app is published self-contained, with the runtime inside the binary. Only `libsdl2` is installed on the Pi.

## 2. Flash the card

1. Install Raspberry Pi Imager and choose **Raspberry Pi 4**, then **Raspberry Pi OS Lite (64-bit)**.
2. In the OS customisation step, set a hostname (e.g. `fireplace`), a user and password, Wi-Fi if needed, and **enable SSH**.
3. Write the card, put it in the Pi, connect HDMI and power on.

Boot to the fireplace is about 15 to 25 seconds on a decent card.

## 3. Build on your computer

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0), then from this repo:

```bash
./scripts/publish.sh
```

This writes `out/linux-arm64/` containing the `Fireplace` binary (about 95 MB, the whole runtime is inside) plus the install files. You can build on Windows or macOS too (run the `dotnet publish` line from the script by hand).

## 4. Install on the Pi

```bash
scp -r out/linux-arm64 <user>@fireplace.local:~/fireplace
ssh <user>@fireplace.local
cd ~/fireplace && sudo ./install.sh ./Fireplace
```

`install.sh` installs `libsdl2` and ALSA tools, creates a `fireplace` system user, copies the binary to `/opt/fireplace`, installs the systemd service and `/etc/asound.conf`, disables the login prompt on tty1, and starts the service. The fireplace then starts at every boot and restarts if it ever crashes.

## 5. How it works

| Piece | Choice |
| --- | --- |
| Video | SDL2 `kmsdrm` driver draws directly on the screen with no X11 or Wayland. A 480x270 frame is built by the CPU on 4 cores and scaled to the screen by the GPU with vsync. |
| Audio | SDL2 `alsa` driver. `/etc/asound.conf` makes the Pi's `vc4hdmi0` device the default, which is HDMI port 0 (the one nearest the USB-C power port). |
| Autostart | `/etc/systemd/system/fireplace.service` runs it as an unprivileged user on tty1 with a logind session (`PAMName=login`), which is what allows DRM access without root. |

## 6. Settings

- **Volume:** edit `FIREPLACE_VOLUME` (0 to 1) in the service file, or change the TV volume.
- **Sharper picture:** add `--render 640x360` to `ExecStart`. Try `--fps` first to check it stays smooth (60 fps is the target).
- **Other HDMI port:** in `/etc/asound.conf` change `vc4hdmi0` to `vc4hdmi1`.
- After editing: `sudo systemctl daemon-reload && sudo systemctl restart fireplace`.

## 7. Troubleshooting

- **Black screen:** `journalctl -u fireplace -b`. Make sure `/boot/firmware/config.txt` has `dtoverlay=vc4-kms-v3d` (the default) and not `vc4-fkms-v3d`.
- **No sound:** run `aplay -l` and check that `vc4hdmi0` and `vc4hdmi1` exist. Test with `speaker-test -c2 -D default`. Some TVs need the HDMI audio setting enabled. Pi OS Lite should not need `hdmi_drive=2`.
- **"Permission denied" on /dev/dri:** confirm `id fireplace` lists `video` and `render`, and that the service has `PAMName=login`.
- **Stop it to get a console:** `sudo systemctl stop fireplace`, then press Ctrl+Alt+F2 on a USB keyboard, or just use SSH. To disable: `sudo systemctl disable --now fireplace`.
- **Slow or stuttering:** lower `--render` to 400x225, or check the Pi is not throttling (`vcgencmd get_throttled`). Use the official power supply and some cooling.

## 8. Notes on versions

.NET 11 reached general availability on November 10, 2026, so the project targets `net11.0`. It also builds on .NET 10 with `-p:FireplaceTfm=net10.0` if you only have that SDK. The code was tested here on x64 Linux with SDL's dummy drivers, and cross-published for `linux-arm64`. It has not yet been run on real Pi hardware, so please report anything odd on the first boot.

## 9. Testing the renderer on Windows (or macOS/Linux desktop)

The app is plain C# plus SDL2, so you can preview the picture and sound on a desktop before touching the Pi.

1. Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
2. **Windows only:** download the SDL2 runtime (`SDL2-2.30.x-win32-x64.zip`, any 2.0.18 or newer) from <https://github.com/libsdl-org/SDL/releases>. `SDL2.dll` is the Windows build of the SDL2 library; on the Pi the same library is the `libsdl2-2.0-0` package. On Linux install `libsdl2-2.0-0` and on macOS `brew install sdl2`.
3. Copy `SDL2.dll` into `src\Fireplace\` (the project copies it next to the program on build; the file is git-ignored), then run it in a window:

   ```powershell
   dotnet run --project src/Fireplace -c Release -- --windowed --fps
   ```

   Esc or Q quits. Useful flags: `--size 1920x1080`, `--render 640x360`, `--volume 0.5`, `--no-audio`.

To mimic the Pi's load, watch the `--fps` figure: a desktop will show far more than 60, so what matters on the Pi is smoothness at its 60 Hz display refresh rate. Windows uses its own video and audio drivers automatically, so the `kmsdrm` and ALSA settings only apply on the Pi.
