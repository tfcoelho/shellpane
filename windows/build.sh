#!/bin/sh
# Cross-builds dist/Shellpane-windows-x64.zip from Linux or macOS (the helper as a trimmed single file:
# Native AOT for Windows can only be built on Windows, see build.ps1).
set -eu
cd "$(dirname "$0")"
export AVALONIA_TELEMETRY_OPTOUT=1
rm -rf dist
dotnet publish src/Shellpane.App -c Release -r win-x64 -o dist/Shellpane
dotnet publish src/Shellpane.Askpass -c Release -r win-x64 -o dist/askpass \
  -p:PublishAot=false -p:SelfContained=true -p:PublishSingleFile=true -p:PublishTrimmed=true
cp dist/askpass/shellpane-askpass.exe dist/Shellpane/
rm -f dist/Shellpane/*.pdb
cp README.md dist/Shellpane/README.md
cp ../LICENSE dist/Shellpane/LICENSE.txt
(cd dist/Shellpane && zip -qr ../Shellpane-windows-x64.zip .)
echo "Built dist/Shellpane-windows-x64.zip"
