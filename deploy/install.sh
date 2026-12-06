#!/usr/bin/env bash
# Run ON the Raspberry Pi, as root, from the folder that contains the published
# "Fireplace" binary, e.g.:   sudo ./install.sh ./Fireplace
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
BIN="${1:-./Fireplace}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ -f "$BIN" ] || { echo "Binary not found: $BIN"; exit 1; }

apt-get update
apt-get install -y --no-install-recommends libsdl2-2.0-0 alsa-utils libdrm2 libgbm1 libegl1 libgles2

id fireplace >/dev/null 2>&1 || useradd --system --create-home --shell /usr/sbin/nologin fireplace
usermod -aG video,render,audio,input,tty fireplace

install -d /opt/fireplace
install -m 0755 "$BIN" /opt/fireplace/Fireplace
install -m 0644 "$HERE/asound.conf" /etc/asound.conf
install -m 0644 "$HERE/fireplace.service" /etc/systemd/system/fireplace.service

# The fireplace owns tty1; keep the login prompt off it.
systemctl disable --now getty@tty1.service 2>/dev/null || true
systemctl disable --now fireplace-video.service 2>/dev/null || true   # in case the video loop was installed before
systemctl daemon-reload
systemctl enable fireplace.service
systemctl restart fireplace.service
echo "Installed. It starts on every boot. Logs: journalctl -u fireplace -f"
