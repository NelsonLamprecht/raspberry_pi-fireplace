#!/usr/bin/env bash
# Run ON the Raspberry Pi, as root:   sudo ./install.sh ./video.mkv ./VideoLoopHost
# Installs the player, puts the video and the .NET host in place and makes it loop full screen at every boot.
# Optional files next to this script: appsettings.json (installed only if /opt/videoloop has none yet,
# so your edits survive a reinstall).
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
VIDEO="${1:-./video.mkv}"
HOST="${2:-./VideoLoopHost}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ -f "$VIDEO" ] || { echo "Video not found: $VIDEO"; exit 1; }
[ -f "$HOST" ] || { echo "Host program not found: $HOST (build it with deploy/publish.sh or publish.ps1)"; exit 1; }

# Skip apt when the player is already installed (for example from the packages the imager bundles for an
# offline first boot), so this also works with no network.
if ! command -v mpv >/dev/null || ! command -v aplay >/dev/null; then
  apt-get update
  apt-get install -y --no-install-recommends mpv alsa-utils
fi

id videoloop >/dev/null 2>&1 || useradd --system --create-home --shell /usr/sbin/nologin videoloop
usermod -aG video,render,audio,input,tty videoloop

install -d /opt/videoloop
install -m 0644 "$VIDEO" /opt/videoloop/video.mkv
install -m 0755 "$HOST" /opt/videoloop/VideoLoopHost
if [ ! -f /opt/videoloop/appsettings.json ] && [ -f "$HERE/appsettings.json" ]; then
  install -m 0644 "$HERE/appsettings.json" /opt/videoloop/appsettings.json
fi
install -m 0644 "$HERE/asound.conf" /etc/asound.conf
install -m 0644 "$HERE/videoloop.service" /etc/systemd/system/videoloop.service

# The video player owns the screen on tty1, so switch off the login prompt there.
systemctl disable --now getty@tty1.service 2>/dev/null || true
systemctl daemon-reload
systemctl enable videoloop.service
systemctl restart videoloop.service
echo "Installed. It starts on every boot. Logs: journalctl -u videoloop -f"
