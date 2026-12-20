#!/usr/bin/env bash
# Looks up the current Raspberry Pi OS Lite (64-bit) image in Raspberry Pi's OS list (the list Raspberry Pi
# Imager uses) and prints a deploy/base-image.env that pins it. Only the small JSON list is downloaded, not
# the image. The single place that picks the latest base image: build-image.sh runs it whenever
# deploy/base-image.env pins nothing (or with --latest).
#
#   deploy/latest-base-image.sh                  print the base-image.env
#   deploy/latest-base-image.sh --output <file>  write it to <file> instead (build-image.sh uses this)
#   deploy/latest-base-image.sh --write          overwrite deploy/base-image.env with it, pinning today's image
#
# Needs bash, curl and jq. When the OS list has no checksum for the image, the SHA-256 is read from the .sha256
# file Raspberry Pi publishes next to it. BASE_IMAGE_OS_LIST=<url or local file> reads another OS list and
# BASE_IMAGE_SHA256_URL=<url or local file> another .sha256 file (both used by the tests).
set -euo pipefail

DEPLOY="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OS_LIST="${BASE_IMAGE_OS_LIST:-https://downloads.raspberrypi.com/os_list_imagingutility_v4.json}"

die() {
  echo "ERROR: $*" >&2
  exit 1
}

# Where the result goes; empty means stdout.
OUTPUT=""
while [ $# -gt 0 ]; do
  case "$1" in
    --write) OUTPUT="$DEPLOY/base-image.env"; shift ;;
    --output) [ -n "${2:-}" ] || die "--output needs a file name"; OUTPUT="$2"; shift 2 ;;
    --help|-h) sed -n '2,13p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) die "unknown argument: $1 (see --help)" ;;
  esac
done

for cmd in curl jq; do
  command -v "$cmd" >/dev/null || die "missing command: $cmd"
done

echo "Reading the OS list: $OS_LIST" >&2
if [[ "$OS_LIST" == *://* ]]; then
  # -f: fail on HTTP errors; 3 retries for transient network errors.
  OS_JSON="$(curl -fsSL --retry 3 "$OS_LIST")"
else
  OS_JSON="$(cat "$OS_LIST")"
fi

# The OS list nests entries in sub-lists; walk every object for the Lite arm64 downloads and take the first
# one with a valid checksum, or else the first one (its checksum then comes from the .sha256 file below).
ENTRY="$(jq -c '[.. | objects | select((.url? // "") | tostring | contains("/raspios_lite_arm64/"))]
  | (map(select((.image_download_sha256? // "") | tostring | test("^[0-9a-fA-F]{64}$"))) + .)[0]' <<<"$OS_JSON")" \
  || die "the OS list is not valid JSON"
if [ -z "$ENTRY" ] || [ "$ENTRY" = null ]; then
  die "no raspios_lite_arm64 entry in the OS list"
fi

URL="$(jq -r '.url' <<<"$ENTRY")"
SHA256="$(jq -r '.image_download_sha256 // empty' <<<"$ENTRY" | tr 'A-F' 'a-f')"
RELEASE_DATE="$(jq -r '.release_date // empty' <<<"$ENTRY")"
EXTRACT_SHA256="$(jq -r '.extract_sha256 // empty' <<<"$ENTRY" | tr 'A-F' 'a-f')"

# The same rules build-image.sh applies to a pinned image, checked here so a bad entry never gets pinned.
[[ "$URL" =~ ^https://downloads\.raspberrypi\.com/[A-Za-z0-9._/-]+/[A-Za-z0-9._-]+\.img\.xz$ ]] \
  || die "unexpected image URL in the OS list: $URL"
if [[ ! "$SHA256" =~ ^[0-9a-f]{64}$ ]]; then
  # Raspberry Pi publishes "<sha256>  <file name>" at <image URL>.sha256; fall back to it.
  SHA_SOURCE="${BASE_IMAGE_SHA256_URL:-$URL.sha256}"
  SHA_LINE=""
  if [[ "$SHA_SOURCE" == *://* ]]; then
    [[ "$SHA_SOURCE" == https://* ]] || die "the .sha256 URL must be https: $SHA_SOURCE"
    SHA_LINE="$(curl -fsSL --retry 3 "$SHA_SOURCE" | head -n 1)" || SHA_LINE=""
  elif [ -f "$SHA_SOURCE" ]; then
    SHA_LINE="$(head -n 1 "$SHA_SOURCE")"
  fi
  read -r SHA256 SHA_FILE _ <<<"$SHA_LINE" || true
  SHA256="$(tr 'A-F' 'a-f' <<<"${SHA256:-}")"
  SHA_FILE="${SHA_FILE:-}"
  SHA_FILE="${SHA_FILE#\*}" # sha256sum marks binary mode with a leading "*"
  if [[ ! "$SHA256" =~ ^[0-9a-f]{64}$ ]] || { [ -n "$SHA_FILE" ] && [ "$SHA_FILE" != "${URL##*/}" ]; }; then
    die "no valid SHA-256 for $URL: the OS list has no valid image_download_sha256 (entry keys: $(jq -r 'keys | join(",")' <<<"$ENTRY")) and $SHA_SOURCE gave no valid checksum for ${URL##*/}"
  fi
  echo "The OS list has no checksum for this image; read it from $SHA_SOURCE" >&2
fi
[[ "$RELEASE_DATE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] || die "the OS list has no valid release_date for $URL"
if [ -n "$EXTRACT_SHA256" ] && [[ ! "$EXTRACT_SHA256" =~ ^[0-9a-f]{64}$ ]]; then
  die "the OS list has an invalid extract_sha256 for $URL"
fi
# The imager configures cards through cloud-init, so the base image must run it on first boot (Trixie or newer).
jq -e '(.init_format // "") | tostring | contains("cloudinit")' <<<"$ENTRY" >/dev/null \
  || die "the current Raspberry Pi OS Lite image does not use cloud-init (init_format: $(jq -r '.init_format // "none"' <<<"$ENTRY"))"

# The whole file, header included, so pinning changes only the four values. The committed deploy/base-image.env
# has the same header (the tests check it).
render() {
  cat <<EOF
# Optional pin for the Raspberry Pi OS Lite (64-bit) image that deploy/build-image.sh starts from.
#
# Empty values (the default): each build uses the latest image in Raspberry Pi's OS list, looked up at build
# time by deploy/latest-base-image.sh. Each image still records the base it was built from: its .manifest.txt
# has the URL, both SHA-256s and the release date, and its .base-image.env file (a release asset) holds these
# four lines with that image's values.
#
# Filled in: every build starts from exactly this image and checks it against these SHA-256s, so two builds of
# the same commit start from the same bytes. To rebuild from the base of a published image, copy its
# .base-image.env over this file and commit it; to pin today's latest image, run
# "deploy/latest-base-image.sh --write" and commit the result. Empty the values to go back to the latest image.
#
# Format: KEY=value, one per line. build-image.sh reads these four keys only and never runs this file as a script.
#   BASE_IMAGE_URL             where to download the .img.xz (must be on https://downloads.raspberrypi.com/)
#   BASE_IMAGE_SHA256          SHA-256 of the .img.xz exactly as downloaded (64 hex digits)
#   BASE_IMAGE_RELEASE_DATE    Raspberry Pi's release date (YYYY-MM-DD), used in the image's file name
#   BASE_IMAGE_EXTRACT_SHA256  SHA-256 of the decompressed .img (64 hex digits), or empty when not published
BASE_IMAGE_URL=$URL
BASE_IMAGE_SHA256=$SHA256
BASE_IMAGE_RELEASE_DATE=$RELEASE_DATE
BASE_IMAGE_EXTRACT_SHA256=$EXTRACT_SHA256
EOF
}

if [ -n "$OUTPUT" ]; then
  render > "$OUTPUT"
  echo "Wrote $OUTPUT (release $RELEASE_DATE)" >&2
else
  render
fi
