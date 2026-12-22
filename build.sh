#!/bin/sh
# Builds everything into dist/. Needs the .NET 10 SDK (https://dotnet.microsoft.com), works on Linux and Windows (Git Bash).
# If the SDK is not in PATH: DOTNET=/y/tools/DOTNET-10-SDK/dotnet.exe ./build.sh
set -e
cd "$(dirname "$0")"
for r in win-x64 win-x86 linux-x64; do
  for p in App Cli; do
    "${DOTNET:-dotnet}" publish src/Ch347.$p -c Release -r $r --self-contained -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist/$r
  done
done
# WCH's libraries aren't part of this project. They come with WCH's driver; when they are here, a copy is put next to the program.
copy() { for f in "$@"; do if [ -f "$f" ]; then cp "$f" "$to/"; fi; done; }
to=dist/win-x86; copy ../OEM-vendor/app/CH347DLL.DLL windows/CH341DLL.DLL
to=dist/win-x64; copy windows/CH347DLLA64.DLL windows/CH341DLLA64.DLL
to=dist/linux-x64; copy linux/60-ch347.rules
