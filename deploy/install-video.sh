#!/usr/bin/env bash
# Run ON the Raspberry Pi, as root:   sudo ./install-video.sh ./fireplace.mp4
# Installs the player, puts the video in place and makes it loop full screen at every boot.
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
VIDEO="${1:-./fireplace.mp4}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ -f "$VIDEO" ] || { echo "Video not found: $VIDEO"; exit 1; }

apt-get update
apt-get install -y --no-install-recommends mpv alsa-utils

id fireplace >/dev/null 2>&1 || useradd --system --create-home --shell /usr/sbin/nologin fireplace
usermod -aG video,render,audio,input,tty fireplace

install -d /opt/fireplace
install -m 0644 "$VIDEO" /opt/fireplace/fireplace.mp4
install -m 0644 "$HERE/asound.conf" /etc/asound.conf
install -m 0644 "$HERE/fireplace-video.service" /etc/systemd/system/fireplace-video.service

# The video player owns the screen on tty1; switch off the login prompt and the generated-fire service.
systemctl disable --now getty@tty1.service 2>/dev/null || true
systemctl disable --now fireplace.service 2>/dev/null || true
systemctl daemon-reload
systemctl enable fireplace-video.service
systemctl restart fireplace-video.service
echo "Installed. It starts on every boot. Logs: journalctl -u fireplace-video -f"
