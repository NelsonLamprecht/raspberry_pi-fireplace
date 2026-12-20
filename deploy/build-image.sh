#!/usr/bin/env bash
# Builds the Video Loop SD card image: Raspberry Pi OS Lite (64-bit) with mpv, alsa-utils and the .NET host
# program (VideoLoopHost) preinstalled, so the Pi's first boot installs nothing and needs no network.
# Normally run by GitHub Actions (.github/workflows/image.yml); it also works on any arm64 Linux machine, or
# on x86-64 with qemu-user-static/binfmt set up for aarch64.
#
#   sudo deploy/build-image.sh --host <publish dir> --out <dir> --version <v> [--base-image <file.img.xz>] [--extra-mb N]
#
#   --host        output of "dotnet publish src/VideoLoop.Host -c Release -r linux-arm64" (VideoLoopHost and
#                 appsettings.json)
#   --out         where the finished videoloop-<version>-<release date>-arm64-lite.img.xz and its .sha256 go;
#                 the downloaded base image is cached in <out>/cache
#   --version     version written into the image (/opt/videoloop/IMAGE-VERSION) and the file name
#   --base-image  use this Raspberry Pi OS Lite arm64 .img.xz instead of downloading the current one
#   --extra-mb    how much to grow the root partition by, in MB (default 1024)
#
# videoloop.service is installed but NOT enabled: firstboot.sh (run by cloud-init on the card's first boot)
# enables it once the card's own video and settings are in place.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OS_LIST_URL=https://downloads.raspberrypi.com/os_list_imagingutility_v4.json

usage() {
  cat <<'USAGE'
Usage: sudo deploy/build-image.sh --host <publish dir> --out <dir> --version <v> [--base-image <file.img.xz>] [--extra-mb N]

Builds a Raspberry Pi OS Lite arm64 image with mpv, alsa-utils and VideoLoopHost preinstalled.
  --host        dotnet publish output for linux-arm64 (VideoLoopHost, appsettings.json)
  --out         output directory for the .img.xz and .sha256 (base image cached in <out>/cache)
  --version     version string written to /opt/videoloop/IMAGE-VERSION and the file name
  --base-image  local Raspberry Pi OS Lite arm64 .img.xz to start from (default: download the current one)
  --extra-mb    MB to grow the root partition by (default 1024)
  --help        show this help
USAGE
}

die() {
  echo "ERROR: $*" >&2
  exit 1
}

HOST_DIR=""
OUT=""
VERSION=""
BASE_IMAGE=""
# Room for mpv and its libraries (about 300-400 MB installed) plus a comfortable margin.
EXTRA_MB=1024

while [ $# -gt 0 ]; do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --host) [ $# -ge 2 ] || die "--host needs a value"; HOST_DIR="$2"; shift 2 ;;
    --out) [ $# -ge 2 ] || die "--out needs a value"; OUT="$2"; shift 2 ;;
    --version) [ $# -ge 2 ] || die "--version needs a value"; VERSION="$2"; shift 2 ;;
    --base-image) [ $# -ge 2 ] || die "--base-image needs a value"; BASE_IMAGE="$2"; shift 2 ;;
    --extra-mb) [ $# -ge 2 ] || die "--extra-mb needs a value"; EXTRA_MB="$2"; shift 2 ;;
    *) usage >&2; die "unknown argument: $1" ;;
  esac
done

# ----- Checks -----
[ "$(id -u)" -eq 0 ] || die "run as root (sudo): the script mounts the image and installs packages into it"
[ -n "$HOST_DIR" ] || die "--host is required"
[ -n "$OUT" ] || die "--out is required"
[ -n "$VERSION" ] || die "--version is required"
[[ "$EXTRA_MB" =~ ^[0-9]+$ ]] || die "--extra-mb must be a whole number of MB"
[[ "$VERSION" =~ ^[A-Za-z0-9._+-]+$ ]] || die "--version may only contain letters, digits and . _ + -"

# The image's programs are arm64, so chroot into it only works on arm64 or with qemu emulation registered.
if [ "$(uname -m)" != aarch64 ] && [ ! -e /proc/sys/fs/binfmt_misc/qemu-aarch64 ]; then
  die "this machine is $(uname -m); run on arm64 or install qemu-user-static (binfmt qemu-aarch64)"
fi

for cmd in curl jq xz losetup sfdisk e2fsck resize2fs sha256sum chroot mount; do
  command -v "$cmd" >/dev/null || die "missing command: $cmd"
done

[ -f "$HOST_DIR/VideoLoopHost" ] || die "not found: $HOST_DIR/VideoLoopHost (dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o <dir>)"
[ -f "$HOST_DIR/appsettings.json" ] || die "not found: $HOST_DIR/appsettings.json"
for f in asound.conf videoloop.service; do
  [ -f "$REPO/deploy/$f" ] || die "not found: $REPO/deploy/$f"
done

mkdir -p "$OUT/cache"
OUT="$(cd "$OUT" && pwd)"
WORK="$OUT/work"
mkdir -p "$WORK"

# ----- Base image -----
EXTRACT_SHA256=""
if [ -n "$BASE_IMAGE" ]; then
  [ -f "$BASE_IMAGE" ] || die "base image not found: $BASE_IMAGE"
  BASE_NAME="$(basename "$BASE_IMAGE")"
  # Raspberry Pi OS file names start with the release date, e.g. 2025-05-13-raspios-bookworm-arm64-lite.img.xz.
  if [[ "$BASE_NAME" =~ ^([0-9]{4}-[0-9]{2}-[0-9]{2}) ]]; then
    RELEASE_DATE="${BASH_REMATCH[1]}"
  else
    RELEASE_DATE=custom
  fi
else
  echo "Looking up the current Raspberry Pi OS Lite (64-bit) in $OS_LIST_URL"
  OS_JSON="$(curl -fsSL --retry 3 "$OS_LIST_URL")"
  ENTRY="$(jq -c '[.. | objects | select((.url? // "") | contains("/raspios_lite_arm64/"))][0]' <<<"$OS_JSON")"
  if [ -z "$ENTRY" ] || [ "$ENTRY" = null ]; then
    die "no raspios_lite_arm64 entry in the OS list"
  fi

  URL="$(jq -r '.url' <<<"$ENTRY")"
  RELEASE_DATE="$(jq -r '.release_date // "unknown"' <<<"$ENTRY")"
  DOWNLOAD_SIZE="$(jq -r '.image_download_size // empty' <<<"$ENTRY")"
  EXTRACT_SHA256="$(jq -r '.extract_sha256 // empty' <<<"$ENTRY")"
  # The prep tool configures the card through cloud-init (user-data on the boot partition), so the base
  # image must be one that runs cloud-init on first boot.
  jq -e '(.init_format // "") | tostring | contains("cloudinit")' <<<"$ENTRY" >/dev/null \
    || die "the current Raspberry Pi OS Lite image does not use cloud-init (init_format: $(jq -r '.init_format // "none"' <<<"$ENTRY"))"

  BASE_NAME="$(basename "$URL")"
  BASE_IMAGE="$OUT/cache/$BASE_NAME"
  if [ -f "$BASE_IMAGE" ] && [ -n "$DOWNLOAD_SIZE" ] && [ "$(stat -c %s "$BASE_IMAGE")" = "$DOWNLOAD_SIZE" ]; then
    echo "Using cached $BASE_IMAGE"
  else
    echo "Downloading $URL"
    curl -fL --retry 3 -o "$BASE_IMAGE.part" "$URL"
    mv -f "$BASE_IMAGE.part" "$BASE_IMAGE"
  fi
  if [ -n "$DOWNLOAD_SIZE" ]; then
    actual="$(stat -c %s "$BASE_IMAGE")"
    [ "$actual" = "$DOWNLOAD_SIZE" ] || die "downloaded size $actual does not match image_download_size $DOWNLOAD_SIZE"
  fi
fi
echo "Base image: $BASE_NAME (release $RELEASE_DATE)"

# ----- Prepare a working copy, grown to make room for the packages -----
IMG="$WORK/work.img"
echo "Decompressing to $IMG"
xz -dc "$BASE_IMAGE" > "$IMG"
if [ -n "$EXTRACT_SHA256" ]; then
  actual="$(sha256sum "$IMG" | cut -d' ' -f1)"
  [ "$actual" = "$EXTRACT_SHA256" ] || die "extracted image SHA-256 $actual does not match extract_sha256 $EXTRACT_SHA256"
  echo "Extracted image SHA-256 matches."
fi

truncate -s "+${EXTRA_MB}M" "$IMG"
# Grow partition 2 (the root file system) to the end of the enlarged image.
echo ', +' | sfdisk --no-reread -N 2 "$IMG"

MNT="$WORK/mnt"
LOOP=""
# Tolerates every failure (it also runs from the EXIT trap after an error) without switching off set -e.
cleanup() {
  if [ -n "${MNT:-}" ] && mountpoint -q "$MNT" 2>/dev/null; then
    umount -R "$MNT" || umount -R -l "$MNT" || true
  fi
  if [ -n "${LOOP:-}" ]; then
    losetup -d "$LOOP" || true
  fi
}
trap cleanup EXIT

LOOP="$(losetup -P --show -f "$IMG")"
echo "Image attached as $LOOP"
udevadm settle 2>/dev/null || true
partprobe "$LOOP" 2>/dev/null || true
for _ in $(seq 1 20); do
  [ -b "${LOOP}p2" ] && break
  sleep 0.5
done
[ -b "${LOOP}p2" ] || die "partition ${LOOP}p2 did not appear"

# e2fsck exit code 1 means "errors corrected", which is fine before a resize.
rc=0
e2fsck -pf "${LOOP}p2" || rc=$?
[ "$rc" -le 1 ] || die "e2fsck failed with exit code $rc"
resize2fs "${LOOP}p2"

mkdir -p "$MNT"
mount "${LOOP}p2" "$MNT"
mkdir -p "$MNT/boot/firmware"
mount "${LOOP}p1" "$MNT/boot/firmware"
for d in dev dev/pts proc sys; do
  mount --bind "/$d" "$MNT/$d"
done

# ----- Make the chroot usable for apt -----
# resolv.conf is usually a symlink in the image; move it aside (mv keeps the symlink) and restore it later.
SAVED_SUFFIX=.videoloop-saved
if [ -e "$MNT/etc/resolv.conf" ] || [ -L "$MNT/etc/resolv.conf" ]; then
  mv "$MNT/etc/resolv.conf" "$MNT/etc/resolv.conf$SAVED_SUFFIX"
fi
cp -L /etc/resolv.conf "$MNT/etc/resolv.conf"
# ld.so.preload can name Pi-specific libraries that fail under emulation; keep it out of the way meanwhile.
if [ -e "$MNT/etc/ld.so.preload" ]; then
  mv "$MNT/etc/ld.so.preload" "$MNT/etc/ld.so.preload$SAVED_SUFFIX"
fi
# Stop package scripts from starting services inside the chroot.
printf '#!/bin/sh\nexit 101\n' > "$MNT/usr/sbin/policy-rc.d"
chmod 0755 "$MNT/usr/sbin/policy-rc.d"

# The image must still get a fresh machine-id on each Pi's first boot; check nothing changed it.
machine_id() {
  if [ -e "$MNT/etc/machine-id" ]; then
    sha256sum < "$MNT/etc/machine-id"
  else
    echo absent
  fi
}
MACHINE_ID_BEFORE="$(machine_id)"

in_chroot() {
  chroot "$MNT" env DEBIAN_FRONTEND=noninteractive LC_ALL=C "$@"
}

# ----- Install -----
echo "Installing mpv, alsa-utils and overlayroot"
in_chroot apt-get update
in_chroot apt-get install -y --no-install-recommends mpv alsa-utils overlayroot
# overlayroot (for firstboot.sh's "raspi-config nonint enable_overlayfs") works from the initramfs: build it
# for every kernel now and check, so the Pi never needs network or an initramfs rebuild for it.
in_chroot update-initramfs -u -k all
for initrd in "$MNT"/boot/initrd.img-*; do
  in_chroot lsinitramfs "/boot/${initrd##*/}" | grep overlayroot >/dev/null || die "overlayroot is missing from $initrd"
done

# Same user and groups as install.sh and videoloop.service (User=videoloop, Group=videoloop,
# SupplementaryGroups=video render audio input tty).
for g in video render audio input tty; do
  in_chroot getent group "$g" >/dev/null || in_chroot groupadd --system "$g"
done
# useradd creates the matching "videoloop" group (USERGROUPS_ENAB) that Group=videoloop needs.
in_chroot id videoloop >/dev/null 2>&1 || in_chroot useradd --system --create-home --shell /usr/sbin/nologin videoloop
in_chroot usermod -aG video,render,audio,input,tty videoloop
in_chroot getent group videoloop >/dev/null || die "the videoloop group was not created"

install -d -m 0755 "$MNT/opt/videoloop"
install -m 0755 "$HOST_DIR/VideoLoopHost" "$MNT/opt/videoloop/VideoLoopHost"
# Defaults only: firstboot.sh replaces this with the card's own settings.
install -m 0644 "$HOST_DIR/appsettings.json" "$MNT/opt/videoloop/appsettings.json"
install -m 0644 "$REPO/deploy/asound.conf" "$MNT/etc/asound.conf"
# Installed but not enabled: firstboot.sh enables it once the video is in place.
install -m 0644 "$REPO/deploy/videoloop.service" "$MNT/etc/systemd/system/videoloop.service"

cat > "$MNT/opt/videoloop/IMAGE-VERSION" <<EOF
version: $VERSION
base image: $BASE_NAME
base release date: $RELEASE_DATE
built (UTC): $(date -u +%Y-%m-%dT%H:%M:%SZ)
EOF
chmod 0644 "$MNT/opt/videoloop/IMAGE-VERSION"

# ----- Clean up the chroot -----
in_chroot apt-get clean
rm -rf "$MNT"/var/lib/apt/lists/*

rm -f "$MNT/etc/resolv.conf"
if [ -e "$MNT/etc/resolv.conf$SAVED_SUFFIX" ] || [ -L "$MNT/etc/resolv.conf$SAVED_SUFFIX" ]; then
  mv "$MNT/etc/resolv.conf$SAVED_SUFFIX" "$MNT/etc/resolv.conf"
fi
if [ -e "$MNT/etc/ld.so.preload$SAVED_SUFFIX" ]; then
  mv "$MNT/etc/ld.so.preload$SAVED_SUFFIX" "$MNT/etc/ld.so.preload"
fi
rm -f "$MNT/usr/sbin/policy-rc.d"

# Sanity checks: the image must still look like a never-booted card, or cloud-init would skip the
# prep tool's user-data and every Pi would share one machine-id.
[ ! -e "$MNT/var/lib/cloud" ] || die "$MNT/var/lib/cloud exists: cloud-init would not run on first boot"
[ "$(machine_id)" = "$MACHINE_ID_BEFORE" ] || die "/etc/machine-id changed during the build"

# Let xz compress freed blocks as zeros where the loop device supports discard.
fstrim "$MNT/boot/firmware" 2>/dev/null || true
fstrim "$MNT" 2>/dev/null || true
sync

cleanup
LOOP=""
trap - EXIT

# ----- Compress -----
NAME="videoloop-${VERSION}-${RELEASE_DATE}-arm64-lite.img.xz"
echo "Compressing to $OUT/$NAME"
xz -T0 -c "$IMG" > "$OUT/$NAME"
rm -f "$IMG"
(cd "$OUT" && sha256sum "$NAME" > "$NAME.sha256")
echo "Done: $OUT/$NAME"
cat "$OUT/$NAME.sha256"
