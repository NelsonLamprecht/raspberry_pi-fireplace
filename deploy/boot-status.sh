#!/usr/bin/env bash
# Run once by videoloop-boot-status.service on the boot after the first-boot setup (installed in the image as
# /opt/videoloop/boot-status.sh). Writes videoloop/boot2-status.txt on the boot partition: whether / is the
# read-only overlay, what raspi-config says about it, and whether the player is running. That file is the only
# way to confirm the overlay from a PC, because the Pi usually has no network and nobody logs in.
#
#   bash /opt/videoloop/boot-status.sh [payload folder]      (default: /boot/firmware/videoloop)
#
# Diagnostics only: nothing here may fail the boot, so every command tolerates failure and the script always
# exits 0. The record is written to a temporary name and renamed, so a power cut never leaves half a file
# (which would also count as "done" for the unit's ConditionPathExists=!).
set -uo pipefail
HERE="${1:-/boot/firmware/videoloop}"
OUT="$HERE/boot2-status.txt"

# firstboot.sh saves the boot ID of the first boot. If this runs during that same boot (it should not: the unit
# is only enabled, not started), the record would describe the first boot, before the overlay could be on, so
# write nothing and let the next boot do it.
first_boot_id="$(cat /opt/videoloop/firstboot-boot-id 2>/dev/null || true)"
this_boot_id="$(cat /proc/sys/kernel/random/boot_id 2>/dev/null || true)"
if [ -n "$first_boot_id" ] && [ "$first_boot_id" = "$this_boot_id" ]; then
  echo "Still the first boot; boot2-status.txt is written at the next boot."
  exit 0
fi

{
  echo "Video Loop: state on the boot after first boot"
  echo
  # The Pi 4 has no battery-backed clock: without network the date starts at the last saved time or even 1970,
  # so the uptime (seconds since power-on) and the boot ID are the reliable markers here.
  echo "Clock now (may be wrong offline): $(date -u '+%Y-%m-%d %H:%M:%S UTC' 2>/dev/null || true)"
  echo "Booted at (same clock):           $(uptime -s 2>/dev/null || true)"
  echo "Seconds since power-on:           $(cut -d' ' -f1 /proc/uptime 2>/dev/null || true)"
  echo "Boot ID:                          $this_boot_id"
  echo
  echo "===== findmnt / (FSTYPE overlay = read-only overlay on, ext4 = off) ====="
  findmnt / 2>&1 || true
  echo
  # raspi-config prints 0 for "on" and 1 for "off".
  echo "===== raspi-config nonint get_overlay_now (0 = on now) ====="
  raspi-config nonint get_overlay_now 2>&1 || true
  echo
  echo "===== raspi-config nonint get_overlay_conf (0 = on at the next boot) ====="
  raspi-config nonint get_overlay_conf 2>&1 || true
  echo
  echo "===== /proc/cmdline ====="
  cat /proc/cmdline 2>&1 || true
  echo
  echo "===== systemctl is-active videoloop ====="
  systemctl is-active videoloop 2>&1 || true
} > "$OUT.tmp" 2>&1 || true

mv -f "$OUT.tmp" "$OUT" 2>/dev/null || true
# The boot partition is FAT; sync so the record reaches the card even if the Pi is unplugged soon after.
sync || true
exit 0
