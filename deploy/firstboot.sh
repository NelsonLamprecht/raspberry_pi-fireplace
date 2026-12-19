#!/usr/bin/env bash
# Runs once, as root, at the end of the Pi's first boot (cloud-init "runcmd" in user-data, written by the
# Video Loop imager). The imager left everything in /boot/firmware/videoloop:
#   debs/            mpv and every package it needs, so no network is required (optional)
#   install.sh       the normal installer, also usable by hand
#   VideoLoopHost, video.mkv, appsettings.json, asound.conf, videoloop.service
# Output goes to /var/log/videoloop-firstboot.log as well as the boot log.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec > >(tee -a /var/log/videoloop-firstboot.log) 2>&1

# Always leave a diagnostics file on the boot partition, whether this script succeeds or fails. The Pi may
# have no network and the account may have no password, so putting the card in a PC is often the only way
# to see what happened. Every command tolerates failure so the trap itself can never hide the real error,
# and the original exit status is passed on unchanged.
write_diagnostics() {
  local status=$?
  {
    echo "Video Loop first boot diagnostics"
    echo "Exit status: $status"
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
  exit "$status"
}
trap write_diagnostics EXIT
echo "Video Loop first boot: $(date)"

# Belt and braces: keep the legacy first-boot user wizard off on later boots (headless, no keyboard).
systemctl mask userconfig.service || true

if compgen -G "$HERE/debs/*.deb" >/dev/null; then
  # Install from the bundled files only. --no-download makes apt fail loudly instead of silently trying
  # the network if anything were missing; apt still works out the right install order.
  echo "Installing bundled packages (offline)..."
  if ! apt-get install -y --no-install-recommends --no-download "$HERE"/debs/*.deb; then
    # A bundled package was missing or would not install. Try once more from the network, in case the
    # Pi has one; otherwise stop here so the log says exactly why the player is not there.
    # First list what apt would still have to download (one "'URL' file size hash" line each), so the log
    # shows which packages the bundle was missing. It needs no network; "|| true" because it is only a report.
    echo "The bundled packages did not install offline. Packages apt would still need to download:"
    apt-get install --print-uris -qq --no-install-recommends "$HERE"/debs/*.deb || true
    echo "Trying once more online..."
    if ! { apt-get update && apt-get install -y --no-install-recommends mpv alsa-utils; }; then
      echo "ERROR: the bundled packages did not install and there is no network to download them." >&2
      exit 1
    fi
  fi
fi

# install.sh skips its own apt step when mpv is already there.
bash "$HERE/install.sh" "$HERE/video.mkv" "$HERE/VideoLoopHost"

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
