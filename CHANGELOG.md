# Changelog

Versions follow [semantic versioning](https://semver.org). The number is set in `Directory.Build.props`.

## Unreleased

- Runs on Linux (X11 and Wayland) and has a macOS version (not yet tested on a Mac), next to Windows.
- New user interface, the same on every system, with an overview of the setup as its first page.
- Live transcript: speech is transcribed while recording by a Whisper model of your choice that runs on this computer, and saved as subtitles for a track in DaVinci Resolve plus a plain text script.
- Layout preview: the chosen screen, camera and microphone combined live in ready-made layouts. Full screen shows only the picture, optionally mirrored, for a prompter. It can stay open while recording.
- Cameras are placed as a circle in the corner of `timeline.otio` for DaVinci Resolve; change it under *Output*.
- The app has an icon. On Linux, `add-to-menu.sh` adds it to the applications menu.
- Finishing a recording shows a progress bar for each file. The log is hidden while recording and finishing, and opens if a track has a problem.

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
