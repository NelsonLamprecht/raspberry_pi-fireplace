# Builds the Pi host program and gathers everything to copy to the Pi into .\artifacts\pi
# Run from anywhere:   .\deploy\publish.ps1
# Needs the .NET 11 SDK. The result is self-contained, so the Pi needs no .NET install.
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
$out = 'artifacts/pi'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish src/VideoLoop.Host -c Release -r linux-arm64 -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
Copy-Item deploy/install.sh, deploy/videoloop.service, deploy/asound.conf, deploy/fan-selftest.sh, deploy/videoloop-fan-selftest.service $out
Write-Host "Ready: $out  (copy it, plus video.mkv, to the Pi)"
