#!/usr/bin/env bash
# Build a self-contained single-file binary for the Raspberry Pi 4 (64-bit OS).
# Run on any machine with the .NET 11 SDK (Windows/macOS/Linux, x64 or arm64).
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-linux-arm64}"
dotnet publish src/Fireplace/Fireplace.csproj -c Release -r "$RID" -o "out/$RID" ${FIREPLACE_TFM:+-p:FireplaceTfm=$FIREPLACE_TFM}
cp deploy/install.sh deploy/fireplace.service deploy/asound.conf "out/$RID/"
echo "Done: out/$RID  (copy this folder to the Pi, then: sudo ./install.sh ./Fireplace)"
