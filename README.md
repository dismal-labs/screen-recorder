# ScreenRecorder

A Windows recorder that captures every source as a **separate, time-aligned track** for later editing:

| Track | Source | Output file |
|---|---|---|
| Screen video | Full monitor, a **window** (e.g. a browser, even when covered) or a **region** | `screen.mov` |
| Camera video | Any number of webcams / capture cards (DirectShow) | `camera-N_<name>.mov` |
| System audio | Any number of **output devices** (WASAPI loopback), one file each | `audio-N_system_<device>.wav` |
| Mic / line in | Any number of input devices, one file each | `audio-N_input_<device>.wav` |
| Mouse | Position samples at a fixed rate + clicks / wheel (+ optional raw moves) | `mouse.csv` |
| Session | Manifest with clock, timecode and per-track stats | `session.json` |
| Timeline | All tracks stacked at the same start | `timeline.otio` |

Each video track has its own frame rate (e.g. screen at 60 fps, webcam at 30 fps; 23.976/29.97/59.94 supported).

## Requirements

* Windows 10 2004 (build 19041) or later. Windows 11 is needed to hide the yellow capture border.
* **ffmpeg** on PATH or next to `ScreenRecorder.exe` (`winget install Gyan.FFmpeg`). It's used for encoding and for cameras.
* To build: .NET 10 SDK (`publish.ps1`). Building also works from Linux/macOS (`EnableWindowsTargeting`).

## Using it

1. Run `ScreenRecorder.exe`.
2. **Screen video**: pick *Full screen* (monitor), *Window* (browsers are listed first) or *Region* (**Select…** to drag a rectangle, or type X/Y/W/H in physical pixels). Then choose the frame rate and encoder.
3. **Cameras**: tick one or more. Select a camera to pick its mode (the list is read from the driver), its output size, fps and encoder.
4. **Audio**: tick any output devices (system audio) and any microphones. Each becomes its own WAV.
5. **Mouse track**: choose a sample rate (default 120 Hz). Optionally log every raw move.
6. **Timecode**: *Time of day* (default), *Zero* or a *Custom* start such as `01:00:00:00`.
7. Press **Start** or **Ctrl+Alt+R** from anywhere. Press again to stop. Each take goes into its own folder under the output folder.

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

Rows are sorted by time. To render a custom cursor or auto-zoom in the editor, set *Draw cursor into video* off.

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
