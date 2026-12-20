#!/usr/bin/env bash
# Runs once, as root, at the end of the Pi's first boot (cloud-init "runcmd" in user-data, written by the
# Video Loop imager). This script is part of the Video Loop image (videoloop-*.img.xz from the GitHub
# releases): deploy/build-image.sh installs it as /opt/videoloop/firstboot.sh, next to mpv, alsa-utils, the
# host program (/opt/videoloop/VideoLoopHost) and videoloop.service, so nothing is installed here and no
# network is needed. Because it travels inside the image, every card runs exactly the script recorded in the
# image's manifest (/opt/videoloop/image-manifest.txt).
#
#   bash /opt/videoloop/firstboot.sh [payload folder]      (default: /boot/firmware/videoloop)
#
# The imager leaves the card's own files in the payload folder on the boot partition:
#   video.mkv, appsettings.json, asound.conf, provenance.json (and no-overlay.txt when the overlay is off)
# This script copies them into place, switches the player on, then switches on the read-only overlay file
# system and restarts once (see "Read-only root" below).
# Output goes to /var/log/videoloop-firstboot.log as well as the boot log, and a diagnostics copy is left in
# the payload folder as firstboot-log.txt.
set -euo pipefail
HERE="${1:-/boot/firmware/videoloop}"
# Keep the original stdout and stderr (the boot log) as fd 3 and 4, so the EXIT trap can switch back to them,
# which closes the pipe into tee, and then wait for tee to finish writing the log file before copying it.
exec 3>&1 4>&2
exec > >(tee -a /var/log/videoloop-firstboot.log) 2>&1
# $! is the process substitution's tee (bash 4.4 and newer can wait for it).
TEE_PID=$!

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
# (VIDEOLOOP_TTY=/tmp/x).
TTY="${VIDEOLOOP_TTY:-/dev/tty1}"
export VIDEOLOOP_TTY="$TTY"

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

  # Flush the log before copying it: everything above went through the pipe into tee, which may not have
  # written the last lines (often the error itself) to /var/log/videoloop-firstboot.log yet. Pointing stdout
  # and stderr back at the originals closes this script's end of the pipe, tee then sees end-of-input, writes
  # what is left and exits, and wait returns once it has. "|| true": a tee that already exited is fine.
  exec 1>&3 2>&4
  wait "$TEE_PID" 2>/dev/null || true

  {
    echo "Video Loop first boot diagnostics"
    echo "Exit status: $rc"
    date || true
    echo
    echo "===== /opt/videoloop/IMAGE-VERSION ====="
    cat /opt/videoloop/IMAGE-VERSION 2>/dev/null || echo "(missing: not the Video Loop image?)"
    echo
    # The manifest's key lines only (it stops at the package list, which is long and stays in the image).
    echo "===== /opt/videoloop/image-manifest.txt (up to the package list) ====="
    sed '/^\[packages\]$/q' /opt/videoloop/image-manifest.txt 2>/dev/null || echo "(missing: image built before manifests were added)"
    echo
    echo "===== /opt/videoloop/provenance.json (how this card was written) ====="
    cat /opt/videoloop/provenance.json 2>/dev/null || echo "(missing: not copied yet, or the imager wrote none)"
    echo
    echo "===== /boot/firmware/cmdline.txt (overlayroot=tmpfs: read-only overlay from the next boot) ====="
    cat /boot/firmware/cmdline.txt 2>/dev/null || true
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

# The card must have been written with the Video Loop image, which has the player preinstalled. A stock
# Raspberry Pi OS image has none of it, and there is deliberately no online fallback: stop with a clear
# message instead (the EXIT trap shows FAILED on the screen, the LED and the login prompt).
if ! { [ -x /opt/videoloop/VideoLoopHost ] && command -v mpv >/dev/null && command -v aplay >/dev/null; }; then
  echo "This card's OS image does not have the player preinstalled. Write it with the Video Loop image (videoloop-*.img.xz from the GitHub releases)." >&2
  exit 1
fi

if [ -f /opt/videoloop/IMAGE-VERSION ]; then
  echo "Video Loop image:"
  cat /opt/videoloop/IMAGE-VERSION || true
fi

# The commit the image was built from, so the log ties this card to its exact source. Information only.
image_commit="$(grep -m1 '^commit: ' /opt/videoloop/image-manifest.txt 2>/dev/null || true)"
echo "Image manifest ${image_commit:-commit: (no /opt/videoloop/image-manifest.txt in this image)}"

# Remember which boot the setup ran in, so boot-status.sh (see "Read-only root" below) can tell the first boot
# from the next one even when the clock is wrong (the Pi 4 has no battery-backed clock).
cat /proc/sys/kernel/random/boot_id > /opt/videoloop/firstboot-boot-id 2>/dev/null || true

# Always overwrite: these settings belong to this card (the image only carries defaults).
install -m 0644 "$HERE/appsettings.json" /opt/videoloop/appsettings.json
install -m 0644 "$HERE/asound.conf" /etc/asound.conf

# The imager's record of how this card was written (imager version, image, video, settings without secrets).
# Copied onto the root file system now, before the read-only overlay is switched on, so it survives in the
# image's lower layer; the copy on the boot partition stays for reading on a PC.
if [ -f "$HERE/provenance.json" ]; then
  install -m 0644 "$HERE/provenance.json" /opt/videoloop/provenance.json
  echo "Card provenance: copied to /opt/videoloop/provenance.json"
else
  echo "Card provenance: none ($HERE/provenance.json is missing; written by an older imager?)"
fi

# Tell the viewer roughly how much is being copied, since a large clip takes a while on an SD card.
# Information only: if stat fails the size is just left out.
video_mb="$(stat -c %s "$HERE/video.mkv" 2>/dev/null || true)"
if [ -n "$video_mb" ]; then
  status "Copying the video (about $(( video_mb / 1024 / 1024 )) MB)..."
else
  status "Copying the video..."
fi

# The video is large (often close to 1 GB) and is read from the slow FAT boot partition, so show dd's live
# byte count on the Pi's screen (TTY, default /dev/tty1) if it can be opened; otherwise no progress at all.
# conv=fsync: dd only finishes once the data is really on the card. The copy goes to a temporary name and is
# then renamed, so a running player never sees a half-written file.
VIDEO_TMP=/opt/videoloop/video.mkv.tmp
if { : 2>/dev/null >> "$TTY"; } 2>/dev/null; then
  # Progress and dd's own messages go to the screen only, so say in the log if it failed.
  dd if="$HERE/video.mkv" of="$VIDEO_TMP" bs=4M conv=fsync status=progress 2>>"$TTY" || { echo "ERROR: copying the video failed" >&2; exit 1; }
  printf '\n' 2>/dev/null >> "$TTY" || true
else
  dd if="$HERE/video.mkv" of="$VIDEO_TMP" bs=4M conv=fsync status=none
fi
chmod 0644 "$VIDEO_TMP"
mv -f "$VIDEO_TMP" /opt/videoloop/video.mkv

status "Starting the video loop..."

# The player's event log on the boot partition (see EventsLogPath in appsettings.json): one line per player
# start, restart and failure, which survives power cuts even with the read-only overlay on. The player runs as
# the unprivileged videoloop user and cannot write to the FAT boot partition (it belongs to root), so systemd
# opens these two files for it (OpenFile= in videoloop.service). OpenFile= does not create files, so they are
# created here, empty, as root.
touch "$HERE/events.log" "$HERE/events.log.1" || echo "WARNING: could not create $HERE/events.log; the player's event log is off."

# The video player owns the screen on tty1, so switch off the login prompt there. videoloop.service is in
# the image but not enabled, so a card that never ran this setup does not start a player with no video.
systemctl disable --now getty@tty1.service || true
systemctl daemon-reload
systemctl enable videoloop.service
systemctl restart videoloop.service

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
# /opt/videoloop now. The small files stay as a record of this card's settings.
rm -f "$HERE/video.mkv"

# ----- Read-only root (overlay file system) -----
# With the video in place and the service enabled, switch on Raspberry Pi OS's own overlay file system:
# from the next boot the root file system is mounted read-only and every write goes to a RAM layer that is
# thrown away at power-off. That protects the SD card from wear and from corruption when the power is
# pulled. Only the root file system: the boot partition stays writable (no enable_bootro), so
# firstboot-log.txt and the settings can still be read and edited from a PC.
# Opt out: the imager writes videoloop/no-overlay.txt when ReadOnlyOverlay is false (or create it by hand
# before the first boot).
# This must work offline. "raspi-config nonint enable_overlayfs" only edits cmdline.txt (adds
# overlayroot=tmpfs) when the overlayroot package is installed, but runs "apt-get install overlayroot"
# when it is not, so check first: build-image.sh installs overlayroot and builds the initramfs with it.
# A failure here is only a warning: the player works either way.
overlay=no
if [ -e "$HERE/no-overlay.txt" ]; then
  echo "Read-only overlay: not enabled ($HERE/no-overlay.txt is present)."
elif ! command -v raspi-config >/dev/null; then
  echo "WARNING: read-only overlay not enabled: raspi-config is not installed."
elif [ "$(dpkg-query -W -f='${db:Status-Status}' overlayroot 2>/dev/null || true)" != installed ]; then
  echo "WARNING: read-only overlay not enabled: the overlayroot package is not in this image (rebuild it with deploy/build-image.sh)."
else
  # Records on the next boot whether the overlay really came up (videoloop/boot2-status.txt). Enabled now,
  # while / is still writable, so the enable survives in the overlay's lower layer. Information only.
  systemctl enable videoloop-boot-status.service \
    || echo "WARNING: could not enable videoloop-boot-status.service; boot2-status.txt will not be written."
  status "Switching on the read-only overlay..."
  if raspi-config nonint enable_overlayfs && [ "$(raspi-config nonint get_overlay_conf)" = 0 ]; then
    overlay=yes
    echo "Read-only overlay: enabled (overlayroot=tmpfs added to the kernel command line); it takes effect after a restart."
  else
    echo "WARNING: read-only overlay not enabled: raspi-config nonint enable_overlayfs failed."
  fi
fi

if [ "$overlay" = yes ]; then
  # The overlay only starts at the next boot, so restart once. Not from here: this script runs inside
  # cloud-init, and restarting before cloud-init has finished would make it run this script again on the
  # next boot. A separate transient unit waits for cloud-init to finish (at most 10 minutes), then
  # restarts. By then this script has exited and its EXIT trap has written firstboot-log.txt.
  if systemd-run --unit=videoloop-overlay-reboot --description="Video Loop: restart to switch on the read-only overlay" \
      /bin/sh -c 'timeout 600 cloud-init status --wait >/dev/null 2>&1; sync; systemctl reboot'; then
    echo "Restart scheduled for when cloud-init has finished."
  else
    echo "WARNING: could not schedule the restart; the read-only overlay starts at the next power-on."
  fi
fi
echo "Video Loop first boot finished."

# Success: put the LED back to normal, leave an OK line above the login prompt, and tell the viewer.
# date's default format has no backslashes, so it is safe for agetty.
led_success
if [ "$overlay" = yes ]; then
  write_issue "Video Loop first boot: OK, read-only overlay on ($(date 2>/dev/null || true))"
  status "Done - restarting once to switch on the read-only overlay, then the video starts"
else
  write_issue "Video Loop first boot: OK ($(date 2>/dev/null || true))"
  status "Done - the video should start now"
fi
