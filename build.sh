#!/usr/bin/env bash
# Сборка EZLITECAM и установщика. Требуется: .NET 8 SDK (с WindowsDesktop), NSIS (makensis), unzip.
# FFmpeg: положите ffmpeg-*-win64-gpl.zip в third_party/ или скрипт скачает свежую сборку BtbN.
set -euo pipefail
cd "$(dirname "$0")"
VERSION="${VERSION:-2.3.0}"
rm -rf dist && mkdir -p dist/app third_party

dotnet publish src/EZLITECAM/EZLITECAM.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishReadyToRun=false -p:DebugType=none -p:Version="$VERSION" -o dist/app

FFZIP=$(ls third_party/ffmpeg-*-win64-gpl*.zip 2>/dev/null | head -1 || true)
if [ -z "$FFZIP" ]; then
  FFZIP=third_party/ffmpeg-master-latest-win64-gpl.zip
  curl -fsSL -o "$FFZIP" https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip
fi
rm -rf third_party/ff && mkdir -p third_party/ff
unzip -q -o "$FFZIP" '*/bin/ffmpeg.exe' '*/LICENSE.txt' -d third_party/ff
cp third_party/ff/*/bin/ffmpeg.exe dist/app/
cp third_party/ff/*/LICENSE.txt dist/app/LICENSE-ffmpeg.txt
cp installer/license.txt dist/app/license.txt

makensis -V2 -DVERSION="$VERSION" installer/ezlitecam.nsi
ls -la dist/*.exe
