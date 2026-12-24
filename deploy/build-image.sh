#!/usr/bin/env bash
# Builds the Video Loop SD card image: Raspberry Pi OS Lite (64-bit) with mpv, alsa-utils and the .NET host
# program (VideoLoopHost) preinstalled, so the Pi's first boot installs nothing and needs no network.
# Normally run by GitHub Actions (.github/workflows/image.yml); it also works on any arm64 Linux machine, or
# on x86-64 with qemu-user-static/binfmt set up for aarch64.
#
#   sudo deploy/build-image.sh --host <publish dir> --out <dir> --version <v>
#        [--latest | --base-image <file.img.xz> [--base-sha256 <hex> | --allow-unverified-base]] [--extra-mb N]
#
#   --host        output of "dotnet publish src/VideoLoop.Host -c Release -r linux-arm64" (VideoLoopHost and
#                 appsettings.json)
#   --out         where the finished videoloop-<version>-<release date>-arm64-lite.img.xz, its .sha256, its
#                 .manifest.txt and its .base-image.env go; the downloaded base image is cached in <out>/cache
#   --version     version written into the image (/opt/videoloop/IMAGE-VERSION) and the file name
#   --latest      use the current Raspberry Pi OS Lite arm64 image (as picked by deploy/latest-base-image.sh)
#                 even when deploy/base-image.env pins one
#   --base-image  use this Raspberry Pi OS Lite arm64 .img.xz instead of downloading one. It must be checked:
#                 give its SHA-256 with --base-sha256, or put <file>.sha256 (sha256sum format) next to it
#   --base-sha256 the expected SHA-256 of the --base-image file
#   --allow-unverified-base  use --base-image without any SHA-256 to check it against (recorded in the manifest)
#   --extra-mb    how much to grow the root partition by, in MB (default 1024)
#
# Base image: the one pinned in deploy/base-image.env (URL, SHA-256, release date) when that file is filled in,
# otherwise the latest one in Raspberry Pi's OS list (deploy/latest-base-image.sh, at build time). The manifest's
# base-image-mode line says which of pinned, latest or local was used, and <image>.base-image.env holds the
# values that pin this exact base (copy it over deploy/base-image.env to rebuild from it).
#
# The loading screen (deploy/splash, shown by Plymouth from early boot until the player takes the screen) is
# installed here and only shows with "splash" on the kernel command line, which the imager adds with QuietBoot.
#
# videoloop.service is installed but NOT enabled: firstboot.sh (baked into the image as
# /opt/videoloop/firstboot.sh and run by videoloop-setup.service on the card's first boot) enables it once the
# card's own video and settings are in place.
#
# Provenance: /opt/videoloop/image-manifest.txt (inside) and <image>.manifest.txt (published) record the commit
# ("-dirty" if uncommitted changes), build time, builder, base image URL and SHA-256, each copied file's SHA-256
# and the package list. The published copy also has the finished image's uncompressed size and SHA-256, which
# the imager checks; they cannot be inside the image without changing the bytes they describe.
#
# Licenses: /opt/videoloop/image-sources.txt (and <image>.sources.txt next to the .img.xz) lists every installed
# package with the source package and version it was built from ("deploy/collect-sources.sh list"); the release
# workflow passes it to "collect-sources.sh fetch" to publish the corresponding source. docs/SOURCE-OFFER.md goes
# in as /opt/videoloop/SOURCE-OFFER.txt and onto the boot partition, THIRD-PARTY-NOTICES.md as
# /opt/videoloop/THIRD-PARTY-NOTICES.md. /usr/share/doc is kept (the build checks a few copyright files).
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

usage() {
  cat <<'USAGE'
Usage: sudo deploy/build-image.sh --host <publish dir> --out <dir> --version <v>
            [--latest | --base-image <file.img.xz> [--base-sha256 <hex> | --allow-unverified-base]] [--extra-mb N]

Builds a Raspberry Pi OS Lite arm64 image with mpv, alsa-utils and VideoLoopHost preinstalled.
  --host        dotnet publish output for linux-arm64 (VideoLoopHost, appsettings.json)
  --out         output directory for the .img.xz, .sha256, .manifest.txt and .base-image.env (base image
                cached in <out>/cache)
  --version     version string written to /opt/videoloop/IMAGE-VERSION and the file name
  --latest      use the current Raspberry Pi OS Lite arm64 image (deploy/latest-base-image.sh) even when
                deploy/base-image.env pins one (without a pin it is used anyway)
  --base-image  local Raspberry Pi OS Lite arm64 .img.xz to start from
  --base-sha256 expected SHA-256 of --base-image (default: read <file>.sha256 next to it)
  --allow-unverified-base  use --base-image without a SHA-256 check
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
BASE_SHA256_GIVEN=""
ALLOW_UNVERIFIED_BASE=no
LATEST=no
BASE_IMAGE_ENV="$REPO/deploy/base-image.env"
# Room for mpv and its libraries (about 300-400 MB installed) plus a comfortable margin.
EXTRA_MB=1024

while [ $# -gt 0 ]; do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --host) [ $# -ge 2 ] || die "--host needs a value"; HOST_DIR="$2"; shift 2 ;;
    --out) [ $# -ge 2 ] || die "--out needs a value"; OUT="$2"; shift 2 ;;
    --version) [ $# -ge 2 ] || die "--version needs a value"; VERSION="$2"; shift 2 ;;
    --base-image) [ $# -ge 2 ] || die "--base-image needs a value"; BASE_IMAGE="$2"; shift 2 ;;
    --base-sha256) [ $# -ge 2 ] || die "--base-sha256 needs a value"; BASE_SHA256_GIVEN="$2"; shift 2 ;;
    --allow-unverified-base) ALLOW_UNVERIFIED_BASE=yes; shift ;;
    --latest) LATEST=yes; shift ;;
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
if [ "$LATEST" = yes ] && [ -n "$BASE_IMAGE" ]; then
  die "--latest and --base-image both choose the base image; use one of them"
fi
if [ -z "$BASE_IMAGE" ] && { [ -n "$BASE_SHA256_GIVEN" ] || [ "$ALLOW_UNVERIFIED_BASE" = yes ]; }; then
  die "--base-sha256 and --allow-unverified-base only apply to --base-image"
fi
if [ -n "$BASE_SHA256_GIVEN" ] && [ "$ALLOW_UNVERIFIED_BASE" = yes ]; then
  die "--base-sha256 and --allow-unverified-base contradict each other; use one of them"
fi
if [ -n "$BASE_SHA256_GIVEN" ]; then
  BASE_SHA256_GIVEN="${BASE_SHA256_GIVEN,,}"
  [[ "$BASE_SHA256_GIVEN" =~ ^[0-9a-f]{64}$ ]] || die "--base-sha256 must be 64 hex digits"
fi

# The image's programs are arm64, so chroot into it only works on arm64 or with qemu emulation registered.
if [ "$(uname -m)" != aarch64 ] && [ ! -e /proc/sys/fs/binfmt_misc/qemu-aarch64 ]; then
  die "this machine is $(uname -m); run on arm64 or install qemu-user-static (binfmt qemu-aarch64)"
fi

for cmd in curl jq xz losetup sfdisk e2fsck resize2fs sha256sum chroot mount stat; do
  command -v "$cmd" >/dev/null || die "missing command: $cmd"
done

[ -f "$HOST_DIR/VideoLoopHost" ] || die "not found: $HOST_DIR/VideoLoopHost (dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o <dir>)"
[ -f "$HOST_DIR/appsettings.json" ] || die "not found: $HOST_DIR/appsettings.json"
for f in asound.conf videoloop.service firstboot.sh journald-videoloop.conf videoloop-boot-status.service boot-status.sh \
  videoloop-setup.service videoloop-fan-selftest.service fan-selftest.sh remount-fs-videoloop.conf \
  swap-videoloop.conf collect-sources.sh \
  splash-kernel-option-videoloop.conf getty-tty1-videoloop.conf videoloop-splash-fallback.service \
  videoloop-splash-fallback.timer cloud-init-console-videoloop.conf splash/videoloop.plymouth splash/videoloop.script; do
  [ -f "$REPO/deploy/$f" ] || die "not found: $REPO/deploy/$f"
done
# The loading screen's pictures: every name videoloop.script loads, in both sizes (made by splash/make-images.py).
SPLASH_FILES=(videoloop.plymouth videoloop.script)
for name in loading setup power bar-track bar-fill dot; do
  for height in 1080 2160; do
    [ -f "$REPO/deploy/splash/$name-$height.png" ] || die "not found: $REPO/deploy/splash/$name-$height.png (run deploy/splash/make-images.py)"
    SPLASH_FILES+=("$name-$height.png")
  done
done
for f in docs/SOURCE-OFFER.md THIRD-PARTY-NOTICES.md; do
  [ -f "$REPO/$f" ] || die "not found: $REPO/$f"
done

# ----- Provenance: which source this image is built from -----
# In CI the commit is GITHUB_SHA (passed through sudo with --preserve-env); elsewhere it comes from git.
# safe.directory: git refuses a repo owned by another user, and this runs as root on the user's clone.
repo_git() {
  git -c safe.directory="$REPO" -C "$REPO" "$@"
}

if [ "${GITHUB_ACTIONS:-}" = true ]; then
  BUILDER=ci
else
  BUILDER=local
fi

COMMIT=""
if [ -n "${GITHUB_SHA:-}" ]; then
  COMMIT="$GITHUB_SHA"
elif command -v git >/dev/null && repo_git rev-parse --verify -q HEAD >/dev/null 2>&1; then
  COMMIT="$(repo_git rev-parse HEAD)"
fi

# "-dirty": tracked files have uncommitted changes. Untracked files are ignored (build output is untracked too).
if [ -z "$COMMIT" ]; then
  COMMIT=unknown
  echo "WARNING: the git commit could not be found (not a git checkout, and GITHUB_SHA is not set); the manifest says 'unknown'." >&2
elif command -v git >/dev/null && [ -n "$(repo_git status --porcelain --untracked-files=no 2>/dev/null || true)" ]; then
  COMMIT="$COMMIT-dirty"
  echo "WARNING: the working tree has uncommitted changes; the manifest records the commit as $COMMIT." >&2
fi

# A link to the Actions run that built the image, so a CI image can be traced to its full build log.
CI_RUN=""
if [ "$BUILDER" = ci ] && [ -n "${GITHUB_SERVER_URL:-}" ] && [ -n "${GITHUB_REPOSITORY:-}" ] && [ -n "${GITHUB_RUN_ID:-}" ]; then
  CI_RUN="$GITHUB_SERVER_URL/$GITHUB_REPOSITORY/actions/runs/$GITHUB_RUN_ID"
fi

BUILT_UTC="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
echo "Building from commit $COMMIT ($BUILDER)"

mkdir -p "$OUT/cache"
OUT="$(cd "$OUT" && pwd)"
WORK="$OUT/work"
mkdir -p "$WORK"

# ----- Base image -----
# Three ways to choose it, recorded in the manifest as base-image-mode:
#   pinned  the URL, SHA-256 and release date set in deploy/base-image.env
#   latest  whatever Raspberry Pi's OS list names as current today (deploy/latest-base-image.sh): the default
#           while deploy/base-image.env pins nothing, or always with --latest
#   local   (--base-image) a file on this machine, checked against a SHA-256 unless --allow-unverified-base
EXTRACT_SHA256=""
EXPECTED_BASE_SHA256=""
BASE_VERIFIED=yes

is_sha256() {
  [[ "$1" =~ ^[0-9a-f]{64}$ ]]
}

# Prints the value of KEY=value from deploy/base-image.env (empty if missing; the last line wins). Parsed, never
# sourced, so a stray line cannot run as root. "${line#*=}" strips through the first "="; tr drops CRLF's \r.
env_value() {
  local key="$1" line
  line="$(grep -E "^${key}=" "$BASE_IMAGE_ENV" | tail -n 1 || true)"
  printf '%s' "${line#*=}" | tr -d '\r'
}

# Downloads $1 into the cache as $2 unless a cached copy already has SHA-256 $3 (when $3 is given). A cached file
# with the wrong SHA-256 (a broken earlier download) is fetched again; the caller checks the result.
fetch_base() {
  local url="$1" target="$2" want="${3:-}"
  if [ -f "$target" ] && [ -n "$want" ] && [ "$(sha256sum "$target" | cut -d' ' -f1)" = "$want" ]; then
    echo "Using cached $target"
    return 0
  fi
  echo "Downloading $url"
  # -f: fail on HTTP errors; -L: follow redirects; 3 retries for transient network errors. .part until complete.
  curl -fL --retry 3 -o "$target.part" "$url"
  mv -f "$target.part" "$target"
}

if [ -n "$BASE_IMAGE" ]; then
  BASE_MODE=local
  [ -f "$BASE_IMAGE" ] || die "base image not found: $BASE_IMAGE"
  BASE_NAME="$(basename "$BASE_IMAGE")"
  # Recorded in the manifest; a local file has no download address.
  BASE_URL="local file ($BASE_NAME)"
  # Raspberry Pi OS file names start with the release date, e.g. 2025-05-13-raspios-bookworm-arm64-lite.img.xz.
  if [[ "$BASE_NAME" =~ ^([0-9]{4}-[0-9]{2}-[0-9]{2}) ]]; then
    RELEASE_DATE="${BASH_REMATCH[1]}"
  else
    RELEASE_DATE=custom
  fi

  # A local file needs a SHA-256 from --base-sha256 or <file>.sha256 (sha256sum format; first word of line 1),
  # unless --allow-unverified-base (recorded in the manifest).
  if [ -n "$BASE_SHA256_GIVEN" ]; then
    EXPECTED_BASE_SHA256="$BASE_SHA256_GIVEN"
  elif [ -f "$BASE_IMAGE.sha256" ]; then
    EXPECTED_BASE_SHA256="$(awk 'NR == 1 { print tolower($1) }' "$BASE_IMAGE.sha256")"
    is_sha256 "$EXPECTED_BASE_SHA256" || die "$BASE_IMAGE.sha256 does not start with a SHA-256 (64 hex digits)"
  elif [ "$ALLOW_UNVERIFIED_BASE" = yes ]; then
    BASE_VERIFIED=no
    echo "WARNING: --allow-unverified-base: $BASE_NAME is used without a SHA-256 check; the manifest records it as unverified." >&2
  else
    die "no SHA-256 to check $BASE_IMAGE against: pass --base-sha256 <hex>, put $BASE_NAME.sha256 next to it, or pass --allow-unverified-base"
  fi
else
  # The committed file pins nothing while URL, SHA-256 and release date are all empty (or still PLACEHOLDER, as
  # older copies of the file had). A half-filled file is an error rather than silently "latest".
  pinned=0
  unpinned=0
  if [ -f "$BASE_IMAGE_ENV" ]; then
    for key in BASE_IMAGE_URL BASE_IMAGE_SHA256 BASE_IMAGE_RELEASE_DATE; do
      v="$(env_value "$key")"
      if [ -z "$v" ] || [ "$v" = PLACEHOLDER ]; then
        unpinned=$((unpinned + 1))
      else
        pinned=$((pinned + 1))
      fi
    done
  else
    unpinned=3
  fi
  if [ "$pinned" -gt 0 ] && [ "$unpinned" -gt 0 ]; then
    die "deploy/base-image.env is only partly filled in: set BASE_IMAGE_URL, BASE_IMAGE_SHA256 and BASE_IMAGE_RELEASE_DATE to pin a base image, or empty all of them to use the latest one"
  fi

  # latest: deploy/latest-base-image.sh writes today's values to a temporary env file (the committed one is never
  # changed), which is then read and checked exactly like a pinned file.
  if [ "$LATEST" = yes ] || [ "$pinned" -eq 0 ]; then
    BASE_MODE=latest
    BASE_IMAGE_ENV="$WORK/base-image.latest.env"
    "$REPO/deploy/latest-base-image.sh" --output "$BASE_IMAGE_ENV"
    if [ "$LATEST" = yes ] && [ "$pinned" -gt 0 ]; then
      echo "Using latest base image (--latest overrides the pin in deploy/base-image.env)"
    else
      echo "Using latest base image (deploy/base-image.env pins none)"
    fi
  else
    BASE_MODE=pinned
    echo "Using pinned base image from deploy/base-image.env"
  fi
  BASE_URL="$(env_value BASE_IMAGE_URL)"
  EXPECTED_BASE_SHA256="$(env_value BASE_IMAGE_SHA256)"
  RELEASE_DATE="$(env_value BASE_IMAGE_RELEASE_DATE)"
  EXTRACT_SHA256="$(env_value BASE_IMAGE_EXTRACT_SHA256)"

  # A placeholder in the optional extract value only means "not known".
  if [ "$EXTRACT_SHA256" = PLACEHOLDER ]; then
    EXTRACT_SHA256=""
  fi
  # sha256sum prints lowercase; accept values pasted in uppercase too.
  EXPECTED_BASE_SHA256="${EXPECTED_BASE_SHA256,,}"
  EXTRACT_SHA256="${EXTRACT_SHA256,,}"
  [[ "$BASE_URL" == https://downloads.raspberrypi.com/* ]] || die "BASE_IMAGE_URL in $BASE_IMAGE_ENV must start with https://downloads.raspberrypi.com/ (got: $BASE_URL)"
  is_sha256 "$EXPECTED_BASE_SHA256" || die "BASE_IMAGE_SHA256 in $BASE_IMAGE_ENV must be 64 hex digits"
  [[ "$RELEASE_DATE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] || die "BASE_IMAGE_RELEASE_DATE in $BASE_IMAGE_ENV must look like 2025-05-13"
  if [ -n "$EXTRACT_SHA256" ]; then
    is_sha256 "$EXTRACT_SHA256" || die "BASE_IMAGE_EXTRACT_SHA256 in $BASE_IMAGE_ENV must be 64 hex digits or empty"
  fi

  BASE_NAME="$(basename "$BASE_URL")"
  [[ "$BASE_NAME" =~ ^[A-Za-z0-9._-]+\.img\.xz$ ]] || die "BASE_IMAGE_URL in $BASE_IMAGE_ENV must end in a plain <name>.img.xz"
  BASE_IMAGE="$OUT/cache/$BASE_NAME"
  fetch_base "$BASE_URL" "$BASE_IMAGE" "$EXPECTED_BASE_SHA256"
fi
# The SHA-256 of the compressed base image exactly as it was used, so the manifest pins the starting point
# even if Raspberry Pi later replaces the file behind the same URL.
BASE_SHA256="$(sha256sum "$BASE_IMAGE" | cut -d' ' -f1)"
if [ -n "$EXPECTED_BASE_SHA256" ]; then
  if [ "$BASE_SHA256" != "$EXPECTED_BASE_SHA256" ]; then
    # A broken download is removed so the next run fetches it again; a local file is never deleted.
    if [ "$BASE_MODE" != local ]; then
      rm -f "$BASE_IMAGE"
    fi
    die "$BASE_NAME has SHA-256 $BASE_SHA256 but $EXPECTED_BASE_SHA256 was expected"
  fi
  echo "Base image SHA-256 matches."
fi
echo "Base image: $BASE_NAME ($BASE_MODE, release $RELEASE_DATE, SHA-256 $BASE_SHA256)"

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
# Grow partition 2 (root) to the end of the enlarged image: sfdisk's ", +" keeps the start, size "+" = all free.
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

# -f: first free loop device; -P: scan partitions (creates ${LOOP}p1, p2); --show: print the device name.
LOOP="$(losetup -P --show -f "$IMG")"
echo "Image attached as $LOOP"
udevadm settle 2>/dev/null || true
partprobe "$LOOP" 2>/dev/null || true
# Wait up to 10 s (20 x 0.5 s) for the partition device nodes to appear.
for _ in $(seq 1 20); do
  [ -b "${LOOP}p2" ] && break
  sleep 0.5
done
[ -b "${LOOP}p2" ] || die "partition ${LOOP}p2 did not appear"

# resize2fs insists on a freshly checked file system. -p: fix safe problems unasked; -f: check even if clean.
# Exit code 1 means "errors corrected", which is fine.
rc=0
e2fsck -pf "${LOOP}p2" || rc=$?
[ "$rc" -le 1 ] || die "e2fsck failed with exit code $rc"
resize2fs "${LOOP}p2"

mkdir -p "$MNT"
mount "${LOOP}p2" "$MNT"
mkdir -p "$MNT/boot/firmware"
mount "${LOOP}p1" "$MNT/boot/firmware"
# Bind the host's /dev, /proc and /sys so apt, dpkg and update-initramfs work inside the chroot.
for d in dev dev/pts proc sys; do
  mount --bind "/$d" "$MNT/$d"
done

# Without cloud-init (Bookworm or older) the cards would boot to a login prompt and never set themselves up.
[ -d "$MNT/etc/cloud" ] || die "the base image has no /etc/cloud, so cloud-init is not installed: use Raspberry Pi OS Lite (64-bit) Trixie or newer"
# The remount and swap drop-ins installed below would silently do nothing without the unit and package they configure.
[ -f "$MNT/usr/lib/systemd/system/systemd-remount-fs.service" ] || die "the base image has no systemd-remount-fs.service: deploy/remount-fs-videoloop.conf would have no effect (check how the base image remounts / now)"
[ -f "$MNT/etc/rpi/swap.conf" ] || die "the base image has no /etc/rpi/swap.conf, so rpi-swap is not installed: deploy/swap-videoloop.conf would have no effect (check how the base image sets up swap now)"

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
# Stop package scripts from starting services inside the chroot (policy-rc.d exit 101 = "action forbidden").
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
echo "Installing mpv, alsa-utils, overlayroot and plymouth"
in_chroot apt-get update
in_chroot apt-get install -y --no-install-recommends mpv alsa-utils overlayroot plymouth
# The loading screen is a "script" theme. That plugin has lived in the plymouth package itself, but the bigger
# plymouth-themes also exists: only fetch it when the plugin is not there, and stop when it is in neither.
splash_plugin() {
  # $(...) runs inside the chroot, so the single quotes are deliberate.
  # shellcheck disable=SC2016
  in_chroot sh -c 'test -f "$(plymouth --get-splash-plugin-path)/script.so"'
}
if ! splash_plugin; then
  in_chroot apt-get install -y --no-install-recommends plymouth-themes
fi
splash_plugin || die "Plymouth's script.so plugin is in neither plymouth nor plymouth-themes: the loading screen would not work"
# The theme must be the default before the initramfs is built below, which copies only the default theme.
SPLASH_DIR=/usr/share/plymouth/themes/videoloop
install -d -m 0755 "$MNT$SPLASH_DIR"
for f in "${SPLASH_FILES[@]}"; do
  install -m 0644 "$REPO/deploy/splash/$f" "$MNT$SPLASH_DIR/$f"
done
in_chroot plymouth-set-default-theme videoloop
[ "$(in_chroot plymouth-set-default-theme)" = videoloop ] || die "the videoloop loading screen is not Plymouth's default theme"
# overlayroot (for firstboot.sh's "raspi-config nonint enable_overlayfs") works from the initramfs: build it
# for every kernel now and check, so the Pi never needs network or an initramfs rebuild for it.
in_chroot update-initramfs -u -k all
for initrd in "$MNT"/boot/initrd.img-*; do
  in_chroot lsinitramfs "/boot/${initrd##*/}" | grep overlayroot >/dev/null || die "overlayroot is missing from $initrd"
done
# The firmware actually loads the boot-partition copies (auto_initramfs): "initramfs8" (Pi 4, required) and
# "initramfs_2712" (Pi 5, if present). Check them too: without overlayroot the Pi boots normally but silently
# ignores overlayroot=tmpfs, leaving root writable while firstboot.sh reports the overlay as on.
[ -f "$MNT/boot/firmware/initramfs8" ] || die "/boot/firmware/initramfs8 is missing after update-initramfs: the Pi 4 would boot without an initramfs and so without the overlay"
for initrd in /boot/firmware/initramfs8 /boot/firmware/initramfs_2712; do
  if [ ! -f "$MNT$initrd" ]; then
    continue
  fi

  in_chroot lsinitramfs "$initrd" | grep overlayroot >/dev/null || die "overlayroot is missing from $initrd (the initramfs the firmware actually loads)"
  echo "Checked: overlayroot is in $initrd"
  # The same for the loading screen: without any of these it would only appear late in the boot, or never.
  for f in "$SPLASH_DIR/videoloop.script" plymouth/script.so sbin/plymouthd; do
    in_chroot lsinitramfs "$initrd" | grep -F "${f#/}" >/dev/null || die "$f (loading screen) is missing from $initrd (the initramfs the firmware actually loads)"
  done
  echo "Checked: the loading screen is in $initrd"
done

# Same user and groups as videoloop.service (User=videoloop, Group=videoloop,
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
# With the overlay a persistent journal would live in RAM anyway: keep it in RAM on purpose, capped.
install -d -m 0755 "$MNT/etc/systemd/journald.conf.d"
install -m 0644 "$REPO/deploy/journald-videoloop.conf" "$MNT/etc/systemd/journald.conf.d/videoloop.conf"
# With the overlay, systemd-remount-fs (and the swap units that need it) would fail without the first file; the
# second keeps swap in compressed RAM, because a swap file would land in the overlay's RAM layer.
install -d -m 0755 "$MNT/etc/systemd/system/systemd-remount-fs.service.d" "$MNT/etc/rpi/swap.conf.d"
install -m 0644 "$REPO/deploy/remount-fs-videoloop.conf" "$MNT/etc/systemd/system/systemd-remount-fs.service.d/videoloop.conf"
install -m 0644 "$REPO/deploy/swap-videoloop.conf" "$MNT/etc/rpi/swap.conf.d/50-videoloop.conf"
# Records once, on the second boot, whether the overlay really came up (videoloop/boot2-status.txt). Enabled by
# firstboot.sh just before it switches the overlay on.
install -m 0755 "$REPO/deploy/boot-status.sh" "$MNT/opt/videoloop/boot-status.sh"
install -m 0644 "$REPO/deploy/videoloop-boot-status.service" "$MNT/etc/systemd/system/videoloop-boot-status.service"
# Spins the fan for 5 s at every boot, just before the player. Enabled here, not by firstboot.sh, so it runs on the
# very first boot too (it skips itself without a fan or with videoloop/no-fan-self-test.txt).
install -m 0755 "$REPO/deploy/fan-selftest.sh" "$MNT/opt/videoloop/fan-selftest.sh"
install -m 0644 "$REPO/deploy/videoloop-fan-selftest.service" "$MNT/etc/systemd/system/videoloop-fan-selftest.service"
in_chroot systemctl enable videoloop-fan-selftest.service
[ -L "$MNT/etc/systemd/system/multi-user.target.wants/videoloop-fan-selftest.service" ] \
  || die "videoloop-fan-selftest.service was not enabled"
# ----- Loading screen units -----
# Only start Plymouth with "splash" on the kernel command line, and keep the login prompt off the TV while it runs.
for unit in plymouth-start plymouth-reboot; do
  [ -f "$MNT/usr/lib/systemd/system/$unit.service" ] || die "the plymouth package has no $unit.service: deploy/splash-kernel-option-videoloop.conf would have no effect"
  install -d -m 0755 "$MNT/etc/systemd/system/$unit.service.d"
  install -m 0644 "$REPO/deploy/splash-kernel-option-videoloop.conf" "$MNT/etc/systemd/system/$unit.service.d/videoloop.conf"
done
install -d -m 0755 "$MNT/etc/systemd/system/getty@tty1.service.d"
install -m 0644 "$REPO/deploy/getty-tty1-videoloop.conf" "$MNT/etc/systemd/system/getty@tty1.service.d/videoloop.conf"
# Keep cloud-init's messages off the TV between the loading screen and the video.
for unit in cloud-init-main cloud-init-local cloud-init-network cloud-config cloud-final; do
  [ -f "$MNT/usr/lib/systemd/system/$unit.service" ] || die "the base image has no $unit.service: deploy/cloud-init-console-videoloop.conf would have no effect (check how the base image starts cloud-init now)"
  install -d -m 0755 "$MNT/etc/systemd/system/$unit.service.d"
  install -m 0644 "$REPO/deploy/cloud-init-console-videoloop.conf" "$MNT/etc/systemd/system/$unit.service.d/videoloop.conf"
done
# Raspberry Pi's cloud-init package dropped its netplan_nm_patch module but still lists it in cloud.cfg, so every
# boot would log "Could not find module" and cloud-init status would report "degraded".
NETPLAN_NM_LINE='^[[:space:]]*-[[:space:]]*netplan_nm_patch[[:space:]]*$'
if grep -qs "$NETPLAN_NM_LINE" "$MNT/etc/cloud/cloud.cfg" \
  && [ ! -e "$MNT/usr/lib/python3/dist-packages/cloudinit/config/cc_netplan_nm_patch.py" ]; then
  sed -i "/$NETPLAN_NM_LINE/d" "$MNT/etc/cloud/cloud.cfg"
  if grep -q "$NETPLAN_NM_LINE" "$MNT/etc/cloud/cloud.cfg"; then
    die "netplan_nm_patch is still listed in /etc/cloud/cloud.cfg"
  fi
  echo "Removed netplan_nm_patch from /etc/cloud/cloud.cfg (cloud-init no longer has that module)"
fi
# plymouth-quit and plymouth-quit-wait: the first would close the loading screen as soon as the system is up, but
# firstboot.sh only runs after that (it waits for cloud-init). Just delaying it would hang the boot: the login prompt
# waits for plymouth-quit-wait, the rest of the boot for the login prompt, and cloud-init for the rest of the boot. So
# the player, firstboot.sh or videoloop-splash-fallback closes it instead.
# plymouth-poweroff and plymouth-halt: "Loading" while the Pi shuts down would be wrong. plymouth-reboot stays.
for unit in plymouth-quit plymouth-quit-wait plymouth-poweroff plymouth-halt; do
  in_chroot systemctl mask "$unit.service"
  [ "$(readlink "$MNT/etc/systemd/system/$unit.service")" = /dev/null ] || die "$unit.service was not masked"
done
# Closes the loading screen 60 s after power-on (on the first boot: after firstboot.sh) if the player never started.
install -m 0644 "$REPO/deploy/videoloop-splash-fallback.service" "$MNT/etc/systemd/system/videoloop-splash-fallback.service"
install -m 0644 "$REPO/deploy/videoloop-splash-fallback.timer" "$MNT/etc/systemd/system/videoloop-splash-fallback.timer"
in_chroot systemctl enable videoloop-splash-fallback.timer
[ -L "$MNT/etc/systemd/system/timers.target.wants/videoloop-splash-fallback.timer" ] \
  || die "videoloop-splash-fallback.timer was not enabled"

# Baked in so a card runs the script recorded in this image's manifest. videoloop-setup.service runs it at every boot
# until the setup has finished.
install -m 0755 "$REPO/deploy/firstboot.sh" "$MNT/opt/videoloop/firstboot.sh"
install -m 0644 "$REPO/deploy/videoloop-setup.service" "$MNT/etc/systemd/system/videoloop-setup.service"
in_chroot systemctl enable videoloop-setup.service
[ -L "$MNT/etc/systemd/system/cloud-init.target.wants/videoloop-setup.service" ] \
  || die "videoloop-setup.service was not enabled"

cat > "$MNT/opt/videoloop/IMAGE-VERSION" <<EOF
version: $VERSION
base image: $BASE_NAME ($BASE_MODE)
base release date: $RELEASE_DATE
built (UTC): $BUILT_UTC
commit: $COMMIT
EOF
chmod 0644 "$MNT/opt/videoloop/IMAGE-VERSION"

# ----- Manifest (see "Provenance" at the top) -----
# One "key: value" per line, then a "[packages]" line and one "package version architecture" line per
# installed package. The imager reads the key lines (it stops at "[packages]"); firstboot.sh logs the commit.
MANIFEST_HEAD="$WORK/manifest-head.txt"
MANIFEST_PACKAGES="$WORK/manifest-packages.txt"
cat > "$MANIFEST_HEAD" <<EOF
format: videoloop-image-manifest/1
version: $VERSION
commit: $COMMIT
builder: $BUILDER
ci-run: ${CI_RUN:-none}
built-utc: $BUILT_UTC
base-image-mode: $BASE_MODE
base-image-verified: $BASE_VERIFIED
base-image-name: $BASE_NAME
base-image-url: $BASE_URL
base-image-sha256: $BASE_SHA256
base-release-date: $RELEASE_DATE
base-extract-sha256: ${EXTRACT_SHA256:-not published}
videoloophost-sha256: $(sha256sum "$HOST_DIR/VideoLoopHost" | cut -d' ' -f1)
appsettings-sha256: $(sha256sum "$HOST_DIR/appsettings.json" | cut -d' ' -f1)
firstboot-sha256: $(sha256sum "$REPO/deploy/firstboot.sh" | cut -d' ' -f1)
setup-service-sha256: $(sha256sum "$REPO/deploy/videoloop-setup.service" | cut -d' ' -f1)
videoloop-service-sha256: $(sha256sum "$REPO/deploy/videoloop.service" | cut -d' ' -f1)
asound-conf-sha256: $(sha256sum "$REPO/deploy/asound.conf" | cut -d' ' -f1)
journald-conf-sha256: $(sha256sum "$REPO/deploy/journald-videoloop.conf" | cut -d' ' -f1)
remount-fs-conf-sha256: $(sha256sum "$REPO/deploy/remount-fs-videoloop.conf" | cut -d' ' -f1)
swap-conf-sha256: $(sha256sum "$REPO/deploy/swap-videoloop.conf" | cut -d' ' -f1)
boot-status-sha256: $(sha256sum "$REPO/deploy/boot-status.sh" | cut -d' ' -f1)
boot-status-service-sha256: $(sha256sum "$REPO/deploy/videoloop-boot-status.service" | cut -d' ' -f1)
fan-selftest-sha256: $(sha256sum "$REPO/deploy/fan-selftest.sh" | cut -d' ' -f1)
fan-selftest-service-sha256: $(sha256sum "$REPO/deploy/videoloop-fan-selftest.service" | cut -d' ' -f1)
splash-theme-sha256: $(cd "$REPO/deploy/splash" && sha256sum "${SPLASH_FILES[@]}" | sha256sum | cut -d' ' -f1)
splash-kernel-option-conf-sha256: $(sha256sum "$REPO/deploy/splash-kernel-option-videoloop.conf" | cut -d' ' -f1)
getty-tty1-conf-sha256: $(sha256sum "$REPO/deploy/getty-tty1-videoloop.conf" | cut -d' ' -f1)
splash-fallback-service-sha256: $(sha256sum "$REPO/deploy/videoloop-splash-fallback.service" | cut -d' ' -f1)
splash-fallback-timer-sha256: $(sha256sum "$REPO/deploy/videoloop-splash-fallback.timer" | cut -d' ' -f1)
cloud-init-console-conf-sha256: $(sha256sum "$REPO/deploy/cloud-init-console-videoloop.conf" | cut -d' ' -f1)
EOF
# The ${...} are dpkg-query's own format fields, not shell variables, so the single quotes are deliberate.
# shellcheck disable=SC2016
in_chroot dpkg-query -W -f='${Package} ${Version} ${Architecture}\n' | LC_ALL=C sort > "$MANIFEST_PACKAGES"
[ -s "$MANIFEST_PACKAGES" ] || die "dpkg-query listed no packages"
{
  cat "$MANIFEST_HEAD"
  echo "packages: $(wc -l < "$MANIFEST_PACKAGES")"
  echo "[packages]"
  cat "$MANIFEST_PACKAGES"
} > "$MNT/opt/videoloop/image-manifest.txt"
chmod 0644 "$MNT/opt/videoloop/image-manifest.txt"

# ----- License files and the source list (see "Licenses" at the top) -----
# The license texts must survive: a dpkg path-exclude for /usr/share/doc (some slimmed-down images have one)
# would have dropped the copyright files of the packages installed above. mpv and alsa-utils were installed by
# this script, so their copyright files are the ones to check.
for pkg in mpv alsa-utils; do
  [ -f "$MNT/usr/share/doc/$pkg/copyright" ] || die "/usr/share/doc/$pkg/copyright is missing from the image: license texts must be kept (check /etc/dpkg/dpkg.cfg.d for a path-exclude)"
done
SOURCES_LIST="$WORK/image-sources.txt"
"$REPO/deploy/collect-sources.sh" list --rootfs "$MNT" --out "$SOURCES_LIST"
install -m 0644 "$SOURCES_LIST" "$MNT/opt/videoloop/image-sources.txt"
# Plain-text copies, so they read the same with "less" on the Pi or in Notepad on the boot partition. The boot
# partition (FAT, readable on any PC) gets the offer too, because it is the part of the card people actually see.
install -m 0644 "$REPO/docs/SOURCE-OFFER.md" "$MNT/opt/videoloop/SOURCE-OFFER.txt"
# cp, not install -m: FAT has no Unix permissions, and chmod on it can fail with "Operation not permitted".
cp "$REPO/docs/SOURCE-OFFER.md" "$MNT/boot/firmware/SOURCE-OFFER.txt"
install -m 0644 "$REPO/THIRD-PARTY-NOTICES.md" "$MNT/opt/videoloop/THIRD-PARTY-NOTICES.md"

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

# Discard freed blocks (zeros in the image file) so xz compresses them away, where the loop device supports it.
fstrim "$MNT/boot/firmware" 2>/dev/null || true
fstrim "$MNT" 2>/dev/null || true
sync

cleanup
LOOP=""
trap - EXIT

# ----- Compress -----
NAME="videoloop-${VERSION}-${RELEASE_DATE}-arm64-lite.img.xz"

# The finished image's own size and SHA-256, before compression: the imager checks that the card is big enough
# before it writes anything, and checks the decompressed bytes against this SHA-256 while writing.
IMAGE_SIZE="$(stat -c %s "$IMG")"
IMAGE_SHA256="$(sha256sum "$IMG" | cut -d' ' -f1)"

echo "Compressing to $OUT/$NAME"
# -T0: one thread per CPU core.
xz -T0 -c "$IMG" > "$OUT/$NAME"
rm -f "$IMG"
(cd "$OUT" && sha256sum "$NAME" > "$NAME.sha256")

# The values that pin this exact base image, ready to copy over deploy/base-image.env (same header, so a pin
# changes only the four values). A local --base-image has no download URL, so there is nothing to pin.
rm -f "$OUT/$NAME.base-image.env"
if [ "$BASE_MODE" != local ]; then
  {
    grep '^#' "$BASE_IMAGE_ENV" || true # a hand-written pin may have no comments
    echo "BASE_IMAGE_URL=$BASE_URL"
    echo "BASE_IMAGE_SHA256=$BASE_SHA256"
    echo "BASE_IMAGE_RELEASE_DATE=$RELEASE_DATE"
    echo "BASE_IMAGE_EXTRACT_SHA256=$EXTRACT_SHA256"
  } > "$OUT/$NAME.base-image.env"
fi

# The manifest published next to the image: the same lines as /opt/videoloop/image-manifest.txt plus what can
# only be known once the image is finished.
{
  cat "$MANIFEST_HEAD"
  echo "image-name: $NAME"
  echo "image-size-uncompressed: $IMAGE_SIZE"
  echo "image-sha256-uncompressed: $IMAGE_SHA256"
  echo "image-sha256-xz: $(cut -d' ' -f1 "$OUT/$NAME.sha256")"
  echo "packages: $(wc -l < "$MANIFEST_PACKAGES")"
  echo "[packages]"
  cat "$MANIFEST_PACKAGES"
} > "$OUT/$NAME.manifest.txt"
rm -f "$MANIFEST_HEAD" "$MANIFEST_PACKAGES"
# The source list next to the image, for deploy/collect-sources.sh fetch (and as a release file).
mv -f "$SOURCES_LIST" "$OUT/$NAME.sources.txt"

echo "Done: $OUT/$NAME"
cat "$OUT/$NAME.sha256"
# The key lines of the manifest for the build log: sed prints up to the "[packages]" line, then quits.
sed '/^\[packages\]$/q' "$OUT/$NAME.manifest.txt"

if [ -f "$OUT/$NAME.base-image.env" ]; then
  echo
  echo "To pin this base image, copy $OUT/$NAME.base-image.env over deploy/base-image.env and commit it."
fi
