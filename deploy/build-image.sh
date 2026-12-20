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
#   --out         where the finished videoloop-<version>-<release date>-arm64-lite.img.xz, its .sha256 and its
#                 .manifest.txt go; the downloaded base image is cached in <out>/cache
#   --version     version written into the image (/opt/videoloop/IMAGE-VERSION) and the file name
#   --latest      look up the current Raspberry Pi OS Lite arm64 image in Raspberry Pi's OS list instead of
#                 using the one pinned in deploy/base-image.env, and print the lines to paste into that file
#   --base-image  use this Raspberry Pi OS Lite arm64 .img.xz instead of downloading one. It must be checked:
#                 give its SHA-256 with --base-sha256, or put <file>.sha256 (sha256sum format) next to it
#   --base-sha256 the expected SHA-256 of the --base-image file
#   --allow-unverified-base  use --base-image without any SHA-256 to check it against (recorded in the manifest)
#   --extra-mb    how much to grow the root partition by, in MB (default 1024)
#
# Base image: by default the image pinned in deploy/base-image.env (URL, SHA-256, release date), so the starting
# point of every build is chosen in a reviewed commit. The manifest's base-image-mode line says which of
# pinned, latest or local was used.
#
# videoloop.service is installed but NOT enabled: firstboot.sh (baked into the image as
# /opt/videoloop/firstboot.sh and run by cloud-init on the card's first boot) enables it once the card's own
# video and settings are in place.
#
# Provenance: every image records exactly what it was built from, so any card can be traced back to it.
#   /opt/videoloop/image-manifest.txt (inside the image) and <image>.manifest.txt (next to the .img.xz, attached
#   to the GitHub release) hold the git commit (with "-dirty" when the working tree had uncommitted changes),
#   the build time, who built it (ci or local), the base image's URL and SHA-256, the SHA-256 of each file
#   copied in, and the full package list (dpkg-query) of the finished image. The copy next to the .img.xz also
#   holds the finished image's uncompressed size and SHA-256, which the imager uses to check that the card is
#   big enough before writing and that the image decompressed to exactly the published bytes. Those two values
#   cannot be inside the image itself: writing them in would change the very bytes they describe.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OS_LIST_URL=https://downloads.raspberrypi.com/os_list_imagingutility_v4.json

usage() {
  cat <<'USAGE'
Usage: sudo deploy/build-image.sh --host <publish dir> --out <dir> --version <v>
            [--latest | --base-image <file.img.xz> [--base-sha256 <hex> | --allow-unverified-base]] [--extra-mb N]

Builds a Raspberry Pi OS Lite arm64 image with mpv, alsa-utils and VideoLoopHost preinstalled.
  --host        dotnet publish output for linux-arm64 (VideoLoopHost, appsettings.json)
  --out         output directory for the .img.xz, .sha256 and .manifest.txt (base image cached in <out>/cache)
  --version     version string written to /opt/videoloop/IMAGE-VERSION and the file name
  --latest      use the current Raspberry Pi OS Lite arm64 image from Raspberry Pi's OS list instead of the one
                pinned in deploy/base-image.env, and print the values to paste into that file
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
for f in asound.conf videoloop.service firstboot.sh journald-videoloop.conf videoloop-boot-status.service boot-status.sh; do
  [ -f "$REPO/deploy/$f" ] || die "not found: $REPO/deploy/$f"
done

# ----- Provenance: which source this image is built from -----
# In GitHub Actions the commit is the one the workflow checked out (GITHUB_SHA; the workflow passes it through
# sudo with --preserve-env). Elsewhere it is read from git. safe.directory: this script runs as root while the
# repository usually belongs to the user who cloned it, and git refuses to read a repository owned by someone
# else unless told it is safe.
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

# "-dirty" marks an image built from a working tree with uncommitted changes to tracked files: the commit alone
# then does not describe what went in. Untracked files are ignored, because build output (artifacts/, out/)
# is untracked too.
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
#   pinned  (default)    the URL, SHA-256 and release date in deploy/base-image.env
#   latest  (--latest)   whatever Raspberry Pi's OS list names as current today; prints the values to pin
#   local   (--base-image) a file on this machine, checked against a SHA-256 unless --allow-unverified-base
EXTRACT_SHA256=""
EXPECTED_BASE_SHA256=""
BASE_VERIFIED=yes

is_sha256() {
  [[ "$1" =~ ^[0-9a-f]{64}$ ]]
}

# Reads one KEY=value line from deploy/base-image.env. The file is parsed, never sourced, so a stray line in
# it can never run as a command during a root build. Prints the value (empty when the key is missing).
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

  # A local file must be checked against a SHA-256 from somewhere else: --base-sha256, or <file>.sha256 in the
  # usual "sha256sum" format ("<hex>  <name>"; only the first word is used). Without one the build stops unless
  # --allow-unverified-base says it is deliberate, and the manifest then says "unverified".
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
elif [ "$LATEST" = yes ]; then
  BASE_MODE=latest
  echo "Looking up the current Raspberry Pi OS Lite (64-bit) in $OS_LIST_URL"
  OS_JSON="$(curl -fsSL --retry 3 "$OS_LIST_URL")"
  ENTRY="$(jq -c '[.. | objects | select((.url? // "") | contains("/raspios_lite_arm64/"))][0]' <<<"$OS_JSON")"
  if [ -z "$ENTRY" ] || [ "$ENTRY" = null ]; then
    die "no raspios_lite_arm64 entry in the OS list"
  fi

  URL="$(jq -r '.url' <<<"$ENTRY")"
  RELEASE_DATE="$(jq -r '.release_date // "unknown"' <<<"$ENTRY")"
  DOWNLOAD_SIZE="$(jq -r '.image_download_size // empty' <<<"$ENTRY")"
  EXPECTED_BASE_SHA256="$(jq -r '.image_download_sha256 // empty' <<<"$ENTRY" | tr 'A-F' 'a-f')"
  EXTRACT_SHA256="$(jq -r '.extract_sha256 // empty' <<<"$ENTRY" | tr 'A-F' 'a-f')"
  # The prep tool configures the card through cloud-init (user-data on the boot partition), so the base
  # image must be one that runs cloud-init on first boot.
  jq -e '(.init_format // "") | tostring | contains("cloudinit")' <<<"$ENTRY" >/dev/null \
    || die "the current Raspberry Pi OS Lite image does not use cloud-init (init_format: $(jq -r '.init_format // "none"' <<<"$ENTRY"))"

  BASE_NAME="$(basename "$URL")"
  BASE_IMAGE="$OUT/cache/$BASE_NAME"
  fetch_base "$URL" "$BASE_IMAGE" "$EXPECTED_BASE_SHA256"
  if [ -n "$DOWNLOAD_SIZE" ]; then
    actual="$(stat -c %s "$BASE_IMAGE")"
    [ "$actual" = "$DOWNLOAD_SIZE" ] || die "downloaded size $actual does not match image_download_size $DOWNLOAD_SIZE"
  fi
  if [ -z "$EXPECTED_BASE_SHA256" ]; then
    # Only the size (above) and, when published, extract_sha256 (after decompressing) are checked then.
    BASE_VERIFIED=no
    echo "WARNING: the OS list publishes no image_download_sha256 for $BASE_NAME." >&2
  fi
  BASE_URL="$URL"
else
  BASE_MODE=pinned
  [ -f "$BASE_IMAGE_ENV" ] || die "not found: $BASE_IMAGE_ENV (it pins the base image; run once with --latest to get its values)"
  BASE_URL="$(env_value BASE_IMAGE_URL)"
  EXPECTED_BASE_SHA256="$(env_value BASE_IMAGE_SHA256)"
  RELEASE_DATE="$(env_value BASE_IMAGE_RELEASE_DATE)"
  EXTRACT_SHA256="$(env_value BASE_IMAGE_EXTRACT_SHA256)"

  # The file ships with PLACEHOLDER values until someone with access to downloads.raspberrypi.com fills it in.
  # Stop with the way out instead of failing later on a download of "PLACEHOLDER".
  if [[ "$BASE_URL$EXPECTED_BASE_SHA256$RELEASE_DATE" == *PLACEHOLDER* ]] || [ -z "$BASE_URL" ] || [ -z "$EXPECTED_BASE_SHA256" ] || [ -z "$RELEASE_DATE" ]; then
    die "deploy/base-image.env still holds placeholder values, so there is no pinned base image yet. Run this script once with --latest: it builds from the current Raspberry Pi OS Lite image and prints the BASE_IMAGE_* lines to paste into deploy/base-image.env. Commit that, then build without --latest."
  fi
  # A placeholder in the optional extract value only means "not known".
  if [ "$EXTRACT_SHA256" = PLACEHOLDER ]; then
    EXTRACT_SHA256=""
  fi
  # sha256sum prints lowercase; accept values pasted in uppercase too.
  EXPECTED_BASE_SHA256="${EXPECTED_BASE_SHA256,,}"
  EXTRACT_SHA256="${EXTRACT_SHA256,,}"
  [[ "$BASE_URL" == https://downloads.raspberrypi.com/* ]] || die "BASE_IMAGE_URL in deploy/base-image.env must start with https://downloads.raspberrypi.com/ (got: $BASE_URL)"
  is_sha256 "$EXPECTED_BASE_SHA256" || die "BASE_IMAGE_SHA256 in deploy/base-image.env must be 64 hex digits"
  [[ "$RELEASE_DATE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] || die "BASE_IMAGE_RELEASE_DATE in deploy/base-image.env must look like 2025-05-13"
  if [ -n "$EXTRACT_SHA256" ]; then
    is_sha256 "$EXTRACT_SHA256" || die "BASE_IMAGE_EXTRACT_SHA256 in deploy/base-image.env must be 64 hex digits or empty"
  fi

  BASE_NAME="$(basename "$BASE_URL")"
  [[ "$BASE_NAME" =~ ^[A-Za-z0-9._-]+\.img\.xz$ ]] || die "BASE_IMAGE_URL in deploy/base-image.env must end in a plain <name>.img.xz"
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

# The imager configures each card through cloud-init (user-data on the boot partition runs firstboot.sh), so a
# base image without cloud-init would boot to a login prompt and never set itself up. Raspberry Pi OS Trixie
# and newer ship /etc/cloud; a --base-image that lacks it (Bookworm or older, or some other OS) is refused here
# instead of producing an image whose cards silently do nothing.
[ -d "$MNT/etc/cloud" ] || die "the base image has no /etc/cloud, so cloud-init is not installed: use Raspberry Pi OS Lite (64-bit) Trixie or newer"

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
# The Pi's firmware does not load /boot/initrd.img-*: it loads the copy on the boot partition that
# config.txt's auto_initramfs names, "initramfs8" for the Pi 4 (and Pi 3/Zero 2 W, 64-bit) and "initramfs_2712"
# for the Pi 5. Raspberry Pi OS's initramfs hook copies the rebuilt image there; check those copies too, because
# an initramfs without overlayroot boots normally but silently ignores overlayroot=tmpfs, leaving the root file
# system writable while firstboot.sh reports the overlay as switched on. initramfs8 is required (this image is
# for the Pi 4); initramfs_2712 is checked when present.
[ -f "$MNT/boot/firmware/initramfs8" ] || die "/boot/firmware/initramfs8 is missing after update-initramfs: the Pi 4 would boot without an initramfs and so without the overlay"
for initrd in /boot/firmware/initramfs8 /boot/firmware/initramfs_2712; do
  if [ ! -f "$MNT$initrd" ]; then
    continue
  fi

  in_chroot lsinitramfs "$initrd" | grep overlayroot >/dev/null || die "overlayroot is missing from $initrd (the initramfs the firmware actually loads)"
  echo "Checked: overlayroot is in $initrd"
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
# The overlay keeps / in RAM, so a persistent journal (/var/log/journal) would only fill RAM and be lost at
# power-off anyway: keep the journal in RAM on purpose and cap it (see the file for the numbers).
install -d -m 0755 "$MNT/etc/systemd/journald.conf.d"
install -m 0644 "$REPO/deploy/journald-videoloop.conf" "$MNT/etc/systemd/journald.conf.d/videoloop.conf"
# Records, once, on the boot after the first boot, whether the read-only overlay really came up (written to
# videoloop/boot2-status.txt on the boot partition). Installed but not enabled: firstboot.sh enables it just
# before it switches the overlay on.
install -m 0755 "$REPO/deploy/boot-status.sh" "$MNT/opt/videoloop/boot-status.sh"
install -m 0644 "$REPO/deploy/videoloop-boot-status.service" "$MNT/etc/systemd/system/videoloop-boot-status.service"
# The first-boot script travels inside the image, so a card always runs the script that was built (and is
# recorded in the manifest) with this image, never whatever happens to be in the imager's working copy.
# The imager's cloud-init user-data runs it as: bash /opt/videoloop/firstboot.sh /boot/firmware/videoloop
install -m 0755 "$REPO/deploy/firstboot.sh" "$MNT/opt/videoloop/firstboot.sh"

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
videoloop-service-sha256: $(sha256sum "$REPO/deploy/videoloop.service" | cut -d' ' -f1)
asound-conf-sha256: $(sha256sum "$REPO/deploy/asound.conf" | cut -d' ' -f1)
journald-conf-sha256: $(sha256sum "$REPO/deploy/journald-videoloop.conf" | cut -d' ' -f1)
boot-status-sha256: $(sha256sum "$REPO/deploy/boot-status.sh" | cut -d' ' -f1)
boot-status-service-sha256: $(sha256sum "$REPO/deploy/videoloop-boot-status.service" | cut -d' ' -f1)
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

# The finished image's own size and SHA-256, before compression: the imager checks that the card is big enough
# before it writes anything, and checks the decompressed bytes against this SHA-256 while writing.
IMAGE_SIZE="$(stat -c %s "$IMG")"
IMAGE_SHA256="$(sha256sum "$IMG" | cut -d' ' -f1)"

echo "Compressing to $OUT/$NAME"
xz -T0 -c "$IMG" > "$OUT/$NAME"
rm -f "$IMG"
(cd "$OUT" && sha256sum "$NAME" > "$NAME.sha256")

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

echo "Done: $OUT/$NAME"
cat "$OUT/$NAME.sha256"
# The key lines of the manifest (everything up to the package list), for the build log.
sed '/^\[packages\]$/q' "$OUT/$NAME.manifest.txt"

# --latest: the values that pin this exact base image, for deploy/base-image.env.
if [ "$BASE_MODE" = latest ]; then
  echo
  echo "To pin this base image, replace the BASE_IMAGE_* lines in deploy/base-image.env with:"
  echo "BASE_IMAGE_URL=$BASE_URL"
  echo "BASE_IMAGE_SHA256=$BASE_SHA256"
  echo "BASE_IMAGE_RELEASE_DATE=$RELEASE_DATE"
  echo "BASE_IMAGE_EXTRACT_SHA256=$EXTRACT_SHA256"
fi
