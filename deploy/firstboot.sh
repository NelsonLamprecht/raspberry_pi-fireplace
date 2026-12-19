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
echo "Video Loop first boot: $(date)"

# Belt and braces: keep the legacy first-boot user wizard off on later boots (headless, no keyboard).
systemctl mask userconfig.service || true

if compgen -G "$HERE/debs/*.deb" >/dev/null; then
  # Install from the bundled files only. --no-download makes apt fail loudly instead of silently trying
  # the network if anything were missing; apt still works out the right install order.
  echo "Installing bundled packages (offline)..."
  apt-get install -y --no-install-recommends --no-download "$HERE"/debs/*.deb
fi

# install.sh skips its own apt step when mpv is already there.
bash "$HERE/install.sh" "$HERE/video.mkv" "$HERE/VideoLoopHost"

# Free the boot partition: firmware and kernel updates need room there, and everything is in
# /opt/videoloop now. The small files stay so install.sh can be re-run by hand.
rm -rf "$HERE/debs" "$HERE/video.mkv" "$HERE/VideoLoopHost"
echo "Video Loop first boot finished."
