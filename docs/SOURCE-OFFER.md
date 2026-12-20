# Source code for the Video Loop SD card image

The Video Loop SD card image (the `videoloop-*.img.xz` files attached to this repository's `image-v*` GitHub releases) is Raspberry Pi OS Lite with extra packages and the Video Loop host program added. It contains free and open-source software under the GNU General Public License (GPL) and the GNU Lesser General Public License (LGPL), among other licenses: for example the Linux kernel, mpv, FFmpeg, ALSA, GNU core utilities and the GNU C library. [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) lists the main components and their licenses; the full license and copyright text of every package is inside the image, in `/usr/share/doc/<package>/copyright`.

## Where the source is

Every image release since source bundles were introduced carries the complete corresponding source code of the packages in that image, on **the same GitHub release** as the image:

| Release file | What it is |
| --- | --- |
| `videoloop-<version>-sources.tar.part-aa`, `-ab`, ... | One tar archive with the source package (`.dsc` and the tarballs it names) of every installed package, at the exact version installed, including the Raspberry Pi Linux kernel (source package `linux` from archive.raspberrypi.com) and the boot firmware package (`raspi-firmware`). It is split into parts because GitHub limits each release file to 2 GiB. |
| `videoloop-<version>-sources.SHA256SUMS` | SHA-256 of every part |
| `videoloop-<version>-...-arm64-lite.img.xz.sources.txt` | Every installed binary package with the source package and version it was built from; the same list is in the image as `/opt/videoloop/image-sources.txt` |

Join and unpack the parts with:

```bash
sha256sum -c videoloop-<version>-sources.SHA256SUMS
cat videoloop-<version>-sources.tar.part-* | tar -xf -
```

The `SHA256SUMS` and `.sources.txt` carry a [GitHub artifact attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations), signed by GitHub, that the release workflow of this repository made them. Check that before trusting the `SHA256SUMS`, with the [GitHub CLI](https://cli.github.com/):

```bash
gh attestation verify videoloop-<version>-sources.SHA256SUMS --repo NelsonLamprecht/videoloop-raspberrypi
```

The unpacked folder has a `README.txt` explaining its layout. Unpack one package with `dpkg-source -x pool/<source>/<version>/<source>_<version>.dsc` (from the `dpkg-dev` package).

The bundle is put together by [`deploy/collect-sources.sh`](../deploy/collect-sources.sh) in the release workflow, which refuses to publish a release when the source of any GPL-family package is missing.

The source of Video Loop's own programs (MIT license) is this repository, at the commit named in the image's manifest (`/opt/videoloop/image-manifest.txt`).

## Written offer

As an alternative, and in case any release file is unavailable: for at least **three years** after the last time we distributed a given image release, we will give anyone who asks a complete machine-readable copy of the corresponding source code of the GPL and LGPL software in that image, for no more than our cost of physically performing the distribution (in practice: as a download, free of charge).

To ask for it, [open an issue in this repository](https://github.com/NelsonLamprecht/videoloop-raspberrypi/issues/new?title=Source%20code%20request) naming the image release (for example `image-v1.2.0`, or the `version:` line of `/opt/videoloop/IMAGE-VERSION` on the card).

This offer is valid for anyone in receipt of the image.
