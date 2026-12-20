#!/usr/bin/env bash
# Runs once, as root, at the end of the Pi's first boot (cloud-init "runcmd" in user-data, written by the
# Video Loop imager). The imager left everything in /boot/firmware/videoloop:
#   debs/            a local package repository with mpv and everything it needs, so no network is
#                    required (optional)
#   install.sh       the normal installer, also usable by hand
#   VideoLoopHost, video.mkv, appsettings.json, asound.conf, videoloop.service
# Output goes to /var/log/videoloop-firstboot.log as well as the boot log.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec > >(tee -a /var/log/videoloop-firstboot.log) 2>&1

# ----- What the person in front of the TV sees -----
# The Pi usually has no network and nobody logs in, so progress is shown three ways:
#   1. status lines printed straight onto the HDMI console (/dev/tty1), so they appear even over the
#      login prompt;
#   2. the green activity LED (see led_* below);
#   3. a one-line result above the login prompt (/etc/issue.d/videoloop.issue), shown on every later boot.
# None of this may stop the setup, so every write tolerates failure ("|| true"). "2>/dev/null" comes
# before the "> file" redirect on purpose: redirects apply left to right, so a missing file's error
# message is already silenced when the open fails.

# Print a progress line to the log (stdout tees to it) and directly to the screen.
status() {
  echo "[Video Loop] $*"
  printf '\n[Video Loop] %s\n' "$*" 2>/dev/null > /dev/tty1 || true
}

# Where the screen-only progress goes. A variable so the progress code can be tested against a plain file
# (VIDEOLOOP_TTY=/tmp/x); exported so install.sh shows the video copy on the same screen.
TTY="${VIDEOLOOP_TTY:-/dev/tty1}"
export VIDEOLOOP_TTY="$TTY"

# Live progress for apt. Reads apt's machine-readable status lines (apt-get -o APT::Status-Fd=3) on stdin
# and keeps one self-overwriting line up to date on the screen, for example
#   [Video Loop] Installing packages:  42%  Unpacking libavcodec61 (arm64)
# Only "pmstatus:<package>[:<arch>]:<percent>:<description>" lines are used (the install itself); download
# ("dlstatus") and other lines are skipped. These lines go only to the screen, never to the log, which
# would otherwise fill with hundreds of carriage-return updates. Always returns 0 and never fails: a
# missing screen just means nothing is shown. ">>" (append) makes no difference on a real terminal but keeps
# every update when TTY points at a plain file for testing.
progress_reader() {
  local label="$1" line pct desc shown=0
  while IFS= read -r line; do
    # Package, optional architecture (cannot start with a digit), integer part of the percent, description.
    if [[ "$line" =~ ^pmstatus:[^:]*(:[^:0-9][^:]*)?:([0-9]+)(\.[0-9]*)?:(.*)$ ]]; then
      pct="${BASH_REMATCH[2]}"
      desc="${BASH_REMATCH[4]}"
      printf '\r[Video Loop] %s: %3d%%  %-40.40s' "$label" "$pct" "$desc" 2>/dev/null >> "$TTY" || true
      shown=1
    fi
  done
  # Finish the line so the next status line starts cleanly.
  if [ "$shown" -eq 1 ]; then
    printf '\n' 2>/dev/null >> "$TTY" || true
  fi
  return 0
}

# Run an apt-get command (passed as arguments, including -o APT::Status-Fd=3) with its status lines fed to
# progress_reader. apt's normal output and errors still go to stdout/stderr (the log), and the function
# returns apt's own exit status. Process substitution is used instead of a pipe so a stray child process
# that keeps fd 3 open can never make the setup wait forever; the reader is given at most 2 seconds to
# draw its last line.
apt_with_progress() {
  local label="$1" rc=0 reader
  shift
  "$@" 3> >(progress_reader "$label") || rc=$?
  # $! is the reader's process id (bash 4.4 and later); if it is not set, just carry on.
  reader="${!:-}"
  if [ -n "$reader" ]; then
    for _ in $(seq 1 20); do
      kill -0 "$reader" 2>/dev/null || break
      sleep 0.1
    done
  fi
  return "$rc"
}

# The green activity LED: "ACT" on a Pi 4 with a current kernel, "led0" on older kernels. Empty if neither
# exists (for example in a container), in which case the led_* functions do nothing.
LED=""
for candidate in /sys/class/leds/ACT /sys/class/leds/led0; do
  if [ -w "$candidate/trigger" ]; then
    LED="$candidate"
    break
  fi
done

# Remember the LED's normal trigger so it can be put back on success. The trigger file lists every
# trigger with the active one in [brackets]; fall back to mmc0 (disk activity, the Pi's default).
LED_ORIGINAL_TRIGGER=mmc0
if [ -n "$LED" ]; then
  current="$(sed -n 's/.*\[\([^]]*\)\].*/\1/p' "$LED/trigger" 2>/dev/null || true)"
  if [ -n "$current" ]; then
    LED_ORIGINAL_TRIGGER="$current"
  fi
fi

# LED meanings:
#   heartbeat (double blink, repeating) = first boot setup is running, do not power off
#   fast blink (5 times a second)       = first boot setup failed
#   normal (flickers with disk activity) = setup finished
led_setup() {
  [ -n "$LED" ] || return 0
  echo heartbeat 2>/dev/null > "$LED/trigger" || true
}
led_success() {
  [ -n "$LED" ] || return 0
  echo "$LED_ORIGINAL_TRIGGER" 2>/dev/null > "$LED/trigger" || true
}
led_failure() {
  [ -n "$LED" ] || return 0
  # The timer trigger creates delay_on/delay_off, so set the trigger first.
  echo timer 2>/dev/null > "$LED/trigger" || true
  echo 100 2>/dev/null > "$LED/delay_on" || true
  echo 100 2>/dev/null > "$LED/delay_off" || true
}

# Write the result line agetty shows above the login prompt. agetty treats a backslash as the start of an
# escape (\n, \l and so on), so the text must not contain one; dates and paths here never do.
write_issue() {
  { mkdir -p /etc/issue.d && printf '%s\n\n' "$*" > /etc/issue.d/videoloop.issue; } 2>/dev/null || true
}

# Always leave a diagnostics file on the boot partition, whether this script succeeds or fails. The Pi may
# have no network and the account may have no password, so putting the card in a PC is often the only way
# to see what happened. Every command tolerates failure so the trap itself can never hide the real error,
# and the original exit status is passed on unchanged.
write_diagnostics() {
  # Named "rc" rather than "status" so it does not read like the status() function above.
  local rc=$?

  # On failure, show it on the screen, the LED and the login prompt first, so the person watching knows
  # at once and the FAILED line also lands in the log copied below. The success path at the end of the
  # script reports its own result.
  if [ "$rc" -ne 0 ]; then
    led_failure
    write_issue "Video Loop first boot: FAILED - see /boot/firmware/videoloop/firstboot-log.txt"
    status "FAILED (exit code $rc). Details: /boot/firmware/videoloop/firstboot-log.txt - read it on a PC or log in and run: sudo cat /var/log/videoloop-firstboot.log"
  fi

  {
    echo "Video Loop first boot diagnostics"
    echo "Exit status: $rc"
    date || true
    echo
    echo "===== /var/log/videoloop-firstboot.log ====="
    cat /var/log/videoloop-firstboot.log 2>/dev/null || true
    echo
    echo "===== systemctl status videoloop userconfig ====="
    systemctl status videoloop userconfig --no-pager -l 2>&1 || true
    echo
    echo "===== journalctl -b -u videoloop (last 200 lines) ====="
    journalctl -b -u videoloop --no-pager 2>&1 | tail -n 200 || true
    echo
    echo "===== /var/log/cloud-init-output.log (last 100 lines) ====="
    tail -n 100 /var/log/cloud-init-output.log 2>&1 || true
  } > "$HERE/firstboot-log.txt" 2>&1 || true
  # The boot partition is FAT; sync so the file reaches the card even if the Pi is unplugged soon after.
  sync || true
  exit "$rc"
}
trap write_diagnostics EXIT
echo "Video Loop first boot: $(date)"
led_setup
status "First boot setup started - please wait, do not power off"

# Belt and braces: keep the legacy first-boot user wizard off on later boots (headless, no keyboard).
systemctl mask userconfig.service || true

if compgen -G "$HERE/debs/*.deb" >/dev/null && [ -f "$HERE/debs/Packages" ]; then
  # The imager left a small local package repository: mpv's complete dependency set as .deb files plus a
  # "Packages" index of them. apt reads it like any other repository and installs only what it needs, in
  # the right order. (Passing the .deb paths to apt instead would force-install every file in the folder.)
  status "Installing the player packages (offline)..."

  # apt downloads as the unprivileged "_apt" user, which may not be able to read the root-only FAT boot
  # partition, so work from a copy on the ext4 root partition that everyone can read. Removed afterwards.
  LOCAL_REPO=/var/cache/videoloop-debs
  rm -rf "$LOCAL_REPO"
  cp -r "$HERE/debs" "$LOCAL_REPO"
  chmod -R a+rX "$LOCAL_REPO"

  # A sources list naming only the local repository. [trusted=yes]: there is no signed Release file, which
  # apt accepts for a trusted flat repository ("./" means the Packages file sits in the folder itself).
  LOCAL_LIST=$(mktemp)
  echo "deb [trusted=yes] file:$LOCAL_REPO ./" > "$LOCAL_LIST"

  # Options for every apt call against the local repository:
  #   SourceList / SourceParts=/dev/null  use only the list above, not the image's network sources;
  #   List-Cleanup=false                  do not delete the network sources' package lists while updating;
  #   Check-Valid-Until / Check-Date off  the Pi has no network to set its clock, so it thinks it is 1970;
  #   Sandbox::User=root                  extra safeguard so reading the files never depends on _apt.
  APT_LOCAL=(-o Dir::Etc::SourceList="$LOCAL_LIST" -o Dir::Etc::SourceParts=/dev/null -o APT::Get::List-Cleanup=false -o Acquire::Check-Valid-Until=false -o Acquire::Check-Date=false -o APT::Sandbox::User=root)

  # "update" runs with -qq: with no Release file apt probes for Packages.xz, .gz and so on before finding the
  # plain Packages, and prints a harmless "Err ... Method gave a blank filename" for each missing variant;
  # real failures still print an "E:" line and fail.
  # No --no-download on install: with a file: repository it makes apt drop the local files from its fetch
  # list and fail with "Internal Error, Pathname to install is not absolute" (seen with apt 2.8). It is not
  # needed either: the list above names only the local folder, so apt has nothing to download from and
  # fails loudly if a package is missing.
  if ! { apt-get "${APT_LOCAL[@]}" -qq update && apt_with_progress "Installing packages" apt-get "${APT_LOCAL[@]}" -o APT::Status-Fd=3 install -y --no-install-recommends mpv alsa-utils; }; then
    # A bundled package was missing or would not install. Try once more from the network, in case the
    # Pi has one; otherwise stop here so the log says exactly why the player is not there.
    # First list what apt would still have to download (one "'URL' file size hash" line each), so the log
    # shows which packages the bundle was missing. It needs no network; "|| true" because it is only a report.
    echo "The bundled packages did not install offline. Packages apt would still need to download:"
    apt-get "${APT_LOCAL[@]}" install --print-uris -qq --no-install-recommends mpv alsa-utils || true
    rm -rf "$LOCAL_REPO" "$LOCAL_LIST"
    echo "Trying once more online..."
    if ! { apt-get update && apt_with_progress "Installing packages" apt-get -o APT::Status-Fd=3 install -y --no-install-recommends mpv alsa-utils; }; then
      echo "ERROR: the bundled packages did not install and there is no network to download them." >&2
      exit 1
    fi
  fi

  rm -rf "$LOCAL_REPO" "$LOCAL_LIST"
fi

# Tell the viewer roughly how much is being copied, since a large clip takes a while on an SD card.
# Information only: if stat fails the size is just left out.
video_mb="$(stat -c %s "$HERE/video.mkv" 2>/dev/null || true)"
if [ -n "$video_mb" ]; then
  status "Installing the player and the video (this copies about $(( video_mb / 1024 / 1024 )) MB)..."
else
  status "Installing the player and the video..."
fi

# install.sh skips its own apt step when mpv is already there.
bash "$HERE/install.sh" "$HERE/video.mkv" "$HERE/VideoLoopHost"

status "Starting the video loop..."

# Report whether the player came up, so the log (and firstboot-log.txt) says so plainly. The service may
# take a moment to start, so wait up to 15 seconds. This is information only: the script does not fail.
active=no
for _ in $(seq 1 15); do
  if systemctl is-active --quiet videoloop; then
    active=yes
    break
  fi

  sleep 1
done

if [ "$active" = yes ]; then
  echo "videoloop.service is active."
else
  echo "WARNING: videoloop.service is not active after 15 seconds; see firstboot-log.txt on the boot partition."
fi

# Free the boot partition: firmware and kernel updates need room there, and everything is in
# /opt/videoloop now. The small files stay so install.sh can be re-run by hand.
rm -rf "$HERE/debs" "$HERE/video.mkv" "$HERE/VideoLoopHost"
echo "Video Loop first boot finished."

# Success: put the LED back to normal, leave an OK line above the login prompt, and tell the viewer.
# date's default format has no backslashes, so it is safe for agetty.
led_success
write_issue "Video Loop first boot: OK ($(date 2>/dev/null || true))"
status "Done - the video should start now"
