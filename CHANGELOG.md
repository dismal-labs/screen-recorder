# Changelog

Versions follow [semantic versioning](https://semver.org). The number comes from the git tag (`v0.3.0`).

## Unreleased

- Installers that keep ScreenRecorder up to date, each the way its system does it: `ScreenRecorder-win-Setup.exe` on Windows (per user, in *Settings → Apps*), `.deb` and `.rpm` packages on Linux (installed and updated by apt, dnf or zypper), and a `.pkg` for macOS once it has been tried on a Mac. On start, ScreenRecorder asks GitHub for a newer release and offers it; *Update and restart* checks the download's SHA-256, installs it and starts the new version. It never updates while recording, and the check can be turned off under *Output → Updates*.

- Fixed: DaVinci Resolve could show an older take in a newly imported timeline, because the files of every take had the same names. All files except `session.json` now start with the take's date and time, such as `20261221_185515_screen.mov`.

## 0.4.0

- Live transcript: speech is transcribed while recording by a Whisper model of your choice that runs on this computer, and saved as subtitles for a track in DaVinci Resolve plus a plain text script.
- Layout preview: full screen shows only the picture, optionally mirrored, for a prompter. The preview can stay open while recording.
- Finishing a recording shows a progress bar for each file. The log is hidden while recording and finishing, and opens if a track has a problem.
- The app has an icon. On Linux, `add-to-menu.sh` adds it to the applications menu.
- On Windows, the recorder window is hidden from other programs, such as screenshot tools, only while ScreenRecorder captures the screen.
- A camera that stops delivering pictures is reported while recording, with its own warning in `session.json`.
- Fixed: an encoder that couldn't keep up froze the picture for longer and longer. It now lowers the picture rate instead, and 4K60 through ffmpeg is faster.
- Fixed: cameras could record in a different mode from the one chosen, such as 1080p instead of 4K.

## 0.3.0

- Runs on Linux (X11 and Wayland) and has a macOS version (not yet tested on a Mac), next to Windows.
- New user interface, the same on every system, with an overview of the setup as its first page.
- Layout preview: the chosen screen, camera and microphone combined live in ready-made layouts.
- Cameras are placed as a circle in the corner of `timeline.otio` for DaVinci Resolve; change it under *Output*.
- The version comes from the git tag. Builds between releases show as pre-releases, such as `0.3.1-alpha.0.4`.

## 0.2.0

- ffmpeg is now optional: built-in H.264, HEVC and lossless PNG recording through Windows Media Foundation, with the timecode track kept.
- Cameras are read through Media Foundation instead of ffmpeg.
- The cursor overlay can be rendered without ffmpeg.
- The optional ffmpeg download comes from GitHub first, which is much faster.
- Fixed: Full screen, Window and Region could all be selected at once.
- The version is shown in the title bar, log and `session.json`, and by `cursor-overlay --version`.

## 0.1.0

First builds, before version numbers were introduced (these reported themselves as 1.0.0).

- Screen, window or region recording, cameras, one audio track per device, and a mouse track, all synced by timecode.
- Transparent cursor overlay video.
- DaVinci Resolve plugin that smooths the cursor across cuts.
