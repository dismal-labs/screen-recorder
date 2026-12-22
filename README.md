<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/logo-dark.svg">
    <img src="docs/logo-light.svg" alt="ScreenRecorder" width="420">
  </picture>
</p>

<p align="center">
  <b>Record your screen, cameras, microphones, system audio and mouse as separate tracks that line up exactly in your editor.</b><br>
  For Windows and Linux; macOS to follow.
</p>

<p align="center">
  <a href="https://github.com/dismal-labs/screen-recorder/releases/latest"><b>Download the latest version</b></a>
  &nbsp;·&nbsp; <a href="#installing-and-updating">Installing</a>
  &nbsp;·&nbsp; <a href="#using-it">Using it</a>
  &nbsp;·&nbsp; <a href="#importing-into-an-editor">Editing the result</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/overview-dark.png">
    <img src="docs/screenshots/overview-light.png" alt="ScreenRecorder's overview of the next recording: screen, camera, two audio devices, transcript, mouse, timecode and output folder" width="720">
  </picture>
</p>

## Why ScreenRecorder

Most screen recorders hand you one flattened video. ScreenRecorder keeps every source as its own file, all started on the same clock and stamped with the same timecode, so you can cut, reframe, rebalance and restyle each one later:

* **Every source on its own track**: the screen (a monitor, a window or a region), any number of cameras, every microphone and system audio device, and the mouse.
* **Frame-accurate sync**: all tracks start at the same instant and end at the same instant, with timecode your editor understands.
* **Ready for DaVinci Resolve**: a timeline file puts everything in place, with cameras as circles in the corner; Premiere and others sync by timecode.
* **A cursor you can edit**: keep the pointer out of the video and add it back as a transparent overlay, or restyle and smooth it in Resolve.
* **Live transcript**: speech is turned into subtitles while you record, entirely on your computer.
* **Layout preview**: see screen, camera and voice combined in ready-made layouts before you press record, also full screen on a prompter.
* **No extra software needed** on Windows: H.264, HEVC and lossless recording are built in. ffmpeg is optional for ProRes and more.

## What you get

Each take is a folder with one file per source, all **time-aligned** for editing:

| Track | Source | Output file |
|---|---|---|
| Screen video | Full monitor, a **window** (e.g. a browser, even when covered) or a **region** | `<take>_screen.mov` |
| Camera video | Any number of webcams / capture cards | `<take>_camera-N_<name>.mov` |
| System audio | Any number of **output devices**, one file each (on macOS: the mix of everything playing) | `<take>_audio-N_system_<device>.wav` |
| Mic / line in | Any number of input devices, one file each | `<take>_audio-N_input_<device>.wav` |
| Transcript (optional) | What is said, transcribed on this computer while recording | `<take>_transcript_audio-N.srt`, `…_timecode.srt`, `<take>_transcript.txt` |
| Mouse | Position samples at a fixed rate + clicks / wheel (+ optional raw moves) | `<take>_mouse.csv` |
| Cursor overlay | Transparent video of the cursor and click ripples, rendered from `mouse.csv` | `<take>_cursor-overlay.mov` |
| Session | Manifest with clock, timecode and per-track stats | `session.json` |
| Timeline | All tracks stacked at the same start, cameras as circles in the corner (for Resolve) | `<take>_timeline.otio` |

`<take>` is when the recording was started, such as `20261221_185515`. It makes the names unique, because DaVinci Resolve treats files with the same name and start timecode as the same media, even in different folders. The rest of this page leaves it out. Takes from 0.4.0 and older have no such prefix: import each of them into its own Resolve project.

Each video track has its own frame rate (e.g. screen at 60 fps, webcam at 30 fps; 23.976/29.97/59.94 supported).

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/recording-dark.png">
    <img src="docs/screenshots/recording-light.png" alt="ScreenRecorder while recording: elapsed time, timecode, the latest transcribed words and a frame count for each track" width="720">
  </picture>
</p>

## Installing and updating

Download the newest version from the [releases page](https://github.com/dismal-labs/screen-recorder/releases/latest). Each system installs and updates ScreenRecorder the way it does other software:

| | Install | Updates |
|---|---|---|
| Windows | `ScreenRecorder-win-Setup.exe`: installs for your user only (no administrator needed), adds Start menu and desktop shortcuts, and appears in *Settings → Apps* to uninstall | ScreenRecorder offers the new version; *Update and restart* downloads it, checks it and restarts into it |
| macOS | `ScreenRecorder-osx-arm64-Setup.pkg` (Apple silicon) or `-osx-x64-` (Intel) installs `ScreenRecorder.app` in *Applications*. **Not released yet**: the macOS version hasn't been tried on a Mac | the same: the app is replaced in place and restarts |
| Linux | `.deb` (Debian, Ubuntu: `sudo apt install ./screenrecorder_…_amd64.deb`) or `.rpm` (Fedora: `sudo dnf install ./screenrecorder-….rpm`). It installs to `/opt/screenrecorder`, with a menu entry and the `screenrecorder` command, and pulls in ffmpeg and the libraries it needs | ScreenRecorder offers the new version; *Update and restart* downloads the package and installs it with apt, dnf or zypper. Your desktop asks for your password, as for any system update |

* When ScreenRecorder starts it asks GitHub for the newest release (turn it off under *Output → Updates*). Nothing is downloaded or installed until you choose *Update and restart*, and never while recording.
* Every download is checked before it's installed: on Windows and macOS against the SHA-256 in the release's update feed, on Linux against the SHA-256 GitHub publishes for the package.
* The zip and tar.gz downloads, and builds of your own, don't update themselves: they say when there's a new version and link to it.

## Requirements

| | Windows | macOS | Linux |
|---|---|---|---|
| Version | 10 2004 (build 19041) or later; 11 to hide the yellow capture border | 14 or later | X11, or Wayland with PipeWire and an xdg-desktop-portal backend |
| Screen | Windows.Graphics.Capture | ScreenCaptureKit | XShm / XComposite, or the desktop portal |
| Audio | WASAPI | CoreAudio; system audio through ScreenCaptureKit | PulseAudio or PipeWire |
| Cameras | Media Foundation | AVFoundation | V4L2, read through **ffmpeg** |
| Built-in H.264/HEVC | Media Foundation | VideoToolbox | none: use an ffmpeg preset, or PNG |
| Mouse | position, buttons, wheel | the same; the wheel needs the *Input Monitoring* permission | X11: the same. Wayland: see below |
| Hotkey | Ctrl+Alt+R | Control+Option+R | Ctrl+Alt+R on X11, none on Wayland |

**The macOS version has not been run on a Mac yet**, so there is no macOS download.

* **ffmpeg is optional** on Windows and macOS. It only adds the ffmpeg presets (x264, GPU encoders, ProRes, FFV1) and the ProRes/Animation overlay codecs. On Linux, install it: without it there are no cameras and only PNG video.
* *Output → Download ffmpeg* fetches a build for Windows or Linux, verifies the published SHA-256 and installs it for this app only. On macOS use `brew install ffmpeg`. A copy next to the app, on PATH or set under *Output* also works. Without ffmpeg those presets are shown as *[needs ffmpeg]*.
* **Windows** N/KN editions need the *Media Feature Pack*.
* **macOS** asks for the Screen & System Audio Recording, Microphone and Camera permissions the first time. Restart the app after allowing screen recording.
* **Wayland** doesn't let apps choose a screen or window themselves:
  * the desktop shows its own dialog each time a recording starts, and regions aren't available;
  * pointer positions come from the desktop's portal (GNOME and KDE provide them, wlroots desktops may not);
  * clicks and wheel are only recorded if your user may read `/dev/input` (`sudo usermod -aG input $USER`, then log in again). That lets every program you run read your keyboard too, so decide whether you want it.

## Using it

1. Run ScreenRecorder. It opens on an overview of the current setup, which links to each settings page and lists anything that would stop a recording.
2. **Screen video**: pick *Full screen* (monitor), *Window* (browsers are listed first) or *Region* (**Select…** to drag a rectangle, or type X/Y/W/H in physical pixels; in points on macOS). Then choose the frame rate and encoder.
3. **Cameras**: tick one or more. Select a camera to pick its mode (size, fps and pixel format as reported by the driver; *Auto* picks the best one for the output size/fps), its output size, fps and encoder. If the delivered size differs from the output size the image is scaled to fit (letterboxed).
4. **Audio**: tick any output devices (system audio) and any microphones. Each becomes its own WAV.
5. **Transcript** (off by default): turn it on, pick a speech model and download it once. See [Transcript](#transcript).
6. **Mouse track**: choose a sample rate (default 120 Hz). Optionally log every raw move.
7. **Timecode**: *Time of day* (default), *Zero* or a *Custom* start such as `01:00:00:00`.
8. **Cursor**: choose *Not in video – separate track only* (default) or *In the video (burned in)*. Either way the mouse is also recorded separately in `mouse.csv`. Keep it out of the video if you want to restyle, smooth or zoom on the cursor in the edit.
9. Press **Start** or **Ctrl+Alt+R** (Control+Option+R on macOS) from anywhere. Press again to stop. Each take goes into its own folder under the output folder.

By default the recorder window is left out of its own recordings and layout previews on Windows and macOS. On Windows, other programs such as screenshot tools can't see it during that time either, but they can whenever ScreenRecorder isn't capturing the screen. Linux can't do that, so minimise it or record a window.

## Transcript

With *Transcript → Transcribe while recording* on, speech is written down while you record. It runs entirely on your computer with a [Whisper](https://github.com/ggml-org/whisper.cpp) model; no audio is sent anywhere. The newest words are shown while recording, a few seconds behind.

| Model | Download | Use when |
|---|---|---|
| Tiny | 31 MB | Slow computers. Expect mistakes. |
| Base | 57 MB | Modest computers. |
| **Small** (default) | 181 MB | Good accuracy at a speed most computers keep up with. |
| Medium | 514 MB | Accurate but slow: a fast processor or a graphics card. |
| Large v3 Turbo | 547 MB | The most accurate. Needs a graphics card to keep up. |

* Tiny, Base and Small also come as *English only*, which is better at English. *Your own model file* takes any Whisper model converted for whisper.cpp.
* Models are downloaded from Hugging Face, checked against a known SHA-256 and kept in the app's data folder (`ScreenRecorder/models`; on Windows under `%LOCALAPPDATA%`).
* Choose the language if you can: detecting it takes extra time and can go wrong.
* **Listen to** picks microphones (default), system audio or everything. Each device gets its own subtitle files.
* **Use the graphics card** works through Vulkan on Windows and Linux. It's off by default, because a faulty graphics driver could end the recording with it.
* If the model can't keep up, the text falls behind but the recording isn't affected. After you stop, the video and audio are saved first and then the transcript is finished; *Skip the rest of the transcript* keeps what's there.
* Linux needs `libgomp` (package `libgomp1` or `libgomp`), which most desktops have.

Files, per transcribed device:

* `transcript_audio-N.srt`: times count from the start of the recording. Written caption by caption, so it survives a crash.
* `transcript_audio-N_timecode.srt`: the same captions with the timeline's timecode.
* `transcript.txt`: the whole script as text with timecodes, with device names if there are several.

To get it onto the timeline, see [Importing into an editor](#importing-into-an-editor).

## Layout preview

**Preview layouts…** (next to Start) opens a live viewer that combines the chosen screen, webcam and microphone in ready-made layouts, so you can decide on the look before you record:

![The seven layouts](docs/layouts.png)

* The selected layout is shown large, and all of them run as live tiles below. Click a tile, use ←/→ or press 1–7. Esc closes. The last layout is remembered.
* **On a prompter:** drag the viewer to the prompter's monitor and press **Full screen** (or F11, or double-click the picture). Only the picture is shown, without tiles, controls or mouse pointer; ←/→ and 1–7 still switch layouts, and Esc or F11 goes back. If the prompter's glass shows it reversed, tick **Mirror** (or press M). That flips only the large picture in the viewer and is remembered.
* It uses what is ticked in the main window: the first ticked camera (with several, pick one in the viewer) and all ticked microphones. Press the button again after changing something. Missing sources are drawn as placeholders.
* The voice meter covers -50 to 0 dBFS: green for normal speech, amber above -12 dBFS, red above -2 dBFS.
* It's only a preview. Recordings are still separate, full-size tracks.
* **While recording** the viewer stays open, or can be opened, and shows the pictures and voice level being recorded. It holds its last picture while a recording starts and finishes. The recording comes first, so the preview may skip frames on a busy computer. The mouse pointer is only visible in it if it's burned into the video.
* On Windows and macOS the viewer is hidden from screen capture. On Linux that isn't possible: when previewing or recording a whole monitor, put the viewer on another one.
* On Wayland the desktop asks what to share when the preview opens, again when you record, and once more after the recording if the viewer is still open.

## Importing into an editor

* **DaVinci Resolve**: *File → Import → Timeline…* → `timeline.otio`. Or select the clips and use *Auto Sync Audio → Based on Timecode*.
  * **Webcam as a circle.** By default the imported timeline already shows each camera as a circle in the bottom-right corner, over the screen (more cameras line up to its left). Change it under *Output → Cameras in the timeline*. `camera-N_*.mov` itself stays full size and uncropped.
  * The circle is a track matte: `camera-N_circle-matte.png` (*Composite Mode: Alpha*) directly below the camera (*Foreground*). Keep those two tracks next to each other, and cut them together. To move or resize the circle, select both clips and change Zoom/Position in the Inspector.
  * The corner is worked out for a 16:9 timeline. For another shape set `cameraOverlay.timelineWidth`/`timelineHeight` in the settings file before recording.
  * Other editors ignore the placement: the matte would show as a white circle, so pick *Full frame* for them.
  * **Transcript as a subtitle track.** Resolve has no known way to read subtitles from `timeline.otio`, so add them after importing it, before you start cutting. Either:
    * run *Workspace → Scripts → Edit → ScreenRecorder Add Transcript* (installed by `resolve/install.ps1`). **It hasn't been tried in Resolve itself yet**; it checks where the captions landed and removes them again if that's wrong; or
    * import `transcript_audio-N_timecode.srt` into the Media Pool, right-click it and choose *Insert Selected Subtitles to Timeline Using Timecode*.
* **Premiere Pro**: select all files → *Merge Clips* or *Synchronize* → *Timecode*.
* **Anything else**: drop all files at the same start position. They are equal length and start at the same instant.

## Cursor overlay (transparent cursor video)

Resolve and other editors can't read `mouse.csv` directly, so the recorder renders it into a video with an alpha channel. `cursor-overlay.mov` has the **same size, frame rate, frame count and start timecode as `screen.mov`**, so you just put it on the track above the screen recording.

The overlay shows:

* an anti-aliased arrow at the recorded position, interpolated between samples so motion is smooth;
* an expanding ripple for each click (amber for left, blue for right);
* a soft disc while a button is held, which marks drags.

By default the cursor size follows the captured monitor's display scaling, so it matches the real cursor. Record with *Cursor: Not in video*, so the screen video has no cursor and you can restyle, hide or zoom it independently.

* **In the app:** the overlay is rendered automatically after each take (Mouse → *Render transparent cursor video*). Use **Render cursor overlay for a session…** for older takes.
* **Command line (Windows/macOS/Linux):**

  ```
  cursor-overlay <session-folder> [--scale 1.5] [--codec png-builtin|prores4444|animation|png] [--no-clicks] [--preview 12.5]
  ```

  `--preview <seconds>` writes a PNG of a single frame over a checkerboard, so you can check the look quickly.

* **Codecs:**
  * **PNG-in-MOV + alpha, built in** (default without ffmpeg; `--codec png-builtin`): lossless, small for mostly transparent frames, written by the app's own MOV muxer with the timecode track. No ffmpeg needed;
  * ProRes 4444 + alpha (needs ffmpeg; the CLI's default when ffmpeg is found);
  * QuickTime Animation (lossless, needs ffmpeg);
  * PNG-in-MOV via ffmpeg.

  If an ffmpeg codec is selected but ffmpeg isn't installed, the built-in PNG-in-MOV is used.

* **In Resolve:** the overlay is already in `timeline.otio` as V2, directly above the screen. If you import manually, place it above `screen.mov`. Resolve picks up the alpha automatically; if it doesn't, set the clip's *Alpha Mode* to *Straight*.

## Cursor in DaVinci Resolve that follows your edit

The `resolve/` folder holds a Resolve plugin: a Fusion Fuse, an Edit-page generator and a sync script. It draws the cursor from `mouse.csv` live in Resolve. When you cut the screen recording, the cursor glides smoothly across each cut instead of jumping. See [resolve/README.md](resolve/README.md).

## Image quality

Quality is lost in only one place, the encoder:

* **Capture is lossless.** Frames come from the GPU as 8-bit BGRA at the monitor's native physical resolution. Nothing is scaled or resampled. Regions are cropped, never resized.
* **Pacing doesn't touch pixels.** Each output frame is a byte-exact copy of the newest captured frame.
* **The encoder preset decides the rest:**

| Preset | Colour | Use when |
|---|---|---|
| H.264 built-in (default on Windows and macOS) | 4:2:0 8-bit | General use, no ffmpeg needed. GPU encoder when available. Fine coloured text and 1-px coloured lines get slightly soft (colour is stored at quarter resolution). |
| PNG lossless built-in | RGB 8-bit lossless | Bit-exact without ffmpeg. Large files and CPU heavy at 4K/60. |
| H.264 x264 CRF 16 (ffmpeg) | 4:2:0 8-bit | Like the built-in H.264, best quality per bit. |
| ProRes 422 HQ | 4:2:2 10-bit | Smooth editing, very high quality. |
| **ProRes 4444** | **4:4:4 10-bit** | **Best for text, code and UI. Full colour resolution, visually lossless, edits smoothly.** About 1 GB/min at 1080p60. |
| FFV1 (MKV) | RGB lossless | Bit-exact archival masters (some editors won't import MKV). |

Tips:

* Lower **CRF** means higher quality. Add e.g. `-crf 12` in *Args* to override the preset's value.
* Watch `lateFrames` in `session.json`. If it's above zero, the encoder couldn't keep up and frames were repeated. Timing stays correct but motion stutters; switch to a GPU encoder (built-in H.264 uses the GPU when it can; `encoderName` in `session.json` shows which encoder actually ran) or ProRes.
* HDR desktops are captured as SDR (8-bit). For accurate colours, record with Windows HDR off.

## Encoder presets

| Preset | Needs | Notes |
|---|---|---|
| **H.264 – built-in** (default on Windows) | Windows | Media Foundation encoder: the GPU's (NVIDIA/Intel/AMD) when available, otherwise Microsoft's software encoder. High profile, quality-based VBR (or high-bitrate VBR), 1 s GOP, no B-frames. |
| H.264 – built-in software | Windows | Always Microsoft's software encoder (if a GPU encoder misbehaves). |
| HEVC – built-in | Windows, GPU HEVC encoder | Smaller files at the same quality. Fails at Start if the PC has no HEVC encoder. |
| H.264 / HEVC – built-in | macOS | VideoToolbox, in hardware where the Mac has it. H.264 is the default on macOS. |
| PNG lossless RGB – built-in | – | PNG-in-MOV, bit-exact. Large, CPU heavy. |
| H.264 x264 (default on Linux) | ffmpeg | CRF 16, 1 s GOP, no B-frames. |
| H.264 / HEVC NVENC, H.264 QSV, H.264 AMF | ffmpeg | GPU encoders via ffmpeg. |
| ProRes 422 HQ / ProRes 4444 | ffmpeg | All-intra. Smoothest scrubbing; large files. 4444 is best for text/UI. |
| FFV1 (MKV) | ffmpeg | Lossless RGB. |

## Privacy

* Recordings stay on your computer. Nothing is uploaded.
* The transcript is made on your computer; no audio is sent anywhere.
* ScreenRecorder connects to the internet only to look for a new version on GitHub when it starts (you can turn that off under *Output → Updates*), and to download ffmpeg, speech models or updates when you ask it to.

## Limitations

* Region capture is limited to one monitor. A region that spans monitors is clipped to the monitor it overlaps most.
* Window capture uses the window's size at start. If the window grows the video is clipped; if it shrinks the rest is black.
* Settings saved by older versions are matched to devices by name.

## More

* [How it works](docs/how-it-works.md): how the tracks are kept in sync, the timecode in each file and the columns of `mouse.csv`.
* [What changed in each version](CHANGELOG.md).
* ScreenRecorder is made by Dismal Labs. The source is published for reference; issues and contributions aren't open. © Dismal Labs, all rights reserved.
