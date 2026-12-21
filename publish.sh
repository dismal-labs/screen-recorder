#!/usr/bin/env bash
# Builds a self-contained ScreenRecorder for macOS or Linux into artifacts/<rid>.
# Usage: ./publish.sh [osx-arm64|osx-x64|linux-x64|linux-arm64]   (default: this machine)
# On Windows use publish.ps1.
set -euo pipefail
cd "$(dirname "$0")"
case "$(uname -m)" in arm64|aarch64) arch=arm64 ;; *) arch=x64 ;; esac
case "$(uname -s)" in Darwin) os=osx ;; *) os=linux ;; esac
rid=${1:-$os-$arch}
out=artifacts/$rid
rm -rf "$out"; mkdir -p "$out"

publish() { dotnet publish "src/$1" -c Release -f net10.0 -r "$rid" --self-contained true -p:PublishSingleFile=true -p:DebugType=none --nologo -o "$2"; }

if [[ $rid != osx-* ]]; then
  publish ScreenRecorder.App "$out"
  publish ScreenRecorder.Overlay "$out"
  cp assets/ScreenRecorder.svg assets/ScreenRecorder.png assets/add-to-menu.sh "$out"
  echo "Built $out/ScreenRecorder (run $out/add-to-menu.sh to add it to the applications menu)"
  exit
fi

app=$out/ScreenRecorder.app
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
publish ScreenRecorder.App "$app/Contents/MacOS"
cp assets/ScreenRecorder.icns "$app/Contents/Resources/"
publish ScreenRecorder.Overlay "$out"
# From the git tag. Bundle versions are numbers only, so drop a pre-release suffix.
version=$(dotnet msbuild src/ScreenRecorder.Core -t:MinVer -getProperty:MinVerVersion)
version=${version%%-*}
# macOS ends apps that use a microphone or camera without saying why here.
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>com.dismal-labs.screenrecorder</string>
  <key>CFBundleName</key><string>ScreenRecorder</string>
  <key>CFBundleExecutable</key><string>ScreenRecorder</string>
  <key>CFBundleIconFile</key><string>ScreenRecorder</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSMicrophoneUsageDescription</key><string>Records the microphones you choose.</string>
  <key>NSCameraUsageDescription</key><string>Records the cameras you choose.</string>
</dict>
</plist>
PLIST
if command -v codesign >/dev/null; then
  # "-" signs for this Mac only, and macOS asks for the permissions again after every build.
  # Set CODESIGN_IDENTITY to a certificate to keep them.
  codesign --force --deep --sign "${CODESIGN_IDENTITY:--}" "$app"
else
  echo "Not signed: run 'codesign --force --deep --sign - $app' on the Mac before opening it."
fi
echo "Built $app"
