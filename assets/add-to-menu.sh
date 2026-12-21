#!/usr/bin/env bash
# Adds ScreenRecorder, with its icon, to the applications menu of the current Linux user.
# Run it from the unzipped or published folder; run it again after moving that folder.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
[[ -x $here/ScreenRecorder ]] || { echo "ScreenRecorder isn't next to this script." >&2; exit 1; }
data=${XDG_DATA_HOME:-$HOME/.local/share}
install -Dm644 "$here/ScreenRecorder.svg" "$data/icons/hicolor/scalable/apps/ScreenRecorder.svg"
install -Dm644 "$here/ScreenRecorder.png" "$data/icons/hicolor/512x512/apps/ScreenRecorder.png"
mkdir -p "$data/applications"
# Escaped twice: for the quoted argument, then for the .desktop string it is in.
exec=$(printf %s "$here/ScreenRecorder" | sed -e 's/[\\"`$]/\\&/g' -e 's/\\/\\\\/g' -e 's/%/%%/g')
# StartupWMClass is the window's class, which ties the window to this entry and its icon.
cat > "$data/applications/ScreenRecorder.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=ScreenRecorder
Comment=Record the screen, cameras, audio and mouse as separate, time-aligned tracks
Exec="$exec"
Icon=ScreenRecorder
Categories=AudioVideo;Video;Recorder;
StartupWMClass=ScreenRecorder
DESKTOP
touch "$data/icons/hicolor" # makes desktops notice the new icon
echo "Added ScreenRecorder to the applications menu."
