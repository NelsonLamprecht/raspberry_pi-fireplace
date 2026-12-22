# Third-party notices

Video Loop's own code (everything in this repository) is under the [MIT license](LICENSE). The programs it builds and the SD card image it publishes also contain other people's software, under their own licenses. This file lists the main pieces. It is a guide, not the license texts themselves: where a package's own copyright file says something different, the copyright file is right.

## In the SD card image

The image (`videoloop-*.img.xz` on the `image-v*` releases) is Raspberry Pi OS Lite (64-bit), which is Debian with Raspberry Pi's additions, plus the packages `deploy/build-image.sh` installs. Every installed package's copyright and license text is in the image at `/usr/share/doc/<package>/copyright` (the build checks these files are there, and nothing removes them). The list of every package and version is `/opt/videoloop/image-manifest.txt`, and the source package each was built from is `/opt/videoloop/image-sources.txt`.

The corresponding source code of all of it is published on the same GitHub release as the image, and there is a written offer for it: see [docs/SOURCE-OFFER.md](docs/SOURCE-OFFER.md) (also in the image as `/opt/videoloop/SOURCE-OFFER.txt`, and on the boot partition as `SOURCE-OFFER.txt`).

| Component | License | Notes |
| --- | --- | --- |
| Linux kernel and device trees (Raspberry Pi kernel, source package `linux` from archive.raspberrypi.com, built from [raspberrypi/linux](https://github.com/raspberrypi/linux)) | GPL-2.0-only (with the syscall note) | Some drivers and device trees are dual-licensed; see `/usr/share/doc/linux-image-*/copyright` |
| mpv (the video player) | GPL-2.0-or-later as built by Debian | mpv can be built LGPL-2.1-or-later, but the Debian package used here is built with its GPL parts enabled; see `/usr/share/doc/mpv/copyright` |
| FFmpeg libraries (libavcodec, libavformat, libavutil, libswscale, ...), used by mpv | GPL-2.0-or-later as built by Debian and Raspberry Pi | FFmpeg itself is LGPL-2.1-or-later, but these builds enable its GPL parts, which makes the libraries as built GPL; see `/usr/share/doc/libavcodec*/copyright` |
| ALSA library and utilities (alsa-lib, alsa-utils) | alsa-lib LGPL-2.1-or-later, alsa-utils GPL-2.0-or-later | See `/usr/share/doc/libasound2*/copyright` and `/usr/share/doc/alsa-utils/copyright` |
| overlayroot (read-only card) | See `/usr/share/doc/overlayroot/copyright` | |
| Plymouth (loading screen) | GPL-2.0-or-later | See `/usr/share/doc/plymouth/copyright`. The texts in `deploy/splash/*.png` are drawn with the Inter font (SIL Open Font License 1.1); the font itself is not included |
| Debian and Raspberry Pi OS packages (GNU C library, coreutils, systemd, cloud-init, and the rest) | Various: GPL, LGPL, BSD, MIT, Apache-2.0 and others | One copyright file per package in `/usr/share/doc/` |
| Raspberry Pi boot firmware (`start*.elf`, `fixup*.dat` in the `raspi-firmware` package) and EEPROM bootloader images (`rpi-eeprom`) | Proprietary (Broadcom / Raspberry Pi), redistributable in unmodified binary form | Not open source; shipped exactly as Raspberry Pi publishes them. The license is in `/usr/share/doc/raspi-firmware/copyright` |
| Wi-Fi and Bluetooth firmware (Broadcom / Cypress / Infineon, `firmware-brcm80211` and similar) | Proprietary, redistributable in unmodified binary form | Shipped exactly as Debian and Raspberry Pi publish them; see the package's copyright file |
| .NET runtime, inside `VideoLoopHost` (self-contained) | MIT | Includes the .NET runtime's own third-party notices: [dotnet/runtime THIRD-PARTY-NOTICES.TXT](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT) |

## NuGet packages

Every package this repository's project files reference directly, with the license its package metadata (`.nuspec` on nuget.org) declares. The two versions listed for some packages are the .NET 11 one (the default) and the one used when building with the .NET 10 SDK.

| Package | Version | License (SPDX) | Used by | Shipped |
| --- | --- | --- | --- | --- |
| Microsoft.Extensions.Hosting | 11.0.0 / 10.0.15 | MIT | VideoLoop.Host | Yes, inside `VideoLoopHost` in the image |
| Microsoft.Extensions.Hosting.Systemd | 11.0.0 / 10.0.15 | MIT | VideoLoop.Host | Yes, inside `VideoLoopHost` in the image |
| System.Management | 11.0.0 / 10.0.0 | MIT | VideoLoop.Imager.Core | Yes, inside the imager |
| SharpCompress | 0.50.12 | MIT | VideoLoop.Imager.Core | Yes, inside the imager |
| Microsoft.NET.Test.Sdk | 17.14.1 | MIT | tests | No (test only) |
| xunit | 2.9.3 | Apache-2.0 | tests | No (test only) |
| xunit.runner.visualstudio | 3.1.4 | Apache-2.0 | tests | No (test only) |

Their dependencies come from the same publishers (Microsoft.Extensions.*, System.CodeDom and the test platform packages are MIT, from Microsoft); `dotnet list package --include-transitive` shows the full tree.

## Not shipped

The clip preparation tool (`src/VideoLoop.Prep`) runs `ffmpeg` and `ffprobe` from the PC it runs on; it does not include or distribute FFmpeg.
