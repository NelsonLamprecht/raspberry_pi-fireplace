#!/usr/bin/env bash
# Sets up the card on the Pi's first boot, as root. Run by videoloop-setup.service at each boot until it is done, so
# it must be safe to run again after a power cut. Baked into the image by deploy/build-image.sh next to mpv and the
# host, so nothing is installed and no network is needed.
#
#   bash /opt/videoloop/firstboot.sh [payload folder]      (default: /boot/firmware/videoloop)
#
# video.mkv in the payload folder means "setup still to do": deleting it is the last step.
#
# The imager leaves the card's own files in the payload folder on the boot partition:
#   video.mkv, appsettings.json, asound.conf, provenance.json (and no-overlay.txt when the overlay is off,
#   no-fan-self-test.txt when the boot-time fan test is off)
# This script copies them into place, enables the player, switches on the read-only overlay file system and
# restarts once (see "Read-only root" below). The player starts after that restart; without one it starts right away.
# Output goes to /var/log/videoloop-firstboot.log as well as the journal, and a diagnostics copy is left in
# the payload folder as firstboot-log.txt.
set -euo pipefail
HERE="${1:-/boot/firmware/videoloop}"

# Root is already the overlay: a power cut came after everything except the last step, so only do that one. Root is
# in RAM now, so a different video cannot be installed.
if [ "$(findmnt -n -o FSTYPE / || true)" = overlay ]; then
  if [ ! -e "$HERE/video.mkv" ]; then
    echo "Setup is already finished."
  elif [ "$(stat -c %s "$HERE/video.mkv")" = "$(stat -c %s /opt/videoloop/video.mkv || true)" ]; then
    rm -f "$HERE/video.mkv"
    sync
    echo "Setup was already done; removed the leftover $HERE/video.mkv."
  else
    echo "$HERE/video.mkv is not the installed video and was not installed: to change the video, write the card again."
  fi
  exit 0
fi

# Keep the original stdout and stderr (the journal) as fd 3 and 4, so the EXIT trap can switch back to them,
# which closes the pipe into tee, and then wait for tee to finish writing the log file before copying it.
exec 3>&1 4>&2
exec > >(tee -a /var/log/videoloop-firstboot.log) 2>&1
# $! is the process substitution's tee (bash 4.4 and newer can wait for it).
TEE_PID=$!

# ----- What the person in front of the TV sees -----
# The Pi usually has no network and nobody logs in, so progress is shown four ways:
#   1. the loading screen with a progress bar (Plymouth, theme in deploy/splash), when "splash" is on the kernel
#      command line (the imager's QuietBoot);
#   2. status lines printed straight onto the HDMI console (/dev/tty1), so they appear even over the
#      login prompt. The loading screen covers them until it quits;
#   3. the green activity LED (see led_* below);
#   4. a one-line result above the login prompt (/etc/issue.d/videoloop.issue), shown on every later boot.
# None of this may stop the setup, so every write has "|| true". "2>/dev/null" comes before "> file" on purpose:
# redirects apply left to right, so the error from a failed open is already silenced.

# Print a progress line to the log (stdout tees to it) and directly to the screen.
status() {
  echo "[Video Loop] $*"
  printf '\n[Video Loop] %s\n' "$*" 2>/dev/null > /dev/tty1 || true
}

# Tell the loading screen what to show; deploy/splash/videoloop.script lists the messages. Does nothing without
# Plymouth or when it is not running. timeout: 5 s, so a stuck Plymouth cannot hold up the setup.
splash_status() {
  command -v plymouth >/dev/null || return 0
  timeout 5 plymouth update --status="$1" >/dev/null 2>&1 || true
}

# Close the loading screen, so the text console is visible. Plymouth removes its pid file when it quits; remove it
# here too in case Plymouth crashed, because getty@tty1 (the login prompt) does not start while the file exists.
splash_quit() {
  command -v plymouth >/dev/null || return 0
  timeout 5 plymouth quit >/dev/null 2>&1 || true
  rm -f /run/plymouth/pid || true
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
  # Print only the text between [ and ].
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
  # The timer trigger creates delay_on/delay_off, so set the trigger first. 100 ms on + 100 ms off = 5 Hz.
  echo timer 2>/dev/null > "$LED/trigger" || true
  echo 100 2>/dev/null > "$LED/delay_on" || true
  echo 100 2>/dev/null > "$LED/delay_off" || true
}

# Write the result line agetty shows above the login prompt. agetty treats a backslash as the start of an
# escape (\n, \l and so on), so the text must not contain one; dates and paths here never do.
write_issue() {
  { mkdir -p /etc/issue.d && printf '%s\n\n' "$*" > /etc/issue.d/videoloop.issue; } 2>/dev/null || true
}

# EXIT trap: always leave a diagnostics file on the boot partition (often the only way to see what happened,
# with no network or password). Every command tolerates failure so the trap never hides the real error, and
# the original exit status is passed on.
write_diagnostics() {
  # Named "rc" rather than "status" so it does not read like the status() function above.
  local rc=$?

  # On failure, report on screen, LED and login prompt first, so the FAILED line also lands in the log below.
  if [ "$rc" -ne 0 ]; then
    splash_quit
    led_failure
    write_issue "Video Loop first boot: FAILED - see /boot/firmware/videoloop/firstboot-log.txt"
    status "FAILED (exit code $rc). Details: /boot/firmware/videoloop/firstboot-log.txt - read it on a PC or log in and run: sudo cat /var/log/videoloop-firstboot.log"
    # The login prompt was held back while the loading screen was up. Not when the player is running or being
    # retried: it conflicts with the prompt, so starting the prompt would stop it. --no-block: don't wait for it.
    case "$(systemctl is-active videoloop.service 2>/dev/null || true)" in
      active | activating | reloading) ;;
      *) systemctl start --no-block getty@tty1.service || true ;;
    esac
  fi

  # Flush the log before copying it: restoring fd 1/2 closes our end of the pipe, so tee sees end-of-input,
  # writes its last lines (often the error itself) and exits; wait returns once it has.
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

  # Restart from here, once the log is on the card. systemctl reboot returns at once; the sleep (at most 60 s) keeps
  # this service active until systemd stops it, or videoloop-splash-fallback could run and close the loading screen.
  if [ "$rc" -eq 0 ] && [ "$restarting" = yes ]; then
    systemctl reboot || true
    sleep 60
  fi
  exit "$rc"
}
restarting=no
trap write_diagnostics EXIT
echo "Video Loop first boot: $(date)"
led_setup
splash_status videoloop-setup
status "First boot setup started - please wait, do not power off"

# Belt and braces: keep the legacy first-boot user wizard off on later boots (headless, no keyboard).
systemctl mask userconfig.service || true

# A stock Raspberry Pi OS image has no player, and there is deliberately no online fallback: stop clearly.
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

# The imager's provenance record, copied to root before the overlay is on so it persists in the lower layer.
if [ -f "$HERE/provenance.json" ]; then
  install -m 0644 "$HERE/provenance.json" /opt/videoloop/provenance.json
  echo "Card provenance: copied to /opt/videoloop/provenance.json"
else
  echo "Card provenance: none ($HERE/provenance.json is missing; written by an older imager?)"
fi

# Tell the viewer roughly how much is being copied, since a large clip takes a while on an SD card.
# Information only: if stat fails the size is just left out.
video_bytes="$(stat -c %s "$HERE/video.mkv" 2>/dev/null || true)"
if [ -n "$video_bytes" ]; then
  status "Copying the video (about $(( video_bytes / 1024 / 1024 )) MB)..." # bytes to MiB
else
  status "Copying the video..."
fi

# How much of the copy is really on the card, in percent. dd's own count runs far ahead of the card, because writes
# first go to RAM, so subtract what the kernel still has to write (Dirty + Writeback in /proc/meminfo, in kB).
#   copied_percent <file being written> <full size in bytes>
copied_percent() {
  local written waiting_kb percent
  written="$(stat -c %s "$1" 2>/dev/null || echo 0)"
  waiting_kb="$(awk '/^(Dirty|Writeback):/ { sum += $2 } END { print sum + 0 }' /proc/meminfo 2>/dev/null || echo 0)"
  percent=$(( (written - waiting_kb * 1024) * 100 / $2 ))
  if [ "$percent" -lt 0 ]; then
    percent=0
  elif [ "$percent" -gt 100 ]; then
    percent=100
  fi
  echo "$percent"
}

# Copy the video, updating the loading screen's progress bar once a second. Returns dd's exit status.
#   copy_video <from> <to> <size in bytes, empty if unknown> <dd's status= value>
copy_video() {
  local pid percent shown=-1
  # bs=4M: large blocks for speed; conv=fsync: finish only once the data is on the card.
  dd if="$1" of="$2" bs=4M conv=fsync status="$4" &
  pid=$!
  # An unknown (or zero) size has no percentage: the loading screen then shows no bar.
  if [ "${3:-0}" -gt 0 ]; then
    while kill -0 "$pid" 2>/dev/null; do
      percent="$(copied_percent "$2" "$3")"
      # Other programs' writes also count as "still to write", so the number can drop; the bar never goes back.
      if [ "$percent" -gt "$shown" ]; then
        shown="$percent"
        splash_status "videoloop-copy:$shown"
      fi
      sleep 1
    done
  fi
  wait "$pid" || return
  if [ "${3:-0}" -gt 0 ]; then
    splash_status videoloop-copy:100
  fi
}

# The video (often ~1 GB) is slow to copy from FAT, so show dd's live byte count on the screen when possible.
# Temporary name, then rename, so a running player never sees a half-written file.
VIDEO_TMP=/opt/videoloop/video.mkv.tmp
# ":" with an append redirect just tests whether $TTY can be opened for writing.
if { : 2>/dev/null >> "$TTY"; } 2>/dev/null; then
  # Progress and dd's own messages go to the screen only, so say in the log if it failed.
  copy_video "$HERE/video.mkv" "$VIDEO_TMP" "$video_bytes" progress 2>>"$TTY" || { echo "ERROR: copying the video failed" >&2; exit 1; }
  printf '\n' 2>/dev/null >> "$TTY" || true
else
  copy_video "$HERE/video.mkv" "$VIDEO_TMP" "$video_bytes" none || { echo "ERROR: copying the video failed" >&2; exit 1; }
fi
chmod 0644 "$VIDEO_TMP"
mv -f "$VIDEO_TMP" /opt/videoloop/video.mkv

# The player's power-cut-proof event log (EventsLogPath). systemd opens these files for the unprivileged player
# (OpenFile= in videoloop.service), but OpenFile= does not create them, so create them here as root.
touch "$HERE/events.log" "$HERE/events.log.1" || echo "WARNING: could not create $HERE/events.log; the player's event log is off."

# The video player owns the screen on tty1, so switch off the login prompt there. videoloop.service is in
# the image but not enabled, so a card that never ran this setup does not start a player with no video.
systemctl disable --now getty@tty1.service || true
systemctl daemon-reload
# Enabled for the next boots, but not started yet: see "Start the player" below.
systemctl enable videoloop.service

# ----- Read-only root (overlay file system) -----
# From the next boot root is read-only with writes going to RAM: protects the card from wear and power cuts.
# The boot partition stays writable (no enable_bootro). Opt out: videoloop/no-overlay.txt.
# Must work offline: enable_overlayfs would try "apt-get install overlayroot" if it were missing, so check
# first. A failure is only a warning; the player works either way.
overlay=no
if [ -e "$HERE/no-overlay.txt" ]; then
  echo "Read-only overlay: not enabled ($HERE/no-overlay.txt is present)."
elif ! command -v raspi-config >/dev/null; then
  echo "WARNING: read-only overlay not enabled: raspi-config is not installed."
elif [ "$(dpkg-query -W -f='${db:Status-Status}' overlayroot 2>/dev/null || true)" != installed ]; then
  echo "WARNING: read-only overlay not enabled: the overlayroot package is not in this image (rebuild it with deploy/build-image.sh)."
else
  # An interrupted earlier try may have left a record saying the overlay is off, and it is only written once.
  rm -f "$HERE/boot2-status.txt"
  # Records on the next boot whether the overlay really came up (videoloop/boot2-status.txt). Enabled now,
  # while / is still writable, so the enable survives in the overlay's lower layer. Information only.
  systemctl enable videoloop-boot-status.service \
    || echo "WARNING: could not enable videoloop-boot-status.service; boot2-status.txt will not be written."
  status "Switching on the read-only overlay..."
  # The next boot can be read-only from here on, so everything done so far must be on the card first.
  sync
  # get_overlay_conf prints 0 when the overlay is configured on (raspi-config's 0 = enabled convention).
  if raspi-config nonint enable_overlayfs && [ "$(raspi-config nonint get_overlay_conf)" = 0 ]; then
    overlay=yes
    echo "Read-only overlay: enabled (overlayroot=tmpfs added to the kernel command line); it takes effect after a restart."
  else
    echo "WARNING: read-only overlay not enabled: raspi-config nonint enable_overlayfs failed."
  fi
fi

# ----- Last setup step -----
# Without video.mkv the setup never runs again, so everything before this must be on the card first. It also frees the
# boot partition for firmware and kernel updates. The small files stay as a record of this card's settings.
sync
rm -f "$HERE/video.mkv"
sync

if [ "$overlay" = yes ]; then
  # Restart once for the overlay, at the end of the EXIT trap (write_diagnostics).
  restarting=yes
  echo "Restarting when this script ends; the video starts after it."
  splash_status videoloop-restarting
fi

# ----- Start the player -----
# Only when no restart is coming: otherwise the video would play for a second or two and be cut off by the restart.
if [ "$restarting" = no ]; then
  status "Starting the video loop..."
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
fi
echo "Video Loop first boot finished."

# Success: put the LED back to normal, leave an OK line above the login prompt, and tell the viewer.
# date's default format has no backslashes, so it is safe for agetty.
led_success
if [ "$overlay" = yes ]; then
  write_issue "Video Loop first boot: OK, read-only overlay on ($(date 2>/dev/null || true))"
else
  write_issue "Video Loop first boot: OK ($(date 2>/dev/null || true))"
fi
if [ "$restarting" = yes ]; then
  status "Done - restarting once to switch on the read-only overlay, then the video starts"
else
  status "Done - the video should start now"
fi
