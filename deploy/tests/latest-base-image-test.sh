#!/usr/bin/env bash
# Tests deploy/latest-base-image.sh against a small fake OS list (os_list.json next to this file) and fake
# .sha256 files, so no network is needed. Run from anywhere: bash deploy/tests/latest-base-image-test.sh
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

# 3b. --output writes to the given file, prints nothing on stdout and leaves base-image.env alone (build-image.sh
#     relies on this to use the latest image without touching the committed file).
echo committed > "$TMP/deploy/base-image.env"
BASE_IMAGE_OS_LIST="$HERE/os_list.json" bash "$TMP/deploy/latest-base-image.sh" --output "$TMP/output.env" > "$TMP/output.stdout" 2>/dev/null \
  || fail "--output failed"
cmp -s "$TMP/output.env" "$TMP/out.env" || fail "--output did not write the printed content"
[ ! -s "$TMP/output.stdout" ] || fail "--output also printed to stdout"
[ "$(cat "$TMP/deploy/base-image.env")" = committed ] || fail "--output changed base-image.env"
if bash "$SCRIPT" --output >/dev/null 2>&1; then
  fail "accepted --output without a file name"
fi

# 3c. The committed deploy/base-image.env pins nothing (empty values), so builds use the latest image by default.
for key in BASE_IMAGE_URL BASE_IMAGE_SHA256 BASE_IMAGE_RELEASE_DATE BASE_IMAGE_EXTRACT_SHA256; do
  grep -qx "$key=" "$DEPLOY/base-image.env" || fail "deploy/base-image.env should leave $key empty"
done

# 4. Entries that must not be pinned are rejected. The .sha256 fallback points at a missing file, so an entry
#    without a usable checksum fails instead of fetching one.
expect_rejected() {
  local name="$1" filter="$2"
  jq "$filter" "$HERE/os_list.json" > "$TMP/$name.json"
  if BASE_IMAGE_OS_LIST="$TMP/$name.json" BASE_IMAGE_SHA256_URL="$TMP/missing.sha256" bash "$SCRIPT" >/dev/null 2>&1; then
    fail "accepted an OS list with $name"
  fi
}
expect_rejected "no Lite arm64 entry" 'del(.os_list[1].subitems[1])'
expect_rejected "no SHA-256" 'del(.os_list[1].subitems[1].image_download_sha256)'
expect_rejected "a short SHA-256" '.os_list[1].subitems[1].image_download_sha256 = "abc"'
expect_rejected "a non-Raspberry Pi URL" '.os_list[1].subitems[1].url = "https://example.com/raspios_lite_arm64/x.img.xz"'
expect_rejected "no cloud-init" '.os_list[1].subitems[1].init_format = "systemd"'
expect_rejected "a bad release date" '.os_list[1].subitems[1].release_date = "24/11/2025"'

# 5. Without a checksum in the OS list, the SHA-256 comes from the .sha256 file published next to the image.
LITE=2025-11-24-raspios-trixie-arm64-lite.img.xz
FALLBACK=fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210
jq 'del(.os_list[1].subitems[1].image_download_sha256)' "$HERE/os_list.json" > "$TMP/nosha.json"
echo "${FALLBACK^^}  $LITE" > "$TMP/good.sha256"
if BASE_IMAGE_OS_LIST="$TMP/nosha.json" BASE_IMAGE_SHA256_URL="$TMP/good.sha256" bash "$SCRIPT" > "$TMP/fallback.env" 2>"$TMP/fallback.err"; then
  [ "$(value BASE_IMAGE_SHA256 "$TMP/fallback.env")" = "$FALLBACK" ] || fail "fallback SHA256"
  [ "$(value BASE_IMAGE_RELEASE_DATE "$TMP/fallback.env")" = "2025-11-24" ] || fail "fallback release date"
  grep -q '\.sha256' "$TMP/fallback.err" || fail "fallback did not say the checksum came from the .sha256 file"
else
  fail "rejected an entry without SHA-256 despite a valid .sha256 file"
fi

# 6. A checksum in the OS list is used as is, even when a .sha256 file would say otherwise.
BASE_IMAGE_OS_LIST="$HERE/os_list.json" BASE_IMAGE_SHA256_URL="$TMP/good.sha256" bash "$SCRIPT" > "$TMP/listsha.env" 2>/dev/null
cmp -s "$TMP/listsha.env" "$TMP/out.env" || fail "a .sha256 file overrode the OS list checksum"

# 7. A matching entry that has a checksum wins over an earlier one without.
jq '.os_list[1].subitems = [(.os_list[1].subitems[1] | del(.image_download_sha256) | .release_date = "2025-12-01")] + .os_list[1].subitems' \
  "$HERE/os_list.json" > "$TMP/twolite.json"
BASE_IMAGE_OS_LIST="$TMP/twolite.json" BASE_IMAGE_SHA256_URL="$TMP/missing.sha256" bash "$SCRIPT" > "$TMP/twolite.env" 2>/dev/null \
  || fail "did not pick the entry with a checksum"
[ "$(value BASE_IMAGE_RELEASE_DATE "$TMP/twolite.env" 2>/dev/null)" = "2025-11-24" ] || fail "picked the entry without a checksum"

# 8. A bad .sha256 file is rejected with an error that names the image and the entry's keys.
expect_bad_sidecar() {
  local name="$1" line="$2"
  printf '%s\n' "$line" > "$TMP/bad.sha256"
  if BASE_IMAGE_OS_LIST="$TMP/nosha.json" BASE_IMAGE_SHA256_URL="$TMP/bad.sha256" bash "$SCRIPT" >/dev/null 2>"$TMP/bad.err"; then
    fail "accepted a .sha256 file with $name"
  elif ! grep -q "$LITE" "$TMP/bad.err" || ! grep -q 'entry keys: .*release_date' "$TMP/bad.err"; then
    fail "unclear error for a .sha256 file with $name: $(cat "$TMP/bad.err")"
  fi
}
expect_bad_sidecar "a short checksum" "abc  $LITE"
expect_bad_sidecar "another file name" "$FALLBACK  other.img.xz"
expect_bad_sidecar "no content" ""
if BASE_IMAGE_OS_LIST="$TMP/nosha.json" BASE_IMAGE_SHA256_URL="http://downloads.raspberrypi.com/x.sha256" bash "$SCRIPT" >/dev/null 2>&1; then
  fail "accepted a plain http .sha256 URL"
fi

if [ "$failures" -gt 0 ]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "latest-base-image.sh: all checks passed"
