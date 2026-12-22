# Development

How ScreenRecorder is built, laid out and released. For using the app, see the [README](../README.md).

## Building

.NET 10 SDK. `publish.ps1` on Windows, `./publish.sh` on macOS and Linux; both write to `artifacts/`. Everything also compiles on any of the three systems. On macOS set `CODESIGN_IDENTITY` to a signing certificate, or macOS asks for the permissions again after every build. On Linux, run `add-to-menu.sh` in the published folder to get ScreenRecorder and its icon in the applications menu.

## Project layout

```
src/ScreenRecorder.Core   platform-neutral: frame rates, timecode (DF/NDF), audio aligner,
                          BWF/RF64 writer, mouse CSV, MOV muxer (H.264/HEVC/PNG + tmcd),
                          avcC/hvcC, BGRA→NV12, PNG encoder, ffmpeg args, manifest, OTIO,
                          layout presets, compositor and live preview engine
src/ScreenRecorder.Recording  the recording engine (session, pacing, audio and mouse tracks, live transcript, ffmpeg)
                          and IPlatformBackend, the interface each OS implements
src/ScreenRecorder.Platform.Windows   Windows.Graphics.Capture, WASAPI, Media Foundation, mouse hook
src/ScreenRecorder.Platform.MacOS     ScreenCaptureKit, CoreAudio, AVFoundation, VideoToolbox
src/ScreenRecorder.Platform.Linux     X11, Wayland portal + PipeWire, PulseAudio, V4L2
src/ScreenRecorder.UI     the Avalonia interface; knows only IPlatformBackend
src/ScreenRecorder.App    the executable: picks the backend and starts the UI
src/ScreenRecorder.Overlay  `cursor-overlay` CLI (renders cursor-overlay.mov)
tools/ScreenRecorder.Smoke  `sr-smoke`: lists devices, tests encoders and records without the UI
assets/                   the app icon in every format, drawn by `dotnet run tools/icon.cs`
tests/                    xUnit tests. The ffmpeg integration tests run when
                          SCREENRECORDER_FFMPEG points to ffmpeg (ffprobe alongside), the speech recognition test when
                          SCREENRECORDER_WHISPER_MODEL and SCREENRECORDER_WHISPER_WAV are set.
```

`ScreenRecorder.App` is built for two targets: `net10.0-windows…` (Windows backend) and `net10.0` (macOS and Linux backends). To try a backend without the UI:

```
dotnet run --project tools/ScreenRecorder.Smoke -f net10.0 -- list
dotnet run --project tools/ScreenRecorder.Smoke -f net10.0 -- record --system-audio --seconds 5 --out /tmp/takes
```

On Linux, `SCREENRECORDER_BACKEND=x11` or `wayland` overrides the detection.

## Updates

The app looks for new versions in the GitHub releases of the repository set by `UpdateRepository` in `src/ScreenRecorder.App/ScreenRecorder.App.csproj` (or `-p:UpdateRepository=…`; `tools/package.py` passes `SCREENRECORDER_RELEASES_REPO` if set). The code is in `src/ScreenRecorder.App/Updates`: Velopack on Windows and macOS, the system package manager on Linux. The releases must be public; to try it against a private repository, set `SCREENRECORDER_GITHUB_TOKEN` to a token that can read it.

## Versions and releases

The version comes from the latest `v*` git tag, read at build time by [MinVer](https://github.com/adamralph/minver); no file holds it. It appears in the title bar, the log, `session.json` (`applicationVersion`, with the commit it was built from), `cursor-overlay --version` and the archive names. Commits after a tag build as pre-releases of the next patch, e.g. `0.3.1-alpha.0.4`. Building needs the git history and tags: a shallow clone or a source zip gives the wrong version.

To release:

1. Add a section to `CHANGELOG.md` and merge it to `main`. Bump the last number for fixes and the middle one for features.
2. Tag it: `git tag -a v0.3.0 -m "ScreenRecorder 0.3.0"`.
3. Run `python tools/package.py` to build the Windows zips, the Linux archive and the installers into `artifacts/release`:
   * the Windows installer and its update feed (`ScreenRecorder-win-Setup.exe`, `ScreenRecorder-<version>-full.nupkg`, `releases.win.json`, `assets.win.json`, `RELEASES`) with [Velopack](https://velopack.io), whose `vpk` tool is pinned in `dotnet-tools.json` (`dotnet tool restore`). It runs on any system;
   * the Linux `.deb` and `.rpm`, which need `dpkg-deb` and `rpmbuild` (`sudo apt install dpkg-dev rpm` on Debian or Ubuntu);
   * on a Mac only, the macOS `.pkg` files and their feeds. Set `SIGN_APP_IDENTITY`, `SIGN_INSTALL_IDENTITY` and `NOTARY_PROFILE` to sign and notarize them, or Gatekeeper won't open them.

   With a GitHub token (`gh auth login`, or `GITHUB_TOKEN`) it also fetches the previous release's package, so that Windows and macOS get a small delta update as well as the full one. `--no-installers` builds only the archives.
4. Publish: `git push origin v0.3.0`, then run the `gh release create …` command the script prints last. It uploads the archives, the installers and the update feeds. The installed apps read the feeds, so a release without them isn't offered as an update.

## The logo

`docs/logo-light.svg` and `docs/logo-dark.svg` (for GitHub's dark theme) are drawn by `python tools/logo.py <fonts>` from the app icon and the Inter Display fonts. The screenshots in `docs/screenshots` come from the UI tests: `SCREENSHOT_DIR=<folder> dotnet test tests/ScreenRecorder.UI.Tests --filter ScreenshotTests`.

## Next steps

* The built-in encoders feed system-memory NV12 frames (converted on the CPU) to the encoder; a D3D11 GPU path would lower CPU load at 4K.
* Ideas: per-application audio capture (process loopback), keyboard track, FCP7 XML export, command-line mode.
