#!/usr/bin/env bash
# Tests deploy/latest-base-image.sh against a small fake OS list (os_list.json next to this file), so no
# network is needed. Run from anywhere: bash deploy/tests/latest-base-image-test.sh
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEPLOY="$(cd "$HERE/.." && pwd)"
SCRIPT="$DEPLOY/latest-base-image.sh"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
failures=0

fail() {
  echo "FAIL: $*" >&2
  failures=$((failures + 1))
}

# Prints the value of KEY from an env file.
value() {
  grep -E "^$1=" "$2" | tail -n 1 | cut -d= -f2-
}

# 1. Picks the Lite arm64 entry out of the nested list and lowercases its SHA-256s.
BASE_IMAGE_OS_LIST="$HERE/os_list.json" bash "$SCRIPT" > "$TMP/out.env" 2>/dev/null
[ "$(value BASE_IMAGE_URL "$TMP/out.env")" = "https://downloads.raspberrypi.com/raspios_lite_arm64/images/raspios_lite_arm64-2025-11-24/2025-11-24-raspios-trixie-arm64-lite.img.xz" ] || fail "URL"
[ "$(value BASE_IMAGE_SHA256 "$TMP/out.env")" = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" ] || fail "SHA256"
[ "$(value BASE_IMAGE_RELEASE_DATE "$TMP/out.env")" = "2025-11-24" ] || fail "release date"
[ "$(value BASE_IMAGE_EXTRACT_SHA256 "$TMP/out.env")" = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" ] || fail "extract SHA256"

# 2. The committed deploy/base-image.env has the same comment header the script writes, so a refresh only
#    changes values.
diff <(grep '^#' "$DEPLOY/base-image.env") <(grep '^#' "$TMP/out.env") >/dev/null || fail "deploy/base-image.env header differs from what latest-base-image.sh writes"

# 3. --write overwrites base-image.env next to the script (a copy here, not the real one).
mkdir -p "$TMP/deploy"
cp "$SCRIPT" "$TMP/deploy/"
echo stale > "$TMP/deploy/base-image.env"
BASE_IMAGE_OS_LIST="$HERE/os_list.json" bash "$TMP/deploy/latest-base-image.sh" --write 2>/dev/null
cmp -s "$TMP/deploy/base-image.env" "$TMP/out.env" || fail "--write did not write the printed content"

# 4. Entries that must not be pinned are rejected.
expect_rejected() {
  local name="$1" filter="$2"
  jq "$filter" "$HERE/os_list.json" > "$TMP/$name.json"
  if BASE_IMAGE_OS_LIST="$TMP/$name.json" bash "$SCRIPT" >/dev/null 2>&1; then
    fail "accepted an OS list with $name"
  fi
}
expect_rejected "no Lite arm64 entry" 'del(.os_list[1].subitems[1])'
expect_rejected "no SHA-256" 'del(.os_list[1].subitems[1].image_download_sha256)'
expect_rejected "a short SHA-256" '.os_list[1].subitems[1].image_download_sha256 = "abc"'
expect_rejected "a non-Raspberry Pi URL" '.os_list[1].subitems[1].url = "https://example.com/raspios_lite_arm64/x.img.xz"'
expect_rejected "no cloud-init" '.os_list[1].subitems[1].init_format = "systemd"'
expect_rejected "a bad release date" '.os_list[1].subitems[1].release_date = "24/11/2025"'

if [ "$failures" -gt 0 ]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "latest-base-image.sh: all checks passed"
