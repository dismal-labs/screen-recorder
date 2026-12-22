# How it works

The technical details behind ScreenRecorder's recordings. For using the app, see the [README](../README.md).

## How sync works

Everything is locked to one master clock (QueryPerformanceCounter on Windows, `mach_absolute_time` on macOS, `CLOCK_MONOTONIC` on Linux):

* **Session origin T0.** After all sources are armed (devices open, cameras streaming), T0 is set slightly in the future. In *Time of day* mode it's snapped to a whole wall-clock second.
* **Video.** A constant-frame-rate pacer per track emits frame *N* at exactly `T0 + N/fps`, using the newest captured image. Static screens, 144 Hz monitors, webcams that drop frames and encoder stalls can't shift the timeline. Repeated and late frames are counted in `session.json`.
* **Audio.** Each packet carries the master-clock time of its first sample. An aligner keeps sample *N* at `T0 + N/samplerate`:
  * it pads or trims the start;
  * it fills gaps (system audio may deliver nothing while nothing plays);
  * it absorbs device-clock drift by inserting or dropping single samples.
* **Mouse.** Events and samples carry master-clock timestamps, written as seconds since T0, plus the screen video's frame number and timecode.
* **Stop.** One stop instant is shared by all tracks, so **every track starts at T0 and ends at the same moment**. Lining them up at the same start in an editor is enough. Timecode works too.

## Timecode in the files

* **MOV**: QuickTime `tmcd` timecode track, read by Resolve, Premiere, FCP and Avid. The built-in presets write it with the app's own MOV muxer (same layout as ffmpeg's `-timecode`: `tref`/`tmcd` reference, drop-frame flag, start frame as the single sample); ffmpeg presets use `-timecode`. FFV1/MKV stores it as a `TIMECODE` tag.
* **WAV**: Broadcast WAV `bext` *TimeReference* (samples since midnight/zero) plus an **iXML** chunk with `TIMECODE_RATE`/`FLAG`. Files over 4 GB become RF64 automatically.
* With integer rates and *Start on a whole second*, every track's start timecode is exactly `HH:MM:SS:00`. Tracks at 25, 30 and 60 fps and 48 kHz audio then line up with zero sub-frame error.
* With fractional rates (29.97 etc.), labels are computed from the same real-time origin. Drop-frame labels are available.

## `mouse.csv` columns

```
time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down
```

* `event` is one of `sample | move | down | up | wheel | hwheel`.
* `screen_*` are desktop coordinates: physical pixels, or points on macOS.
* `video_*` are pixel coordinates inside the screen video. For window capture they follow the window as it moves.
* `norm_*` are 0–1 coordinates.
* `buttons_down` lists the held buttons, e.g. `left|right`.

Rows are sorted by time. To render a custom cursor or auto-zoom in the editor, record with *Cursor: Not in video*.

## The MOV files

Built-in presets write `.mov` files with the app's own QuickTime muxer: `avc1`/`hvc1` (or `png `) video plus a `tmcd` timecode track, sample times exactly N/fps from the session clock, `mdat` written progressively and 64-bit offsets (`co64`) past 4 GB. YUV presets are encoded and tagged as BT.709 limited range (`colr nclc 1-1-1`), so colours match the screen. Extra ffmpeg output arguments can be added per take (ffmpeg presets only). Saved settings that use an ffmpeg preset are switched to the system's built-in default when ffmpeg isn't installed. `tools/movdump.py` prints and checks the box structure of any MOV (no dependencies).
