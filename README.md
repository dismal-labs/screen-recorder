# ScreenRecorder

A Windows recorder that captures every source as a **separate, time-aligned track** for later editing:

| Track | Source | Output file |
|---|---|---|
| Screen video | Full monitor, a **window** (e.g. a browser, even when covered) or a **region** | `screen.mov` |
| Camera video | Any number of webcams / capture cards (DirectShow) | `camera-N_<name>.mov` |
| System audio | Any number of **output devices** (WASAPI loopback), one file each | `audio-N_system_<device>.wav` |
| Mic / line in | Any number of input devices, one file each | `audio-N_input_<device>.wav` |
| Mouse | Position samples at a fixed rate + clicks / wheel (+ optional raw moves) | `mouse.csv` |
| Cursor overlay | Transparent video of the cursor and click ripples, rendered from `mouse.csv` | `cursor-overlay.mov` |
| Session | Manifest with clock, timecode and per-track stats | `session.json` |
| Timeline | All tracks stacked at the same start | `timeline.otio` |

Each video track has its own frame rate (e.g. screen at 60 fps, webcam at 30 fps; 23.976/29.97/59.94 supported).

## Requirements

* Windows 10 2004 (build 19041) or later. Windows 11 is needed to hide the yellow capture border.
* **ffmpeg**, used for encoding and cameras. If it isn't found, the app offers a one-click download on first start: it fetches the gyan.dev build from its GitHub releases (fast CDN), falling back to gyan.dev itself and BtbN's builds, verifies the published SHA-256 and installs it into `%LOCALAPPDATA%\ScreenRecorder\ffmpeg`. A copy next to `ScreenRecorder.exe`, on PATH (`winget install Gyan.FFmpeg`) or set under *Output* also works.
* To build: .NET 10 SDK (`publish.ps1`). Building also works from Linux/macOS (`EnableWindowsTargeting`).

## Using it

1. Run `ScreenRecorder.exe`.
2. **Screen video**: pick *Full screen* (monitor), *Window* (browsers are listed first) or *Region* (**Select…** to drag a rectangle, or type X/Y/W/H in physical pixels). Then choose the frame rate and encoder.
3. **Cameras**: tick one or more. Select a camera to pick its mode (the list is read from the driver), its output size, fps and encoder.
4. **Audio**: tick any output devices (system audio) and any microphones. Each becomes its own WAV.
5. **Mouse track**: choose a sample rate (default 120 Hz). Optionally log every raw move.
6. **Timecode**: *Time of day* (default), *Zero* or a *Custom* start such as `01:00:00:00`.
7. **Cursor**: choose *Not in video – separate track only* (default) or *In the video (burned in)*. Either way the mouse is also recorded separately in `mouse.csv`. Keep it out of the video if you want to restyle, smooth or zoom on the cursor in the edit.
8. Press **Start** or **Ctrl+Alt+R** from anywhere. Press again to stop. Each take goes into its own folder under the output folder.

By default the recorder window hides itself from captures.

## How sync works

Everything is locked to one master clock (QueryPerformanceCounter):

* **Session origin T0.** After all sources are armed (devices open, cameras streaming), T0 is set slightly in the future. In *Time of day* mode it's snapped to a whole wall-clock second.
* **Video.** A constant-frame-rate pacer per track emits frame *N* at exactly `T0 + N/fps`, using the newest captured image. Static screens, 144 Hz monitors, webcams that drop frames and encoder stalls can't shift the timeline. Repeated and late frames are counted in `session.json`.
* **Audio.** Each WASAPI packet carries a QPC timestamp of its first sample. An aligner keeps sample *N* at `T0 + N/samplerate`:
  * it pads or trims the start;
  * it fills gaps (loopback is silent when nothing plays; a silent keep-alive stream also prevents that);
  * it absorbs device-clock drift by inserting or dropping single samples.
* **Mouse.** Hook events and samples carry QPC timestamps, written as seconds since T0, plus the screen video's frame number and timecode.
* **Stop.** One stop instant is shared by all tracks, so **every track starts at T0 and ends at the same moment**. Lining them up at the same start in an editor is enough. Timecode works too.

### Timecode in the files

* **MOV**: QuickTime `tmcd` timecode track (`-timecode`), read by Resolve, Premiere, FCP and Avid. FFV1/MKV stores it as a `TIMECODE` tag.
* **WAV**: Broadcast WAV `bext` *TimeReference* (samples since midnight/zero) plus an **iXML** chunk with `TIMECODE_RATE`/`FLAG`. Files over 4 GB become RF64 automatically.
* With integer rates and *Start on a whole second*, every track's start timecode is exactly `HH:MM:SS:00`. Tracks at 25, 30 and 60 fps and 48 kHz audio then line up with zero sub-frame error.
* With fractional rates (29.97 etc.), labels are computed from the same real-time origin. Drop-frame labels are available.

### `mouse.csv` columns

```
time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down
```

* `event` is one of `sample | move | down | up | wheel | hwheel`.
* `screen_*` are virtual-desktop physical pixels.
* `video_*` are pixel coordinates inside the screen video. For window capture they follow the window as it moves.
* `norm_*` are 0–1 coordinates.
* `buttons_down` lists the held buttons, e.g. `left|right`.

Rows are sorted by time. To render a custom cursor or auto-zoom in the editor, record with *Cursor: Not in video*.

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
  cursor-overlay <session-folder> [--scale 1.5] [--codec prores4444|animation|png] [--no-clicks] [--preview 12.5]
  ```

  `--preview <seconds>` writes a PNG of a single frame over a checkerboard, so you can check the look quickly.

* **Codecs:**
  * ProRes 4444 + alpha (default; Resolve, Premiere, FCP and After Effects all read the alpha);
  * QuickTime Animation (lossless);
  * PNG-in-MOV (lossless and small for mostly transparent frames).

* **In Resolve:** the overlay is already in `timeline.otio` as V2, directly above the screen. If you import manually, place it above `screen.mov`. Resolve picks up the alpha automatically; if it doesn't, set the clip's *Alpha Mode* to *Straight*.

## Image quality

Quality is lost in only one place, the encoder:

* **Capture is lossless.** Frames come from the GPU as 8-bit BGRA at the monitor's native physical resolution. The app is per-monitor DPI aware, so nothing is scaled or resampled. Regions are cropped, never resized.
* **Pacing doesn't touch pixels.** Each output frame is a byte-exact copy of the newest captured frame.
* **The encoder preset decides the rest:**

| Preset | Colour | Use when |
|---|---|---|
| H.264 x264 CRF 16 (default) | 4:2:0 8-bit | General use. Small files. Fine coloured text and 1-px coloured lines get slightly soft (colour is stored at quarter resolution). |
| ProRes 422 HQ | 4:2:2 10-bit | Smooth editing, very high quality. |
| **ProRes 4444** | **4:4:4 10-bit** | **Best for text, code and UI. Full colour resolution, visually lossless, edits smoothly.** About 1 GB/min at 1080p60. |
| FFV1 (MKV) | RGB lossless | Bit-exact archival masters (some editors won't import MKV). |

Tips:

* Lower **CRF** means higher quality. Add e.g. `-crf 12` in *Args* to override the preset's value.
* Watch `lateFrames` in `session.json`. If it's above zero, the encoder couldn't keep up and frames were repeated. Timing stays correct but motion stutters; switch to a GPU encoder (NVENC/QSV/AMF) or ProRes.
* HDR desktops are captured as SDR (8-bit). For accurate colours, record with Windows HDR off.

## Cursor in DaVinci Resolve that follows your edit

The `resolve/` folder holds a Resolve plugin: a Fusion Fuse, an Edit-page generator and a sync script. It draws the cursor from `mouse.csv` live in Resolve. When you cut the screen recording, the cursor glides smoothly across each cut instead of jumping. See [resolve/README.md](resolve/README.md).

## Importing into an editor

* **DaVinci Resolve**: *File → Import → Timeline…* → `timeline.otio`. Or select the clips and use *Auto Sync Audio → Based on Timecode*.
* **Premiere Pro**: select all files → *Merge Clips* or *Synchronize* → *Timecode*.
* **Anything else**: drop all files at the same start position. They are equal length and start at the same instant.

## Encoder presets

| Preset | Notes |
|---|---|
| H.264 x264 (default) | CRF 16, 1 s GOP, no B-frames. Edit-friendly and universal. |
| H.264 / HEVC NVENC, H.264 QSV, H.264 AMF | GPU encoders. Use for 4K/60+ or to keep the CPU free. |
| ProRes 422 HQ | All-intra. Smoothest scrubbing; large files. |
| FFV1 (MKV) | Lossless RGB. |

YUV presets are encoded and tagged as BT.709 limited range, so colours match the screen. Extra ffmpeg output arguments can be added per take.

## Project layout

```
src/ScreenRecorder.Core   platform-neutral: frame rates, timecode (DF/NDF), audio aligner,
                          BWF/RF64 writer, mouse CSV, ffmpeg args, dshow parsing, manifest, OTIO
src/ScreenRecorder.Overlay  cross-platform `cursor-overlay` CLI (renders cursor-overlay.mov)
src/ScreenRecorder.App    Windows: WinForms UI, Windows.Graphics.Capture (D3D11), WASAPI (NAudio),
                          ffmpeg encoder/camera processes, low-level mouse hook, session orchestration
tests/                    xUnit tests for Core. The ffmpeg integration tests run when
                          SCREENRECORDER_FFMPEG points to ffmpeg (ffprobe alongside).
```

## Limitations and next steps

* Region capture is limited to one monitor. A region that spans monitors is clipped to the monitor it overlaps most.
* Window capture uses the window's size at start. If the window grows the video is clipped; if it shrinks the rest is black.
* Cameras go through DirectShow via ffmpeg. Media Foundation-only devices aren't listed.
* Ideas: per-application audio capture (process loopback), keyboard track, FCP7 XML export, command-line mode.
