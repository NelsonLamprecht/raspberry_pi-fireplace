#!/usr/bin/env bash
# Collects the corresponding source code for every package in a Video Loop SD card image, so each image release
# can be published together with the source the GPL and LGPL ask for (see docs/SOURCE-OFFER.md and
# THIRD-PARTY-NOTICES.md). Normally run by GitHub Actions (.github/workflows/image.yml, job "sources").
#
# Two steps, as two subcommands:
#
#   deploy/collect-sources.sh list --rootfs <dir> [--out <file>]
#       Writes the image's source list: for every installed binary package, the Debian source package and source
#       version it was built from, plus whether its copyright file mentions the GPL family. build-image.sh runs
#       this while the image is mounted and keeps the result as /opt/videoloop/image-sources.txt (inside the
#       image) and <image>.sources.txt (next to the .img.xz).
#
#   deploy/collect-sources.sh fetch --sources-list <file> --version <v> [--out <dir>] [options]
#       Downloads every source package named in that list (the .dsc and the tarballs it names, each checked
#       against its SHA-256) into <out>/sources/<v>/, then packs the folder into release-sized parts:
#         <out>/videoloop-<v>-sources.tar.part-aa, -ab, ...   (cat them together to get one plain .tar)
#         <out>/videoloop-<v>-sources.SHA256SUMS               (SHA-256 of every part)
#       Runs on any Linux machine with bash, curl, jq, xz, gzip, awk, sha256sum, sha1sum, tar and split: nothing
#       from the arm64 image is executed, so an ordinary x86-64 runner is fine.
#
# Where the sources come from, in this order, per source package and exact version:
#   1. The Sources indices of the archives Raspberry Pi OS installs from (deb.debian.org for <suite>,
#      <suite>-updates, security.debian.org for <suite>-security, and archive.raspberrypi.com for <suite>). Each
#      file is checked against the SHA-256 the index lists.
#   2. The archive's pool, when the index has moved on to a newer version but the old files are still there
#      (archive.raspberrypi.com keeps old versions in its pool much longer than its index lists them). The files
#      are checked against the SHA-256 in the downloaded .dsc.
#   3. snapshot.debian.org, which keeps every version ever uploaded to Debian (not Raspberry Pi's own
#      packages). Files there are addressed by their SHA-1, which is checked.
# Why download the files directly instead of "apt-get source": apt-get source needs a Debian system with
# deb-src entries and the archive keys of both Debian and Raspberry Pi, and only finds versions the index still
# lists. Fetching from the indices works on any runner, checks the same SHA-256 values apt would, and lets the
# pool and snapshot fallbacks find versions that apt would no longer offer.
#
# The Raspberry Pi kernel: Raspberry Pi OS's kernel packages (linux-image-*-rpi-v8, linux-image-*-rpi-2712, ...)
# are built from the Debian-style source package "linux" (version like 1:6.12.x-1+rpt1) that archive.raspberrypi.com
# publishes; it is the raspberrypi/linux tree at the commit the kernel was built from, packaged with its debian/
# folder. The list step maps the kernel binaries to that source package like any other package, so the kernel
# source arrives through the same route and is recorded in sources-index.txt with the archive it came from. The
# boot firmware (start*.elf, fixup*.dat) is the "raspi-firmware" source package from the same archive.
#
# Missing sources: every source package that could not be fetched is listed in missing-sources.txt inside the
# bundle (and printed). The command then fails (exit 1) when any missing package's copyright file mentions the
# GPL family (GPL, LGPL, AGPL) or has no copyright file at all (unknown counts as copyleft, to be safe), because
# publishing the image without that source would break its license. Missing sources of other packages (for
# example BSD- or MIT-licensed ones) are only a warning: their licenses do not require publishing source. Pass
# --warn-only to turn the failure into a warning too (for local experiments; never for a release).
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# GitHub refuses release assets of 2 GiB (2048 MiB) or more. 1900 MiB per part ("M" in split means MiB) stays
# well clear of that limit, leaving about 148 MiB of headroom, while keeping the number of parts low. The
# source tarballs inside are already compressed, so the bundle is a plain (uncompressed) tar: compressing it
# again would cost a lot of time for almost no saving.
SPLIT_SIZE=1900M

DEBIAN_MIRROR=https://deb.debian.org/debian
SECURITY_MIRROR=https://security.debian.org/debian-security
RASPI_MIRROR=https://archive.raspberrypi.com/debian
SNAPSHOT_URL=https://snapshot.debian.org

# The components of the Debian archive. Raspberry Pi OS enables main, contrib, non-free and non-free-firmware
# (the Wi-Fi and Bluetooth firmware come from non-free-firmware); asking for all of them costs only a few
# small index downloads. archive.raspberrypi.com has a single "main" component.
DEBIAN_COMPONENTS="main contrib non-free non-free-firmware"

usage() {
  cat <<'USAGE'
Usage:
  deploy/collect-sources.sh list --rootfs <dir> [--out <file>]
  deploy/collect-sources.sh fetch --sources-list <file> --version <v> [--out <dir>] [options]

list    Write the source list of the image mounted at <dir> (to <file>, or standard output).
fetch   Download every source package in the list into <out>/sources/<v>/ and pack it into
        <out>/videoloop-<v>-sources.tar.part-* with <out>/videoloop-<v>-sources.SHA256SUMS.
  --out <dir>              output directory (default: out, relative to the repository)
  --suite <name>           Debian suite (default: os-codename from the list, for example trixie)
  --dry-run                resolve every package against the indices and report, but download no sources
                           and pack nothing
  --warn-only              do not fail when copyleft sources are missing (never use for a release)
  --split-size <size>      size of each part, as for split -b (default 1900M)
  --debian-mirror <url>    default https://deb.debian.org/debian
  --security-mirror <url>  default https://security.debian.org/debian-security
  --raspi-mirror <url>     default https://archive.raspberrypi.com/debian
  --snapshot-url <url>     default https://snapshot.debian.org ("none" to skip the snapshot fallback)
  --help                   show this help
USAGE
}

die() {
  echo "ERROR: $*" >&2
  exit 1
}

warn() {
  echo "WARNING: $*" >&2
}

# Downloads <url> to <file>; fails (non-zero) on HTTP errors instead of saving an error page. --retry 3 rides
# out the short network hiccups CI runners see; a missing file (404) is not retried by curl.
fetch_url() {
  curl -fsSL --retry 3 --retry-delay 5 --connect-timeout 30 -o "$2" "$1"
}

# ======================================================================================================================
# list
# ======================================================================================================================

# The copyright file of an installed package, as a path under <rootfs>. /usr/share/doc/<package> is sometimes a
# symlink to another package's folder (for example libfoo-dev -> libfoo1); an absolute link target would point at
# the build machine's own /usr/share/doc, so it is re-rooted under <rootfs>.
copyright_file() {
  local rootfs="$1" package="$2" doc target
  doc="$rootfs/usr/share/doc/$package"
  if [ -L "$doc" ]; then
    target="$(readlink "$doc")"
    case "$target" in
      /*) doc="$rootfs$target" ;;
      *) doc="$rootfs/usr/share/doc/$target" ;;
    esac
  fi
  echo "$doc/copyright"
}

cmd_list() {
  local rootfs="" out=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --help|-h) usage; exit 0 ;;
      --rootfs) [ $# -ge 2 ] || die "--rootfs needs a value"; rootfs="$2"; shift 2 ;;
      --out) [ $# -ge 2 ] || die "--out needs a value"; out="$2"; shift 2 ;;
      *) usage >&2; die "unknown argument for list: $1" ;;
    esac
  done
  [ -n "$rootfs" ] || die "--rootfs is required"
  [ -d "$rootfs/var/lib/dpkg" ] || die "not a Debian root file system (no var/lib/dpkg): $rootfs"

  # One line per installed package: status, package, version, architecture, source package, source version.
  # ${source:Package} and ${source:Version} are dpkg's own fields for "built from": they fall back to the binary
  # package's name and version when the package names no separate source, and they drop the "(version)" part a
  # Source: field can carry (binNMUs such as 1.2-3+b1 are rebuilt from source version 1.2-3). The ${...} are
  # dpkg-query format fields, not shell variables, so the single quotes are deliberate.
  # shellcheck disable=SC2016
  local format='${db:Status-Status}\t${Package}\t${Version}\t${Architecture}\t${source:Package}\t${source:Version}\n'
  local rows
  # Inside the image (chroot) when we are root and it has dpkg-query: the image's own dpkg reads its own
  # database, which is the most faithful answer. Otherwise the build machine's dpkg-query reads the image's
  # database with --admindir (needs dpkg on the build machine, but no root and no arm64 emulation).
  if [ "$(id -u)" -eq 0 ] && [ -x "$rootfs/usr/bin/dpkg-query" ] && chroot "$rootfs" /usr/bin/dpkg-query --version >/dev/null 2>&1; then
    rows="$(chroot "$rootfs" env LC_ALL=C /usr/bin/dpkg-query -W -f="$format")"
  elif command -v dpkg-query >/dev/null; then
    rows="$(LC_ALL=C dpkg-query --admindir="$rootfs/var/lib/dpkg" -W -f="$format")"
  else
    die "cannot read the package database: run as root on arm64 (or with qemu-user-static), or install dpkg"
  fi

  local codename=""
  if [ -f "$rootfs/etc/os-release" ]; then
    codename="$(sed -n 's/^VERSION_CODENAME=//p' "$rootfs/etc/os-release" | tr -d '"' | head -n1)"
  fi

  local body status package version arch source source_version copyleft file
  body="$(
    while IFS=$'\t' read -r status package version arch source source_version; do
      # Only packages whose files are really on the card; "config-files" (removed, configuration kept) and the
      # like are not distributed, so they need no source.
      [ "$status" = installed ] || continue
      # The GPL family (GPL, LGPL, AGPL, and the GPL-2+/LGPL-2.1+ short names of machine-readable copyright
      # files) all contain "GPL". A false match only means we insist on that package's source, which is safe; a
      # missing copyright file is "unknown", which fetch treats like copyleft.
      file="$(copyright_file "$rootfs" "${package%%:*}")"
      if [ ! -f "$file" ]; then
        copyleft=unknown
      elif grep -q 'GPL' "$file"; then
        copyleft=yes
      else
        copyleft=no
      fi
      printf '%s %s %s %s %s %s\n' "$package" "$version" "$arch" "$source" "$source_version" "$copyleft"
    done <<<"$rows" | LC_ALL=C sort
  )"
  [ -n "$body" ] || die "dpkg-query listed no installed packages in $rootfs"

  # Same "key: value" head, then a [section] line, as the image manifest (deploy/build-image.sh).
  local text
  text="$(
    echo "format: videoloop-image-sources/1"
    echo "os-codename: ${codename:-unknown}"
    echo "packages: $(wc -l <<<"$body")"
    echo "source-packages: $(awk '{ print $4 " " $5 }' <<<"$body" | LC_ALL=C sort -u | wc -l)"
    echo "columns: binary-package version architecture source-package source-version copyleft(yes|no|unknown)"
    echo "[binaries]"
    echo "$body"
  )"
  if [ -n "$out" ]; then
    printf '%s\n' "$text" > "$out"
  else
    printf '%s\n' "$text"
  fi
}

# ======================================================================================================================
# fetch
# ======================================================================================================================

# Names that end up in file paths are checked first, so a damaged or hostile index cannot write outside the
# bundle (for example with a "../" in a file name). These are the characters Debian allows in package names,
# versions and source file names.
valid_source_name() { [[ "$1" =~ ^[a-z0-9][a-z0-9.+-]+$ ]]; }
valid_version() { [[ "$1" =~ ^([0-9]+:)?[A-Za-z0-9.+~-]+$ ]]; }
valid_file_name() { [[ "$1" =~ ^[A-Za-z0-9][A-Za-z0-9.+~_-]*$ ]]; }
valid_directory() { [[ "$1" =~ ^[A-Za-z0-9][A-Za-z0-9.+~_/-]*$ ]] && [[ "$1" != *..* ]]; }

# Turns one Sources index (standard input) into lines of
#   package <TAB> version <TAB> base-url <TAB> directory <TAB> sha256:size:name[ sha256:size:name...]
# Each index stanza lists its files under "Checksums-Sha256:" as continuation lines " <sha256> <size> <name>".
sources_to_tsv() {
  awk -v base="$1" '
    function flush() {
      if (pkg != "" && ver != "" && dir != "" && files != "") print pkg "\t" ver "\t" base "\t" dir "\t" files
      pkg = ""; ver = ""; dir = ""; files = ""; insha = 0
    }
    /^$/ { flush(); next }
    /^Package:/ { pkg = $2; insha = 0; next }
    /^Version:/ { ver = $2; insha = 0; next }
    /^Directory:/ { dir = $2; insha = 0; next }
    /^Checksums-Sha256:/ { insha = 1; next }
    /^[ \t]/ { if (insha && NF == 3) files = files (files == "" ? "" : " ") $1 ":" $2 ":" $3; next }
    { insha = 0 }
    END { flush() }
  '
}

# Reads the " <sha256> <size> <name>" lines under "Checksums-Sha256:" of a .dsc (standard input) as
# sha256:size:name words. A .dsc is often PGP clear-signed; the signature lines simply do not match.
dsc_files() {
  awk '
    /^Checksums-Sha256:/ { insha = 1; next }
    /^[ \t]/ { if (insha && NF == 3) printf "%s%s:%s:%s", (n++ ? " " : ""), $1, $2, $3; next }
    { insha = 0 }
    END { if (n) print "" }
  '
}

# Downloads one index (trying .xz, then .gz, then uncompressed, because not every archive publishes every
# compression) and appends it to the lookup table. A missing index (404) is reported and skipped: not every
# suite has every component (a quiet -updates suite can lack some), and that must not stop the collection.
load_index() {
  local base="$1" suite="$2" component="$3" url ext tmp
  tmp="$WORK/index.tmp"
  for ext in xz gz plain; do
    url="$base/dists/$suite/$component/source/Sources"
    [ "$ext" = plain ] || url="$url.$ext"
    if fetch_url "$url" "$tmp" 2>/dev/null; then
      case "$ext" in
        xz) xz -dc "$tmp" ;;
        gz) gzip -dc "$tmp" ;;
        plain) cat "$tmp" ;;
      esac | sources_to_tsv "$base" >> "$INDEX"
      rm -f "$tmp"
      echo "  index: $url"
      INDICES_LOADED=$((INDICES_LOADED + 1))
      return 0
    fi
  done
  rm -f "$tmp"
  warn "no source index at $base/dists/$suite/$component/source/ (skipped)"
}

# Downloads one file of a source package into <dir> and checks its hash. <algo> is sha256 or sha1. A file that is
# already there with the right hash is kept, so a re-run after a network failure resumes instead of starting over.
fetch_checked() {
  local url="$1" dest="$2" algo="$3" want="$4" have
  if [ -f "$dest" ] && [ "$("${algo}sum" "$dest" | cut -d' ' -f1)" = "$want" ]; then
    return 0
  fi
  fetch_url "$url" "$dest.part" || { rm -f "$dest.part"; return 1; }
  have="$("${algo}sum" "$dest.part" | cut -d' ' -f1)"
  if [ "$have" != "$want" ]; then
    warn "$algo mismatch for $url (expected $want, got $have)"
    rm -f "$dest.part"
    return 1
  fi
  mv -f "$dest.part" "$dest"
}

# Downloads every sha256:size:name word of <files> from <base>/<directory> into <dest>.
fetch_file_list() {
  local base="$1" directory="$2" files="$3" dest="$4" word sha name
  for word in $files; do
    sha="${word%%:*}"
    name="${word##*:}"
    valid_file_name "$name" || { warn "refusing odd file name '$name'"; return 1; }
    fetch_checked "$base/$directory/$name" "$dest/$name" sha256 "$sha" || return 1
  done
}

# Fallback 3: snapshot.debian.org. Its API lists the files of <source> <version> by SHA-1; each file is
# downloaded by that SHA-1 and checked against it.
fetch_from_snapshot() {
  local source="$1" version="$2" dest="$3" json hash name enc_version
  [ "$SNAPSHOT_URL" != none ] || return 1
  enc_version="$(jq -rn --arg v "$version" '$v | @uri')"
  json="$WORK/snapshot.json"
  fetch_url "$SNAPSHOT_URL/mr/package/$source/$enc_version/srcfiles?fileinfo=1" "$json" 2>/dev/null || return 1
  local pairs
  # One "sha1 name" line per file; a file seen under several names (rare) uses its first name.
  pairs="$(jq -r '.fileinfo // {} | to_entries[] | "\(.key) \(.value[0].name)"' "$json")" || return 1
  [ -n "$pairs" ] || return 1
  while read -r hash name; do
    [[ "$hash" =~ ^[0-9a-f]{40}$ ]] || { warn "odd snapshot hash '$hash'"; return 1; }
    valid_file_name "$name" || { warn "refusing odd file name '$name'"; return 1; }
    fetch_checked "$SNAPSHOT_URL/file/$hash" "$dest/$name" sha1 "$hash" || return 1
  done <<<"$pairs"
}

cmd_fetch() {
  local list="" version="" out="$REPO/out" suite="" dry_run=false warn_only=false
  while [ $# -gt 0 ]; do
    case "$1" in
      --help|-h) usage; exit 0 ;;
      --sources-list) [ $# -ge 2 ] || die "--sources-list needs a value"; list="$2"; shift 2 ;;
      --version) [ $# -ge 2 ] || die "--version needs a value"; version="$2"; shift 2 ;;
      --out) [ $# -ge 2 ] || die "--out needs a value"; out="$2"; shift 2 ;;
      --suite) [ $# -ge 2 ] || die "--suite needs a value"; suite="$2"; shift 2 ;;
      --dry-run) dry_run=true; shift ;;
      --warn-only) warn_only=true; shift ;;
      --split-size) [ $# -ge 2 ] || die "--split-size needs a value"; SPLIT_SIZE="$2"; shift 2 ;;
      --debian-mirror) [ $# -ge 2 ] || die "--debian-mirror needs a value"; DEBIAN_MIRROR="${2%/}"; shift 2 ;;
      --security-mirror) [ $# -ge 2 ] || die "--security-mirror needs a value"; SECURITY_MIRROR="${2%/}"; shift 2 ;;
      --raspi-mirror) [ $# -ge 2 ] || die "--raspi-mirror needs a value"; RASPI_MIRROR="${2%/}"; shift 2 ;;
      --snapshot-url) [ $# -ge 2 ] || die "--snapshot-url needs a value"; SNAPSHOT_URL="${2%/}"; shift 2 ;;
      *) usage >&2; die "unknown argument for fetch: $1" ;;
    esac
  done
  [ -n "$list" ] || die "--sources-list is required (the image's <image>.sources.txt or /opt/videoloop/image-sources.txt)"
  [ -f "$list" ] || die "not found: $list"
  [ -n "$version" ] || die "--version is required"
  # Same rule as build-image.sh: the version becomes part of file names.
  [[ "$version" =~ ^[A-Za-z0-9._+-]+$ ]] || die "--version may only contain letters, digits and . _ + -"
  [[ "$SPLIT_SIZE" =~ ^[0-9]+[KMG]?$ ]] || die "--split-size must look like 1900M"
  grep -qx 'format: videoloop-image-sources/1' "$list" || die "$list is not a videoloop-image-sources/1 list"

  for cmd in curl jq xz gzip awk sha256sum sha1sum tar split; do
    command -v "$cmd" >/dev/null || die "missing command: $cmd"
  done

  if [ -z "$suite" ]; then
    suite="$(sed -n 's/^os-codename: //p' "$list" | head -n1)"
  fi
  if [ -z "$suite" ] || [ "$suite" = unknown ]; then
    die "the list names no os-codename; pass --suite (for example trixie)"
  fi
  [[ "$suite" =~ ^[a-z]+$ ]] || die "odd suite name: $suite"

  mkdir -p "$out"
  out="$(cd "$out" && pwd)"
  local bundle="$out/sources/$version"
  WORK="$out/sources-work"
  rm -rf "$WORK"
  mkdir -p "$WORK" "$bundle"
  INDEX="$WORK/index.tsv"
  : > "$INDEX"
  INDICES_LOADED=0

  # ----- Which source packages: one line per source package and version, with the strictest copyleft flag of
  # its binaries (yes beats unknown beats no) -----
  local wanted="$WORK/wanted.txt"
  sed '1,/^\[binaries\]$/d' "$list" | awk '
    NF == 6 {
      key = $4 " " $5
      rank = ($6 == "yes") ? 2 : ($6 == "unknown") ? 1 : 0
      if (!(key in best) || rank > best[key]) best[key] = rank
    }
    END { for (k in best) print k " " (best[k] == 2 ? "yes" : best[k] == 1 ? "unknown" : "no") }
  ' | LC_ALL=C sort > "$wanted"
  [ -s "$wanted" ] || die "no packages in $list"
  echo "Source packages to collect: $(wc -l < "$wanted") (suite $suite)"

  # ----- Load the indices. Security first, then updates, then the release, then Raspberry Pi: when the same
  # source and version is in more than one, the first is used (they are the same files). -----
  echo "Loading source indices"
  local component
  for component in $DEBIAN_COMPONENTS; do
    load_index "$SECURITY_MIRROR" "$suite-security" "$component"
  done
  for component in $DEBIAN_COMPONENTS; do
    load_index "$DEBIAN_MIRROR" "$suite-updates" "$component"
  done
  for component in $DEBIAN_COMPONENTS; do
    load_index "$DEBIAN_MIRROR" "$suite" "$component"
  done
  load_index "$RASPI_MIRROR" "$suite" main
  [ "$INDICES_LOADED" -gt 0 ] || die "no source index could be downloaded (network, or wrong --suite?)"

  # ----- Resolve every wanted source against the indices in one pass. One tab-separated line per wanted
  # source package, "-" for an empty field (bash's read would otherwise merge empty fields):
  #   kind source version base directory files candidates
  # kind is "exact" (this exact version is indexed: base, directory and files say where) or "other" (only other
  # versions are indexed, or none at all). candidates are the "base|directory" pool folders of every archive
  # that indexes the source package in any version, for the pool fallback.
  local resolved="$WORK/resolved.tsv"
  awk -F'\t' '
    FNR == NR { split($0, w, " "); want[w[1] SUBSEP w[2]] = 1; wsrc[w[1]] = 1; order[++n] = w[1] SUBSEP w[2]; next }
    {
      k = $1 SUBSEP $2
      if ((k in want) && !(k in exact)) exact[k] = $3 "\t" $4 "\t" $5
      c = $3 "|" $4
      if (($1 in wsrc) && !(($1 SUBSEP c) in seen)) { seen[$1 SUBSEP c] = 1; cand[$1] = cand[$1] (cand[$1] == "" ? "" : " ") c }
    }
    END {
      for (i = 1; i <= n; i++) {
        k = order[i]; split(k, p, SUBSEP)
        cs = (p[1] in cand) ? cand[p[1]] : "-"
        if (k in exact) print "exact\t" p[1] "\t" p[2] "\t" exact[k] "\t" cs
        else print "other\t" p[1] "\t" p[2] "\t-\t-\t-\t" cs
      }
    }
  ' "$wanted" "$INDEX" > "$resolved"

  # ----- Fetch -----
  local report="$bundle/sources-index.txt" missing="$bundle/missing-sources.txt"
  {
    echo "# Where each source package in this bundle came from."
    echo "# columns: source-package source-version copyleft(yes|no|unknown) status origin"
    echo "# status: index (exact version in the archive index; SHA-256 checked against the index),"
    echo "#         pool (older version still in the archive pool; SHA-256 checked against its .dsc),"
    echo "#         snapshot (snapshot.debian.org; SHA-1 checked), missing (see missing-sources.txt),"
    echo "#         planned (--dry-run: where it would be looked for; nothing downloaded)"
  } > "$report"
  : > "$missing"

  local kind source src_version base directory files candidates copyleft dest noepoch status origin dsc candidate
  local count=0 total
  total="$(wc -l < "$resolved")"
  while IFS=$'\t' read -r kind source src_version base directory files candidates; do
    count=$((count + 1))
    copyleft="$(awk -v s="$source" -v v="$src_version" '$1 == s && $2 == v { print $3; exit }' "$wanted")"
    if ! valid_source_name "$source" || ! valid_version "$src_version"; then
      warn "skipping odd source name or version: '$source' '$src_version'"
      echo "$source $src_version $copyleft" >> "$missing"
      echo "$source $src_version $copyleft missing invalid-name" >> "$report"
      continue
    fi
    if [ "$kind" = exact ] && ! valid_directory "$directory"; then
      warn "odd pool directory '$directory' for $source; ignoring the index entry"
      kind=other
    fi
    # File names never carry the epoch ("1:" in 1:6.12.47-1+rpt1); the folder follows the file names.
    noepoch="${src_version#*:}"
    dest="$bundle/pool/$source/$noepoch"
    status=missing
    origin=-

    if [ "$dry_run" = true ]; then
      if [ "$kind" = exact ]; then
        status=planned
        origin="$base/$directory"
      elif [ "$candidates" != - ]; then
        status=planned
        origin="pool-or-snapshot (version not indexed; pool folders: $candidates)"
      else
        # Not in any index at all: only snapshot.debian.org could still have it, and a dry run does not ask.
        status=planned
        origin="snapshot-only (not in any index; snapshot.debian.org is not asked in a dry run)"
      fi
    else
      mkdir -p "$dest"
      echo "[$count/$total] $source $src_version"
      # 1. The exact version from the index.
      if [ "$kind" = exact ] && fetch_file_list "$base" "$directory" "$files" "$dest"; then
        status=index
        origin="$base/$directory"
      fi
      # 2. The pool folder of each archive that knows the package. The .dsc has no hash to check against here
      # (the index lists another version); the files it names are then checked against the SHA-256 inside it.
      if [ "$status" = missing ] && [ "$candidates" != - ]; then
        dsc="${source}_${noepoch}.dsc"
        for candidate in $candidates; do
          base="${candidate%%|*}"
          directory="${candidate#*|}"
          valid_directory "$directory" || continue
          fetch_url "$base/$directory/$dsc" "$dest/$dsc" 2>/dev/null || continue
          files="$(dsc_files < "$dest/$dsc")"
          if [ -n "$files" ] && fetch_file_list "$base" "$directory" "$files" "$dest"; then
            status=pool
            origin="$base/$directory"
            break
          fi
        done
      fi
      # 3. snapshot.debian.org.
      if [ "$status" = missing ] && fetch_from_snapshot "$source" "$src_version" "$dest"; then
        status=snapshot
        origin="$SNAPSHOT_URL/package/$source/$src_version/"
      fi
      if [ "$status" = missing ]; then
        # Leave no half-downloaded folder that could pass for a complete source package.
        rm -rf "$dest"
        rmdir "$bundle/pool/$source" 2>/dev/null || true
      fi
    fi

    if [ "$status" = missing ]; then
      echo "$source $src_version $copyleft" >> "$missing"
    fi
    echo "$source $src_version $copyleft $status $origin" >> "$report"
  done < "$resolved"

  # ----- Summary and the missing-source rule (see the top of this file) -----
  local missing_count copyleft_missing
  missing_count="$(wc -l < "$missing")"
  copyleft_missing="$(awk '$3 != "no"' "$missing")"
  echo "Source packages: $total, missing: $missing_count"
  if [ "$missing_count" -gt 0 ]; then
    echo "Missing sources (source version copyleft):"
    sed 's/^/  /' "$missing"
  fi

  if [ "$dry_run" = true ]; then
    # A dry run never fails: it only shows where each package would come from. "pool-or-snapshot" and
    # "snapshot-only" lines are the ones a real run might still not find.
    echo "Dry run: nothing downloaded, nothing packed. Plan: $report"
    rm -rf "$WORK"
    return 0
  fi

  # ----- What goes into the bundle besides the sources -----
  cp "$list" "$bundle/image-sources.txt"
  cp "$REPO/docs/SOURCE-OFFER.md" "$bundle/SOURCE-OFFER.md"
  cp "$REPO/THIRD-PARTY-NOTICES.md" "$bundle/THIRD-PARTY-NOTICES.md"
  cat > "$bundle/README.txt" <<EOF
Corresponding source for the Video Loop image $version
=======================================================

This folder holds the source code of every Debian and Raspberry Pi OS package installed in the Video Loop
SD card image $version, including the Linux kernel (source package "linux" from archive.raspberrypi.com),
mpv and FFmpeg. See SOURCE-OFFER.md for the offer that comes with it, and THIRD-PARTY-NOTICES.md for the
licenses.

  image-sources.txt      every installed binary package and the source package and version it was built from
  sources-index.txt      where each source package was downloaded from, and how it was checked
  missing-sources.txt    source packages that could not be found (empty when the bundle is complete)
  pool/<source>/<version>/
                         the source package as Debian distributes it: a .dsc and the tarballs it names
  SHA256SUMS             SHA-256 of every file in this folder

To unpack a source package (on Debian or Ubuntu, with the dpkg-dev package installed):

  dpkg-source -x pool/<source>/<version>/<source>_<version>.dsc

The release ships this folder as videoloop-$version-sources.tar.part-aa, -ab, ... (each under GitHub's 2 GiB
file limit). Check them with "sha256sum -c videoloop-$version-sources.SHA256SUMS", then join and unpack:

  cat videoloop-$version-sources.tar.part-* | tar -xf -
EOF
  # Written outside the folder first, then moved in, so the list never tries to include itself.
  (cd "$bundle" && find . -type f ! -name SHA256SUMS -print0 | LC_ALL=C sort -z | xargs -0 sha256sum > "$WORK/SHA256SUMS")
  mv -f "$WORK/SHA256SUMS" "$bundle/SHA256SUMS"

  # ----- Pack into release-sized parts -----
  local prefix="$out/videoloop-$version-sources.tar.part-"
  rm -f "$prefix"* "$out/videoloop-$version-sources.SHA256SUMS"
  echo "Packing $bundle into ${prefix}* ($SPLIT_SIZE each)"
  # --sort=name, --owner/--group/--numeric-owner and --mtime: the same files always give the same tar bytes,
  # whoever runs it and whenever, so the parts can be checked against another run. -C "$out/sources" keeps the
  # paths inside relative ("<version>/pool/..."), never the build machine's own folders.
  tar --sort=name --owner=0 --group=0 --numeric-owner --mtime='2000-01-01 00:00:00Z' \
    -C "$out/sources" -cf - "$version" | split -b "$SPLIT_SIZE" - "$prefix"
  (cd "$out" && sha256sum "videoloop-$version-sources.tar.part-"* > "videoloop-$version-sources.SHA256SUMS")
  echo "Parts:"
  sed 's/^/  /' "$out/videoloop-$version-sources.SHA256SUMS"
  rm -rf "$WORK"

  if [ -n "$copyleft_missing" ]; then
    if [ "$warn_only" = true ]; then
      warn "copyleft (or unknown-license) sources are missing (listed above); --warn-only, so not failing"
    else
      echo "ERROR: copyleft (or unknown-license) sources are missing (listed above and in $missing)." >&2
      echo "       The image must not be published without them. Find the source, then run again." >&2
      return 1
    fi
  fi
}

# ======================================================================================================================

[ $# -gt 0 ] || { usage >&2; exit 2; }
sub="$1"
shift
case "$sub" in
  list) cmd_list "$@" ;;
  fetch) cmd_fetch "$@" ;;
  --help|-h|help) usage ;;
  *) usage >&2; die "unknown subcommand: $sub" ;;
esac
