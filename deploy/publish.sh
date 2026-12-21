#!/usr/bin/env bash
# Builds the Pi host program and gathers everything to copy to the Pi into ./artifacts/pi
# Run from the repository root:   ./deploy/publish.sh
# Needs the .NET 11 SDK. The result is self-contained, so the Pi needs no .NET install.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
OUT=artifacts/pi
rm -rf "$OUT"
dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o "$OUT"
cp deploy/install.sh deploy/videoloop.service deploy/asound.conf deploy/fan-selftest.sh deploy/videoloop-fan-selftest.service "$OUT/"
echo "Ready: $OUT  (copy it, plus video.mkv, to the Pi)"
