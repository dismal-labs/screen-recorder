# Cursor Overlay for DaVinci Resolve

Draws the recorded mouse cursor **inside Resolve**, following your edit. Where a cut jumps from one part of the recording to another, the cursor **glides** to its new position instead of teleporting. Arrow size, click ripples, smoothing length and style are live Inspector controls.

| File | What it is | Installs to (`%APPDATA%\Blackmagic Design\DaVinci Resolve\Support\Fusion\…`) |
|---|---|---|
| `ScreenRecorderCursor.fuse` | Fusion tool that draws the cursor and smooths cuts | `Fuses\` |
| `Cursor Overlay.setting` | Edit-page generator wrapping the Fuse | `Templates\Edit\Generators\` |
| `ScreenRecorder Sync Cursor.py` | Script that maps your edit back to `mouse.csv` | `Scripts\Edit\` |
| `ScreenRecorder Add Transcript.py` | Script that adds a recording's transcript as a subtitle track | `Scripts\Edit\` |
| `ScreenRecorder Circle Cameras.lua` | Script that masks the cameras to circles with Fusion | `Scripts\Edit\` |

## Install

Run `install.ps1` (right-click → *Run with PowerShell*), then restart Resolve.

## Use

1. Import the recordings' `screen.mov` files. Each must stay next to its `session.json` and `mouse.csv`. Edit freely: trims, cuts, removed sections and blade splits are all fine.
2. Drag **Effects → Generators → Cursor Overlay** onto a track **above** the screen clips and stretch it over the whole edit.
3. Run **Workspace → Scripts → Edit → ScreenRecorder Sync Cursor**.
4. Play the timeline. Tune the look in the generator's Inspector:
   * **Smooth Cuts:** *Glide across cut* starts moving a little before the cut and lands on the new path after it. *Glide after cut* holds the old position at the cut, then eases onto the new path. *Off* jumps.
   * **Smoothing (frames)** sets the glide length. **Ignore Jumps Under** leaves tiny jumps alone.
   * **Cursor Size**, **Drop Shadow**, **Click Ripples**, **Ripple Duration**, **Left/Right Click Color**, **Show Held Button**.
5. **After changing the edit, run the script again** (step 3). Resolve doesn't tell plugins when the timeline changes.

Record with *Cursor: Not in video* in the recorder, so only this cursor is visible.

### How it maps the edit

For every frame of the generator, the script finds the screen clip underneath it. It then computes the source time from the clip's trim and the frame rate, and looks up the cursor in `mouse.csv`. The position is converted into timeline pixels using the project's input scaling and the clip's Zoom/Position/Flip. The script also writes a list of cuts that actually jump: consecutive clips from the same recording that continue seamlessly (blade splits) don't count. The Fuse reads this file and does the smoothing live.

* A click shows a ripple only if it happens in a part of the recording you kept. The ripple is drawn where the smoothed cursor is.
* Where there is no screen clip under the generator, the cursor is hidden.

## Cameras as circles

Import `timeline.otio`, then run **Workspace → Scripts → Edit → ScreenRecorder Circle Cameras**. Every camera clip that `timeline.otio` placed in the corner gets a Fusion composition with an *Ellipse* mask on *MediaIn1*, set to the largest circle in the picture. The clip's own Zoom/Position still place it. Clips that already have a Fusion composition and cameras that fill the frame are left alone, so it can be run again.

It is written in Lua, which Resolve 21.1 Free is reported to still run. This script hasn't been tried in Resolve itself yet; Workspace → Console shows what it did.

## Transcript as a subtitle track

For recordings made with *Transcript* on: import `timeline.otio`, then run **Workspace → Scripts → Edit → ScreenRecorder Add Transcript** before you cut anything. It adds one subtitle track per transcribed device and doesn't need the Cursor Overlay.

How Resolve places subtitles added by scripts isn't documented and this script hasn't been tried in Resolve itself yet. It therefore checks where the captions landed, tries other ways if that's wrong, and otherwise removes them and tells you which file to drag in by hand. Without scripting, import `transcript_audio-N_timecode.srt`, right-click it in the Media Pool and choose *Insert Selected Subtitles to Timeline Using Timecode*.

## Resolve 21.1 Free (no Python scripting inside Resolve)

Resolve 21.1 moved in-app Python scripting to Studio. On the free version, run the same script from a command prompt instead (Python 3 installed):

1. **File → Export → Timeline… → OpenTimelineIO (.otio)**.
2. Run:

   ```
   python "ScreenRecorder Sync Cursor.py" --otio "My Edit.otio" --resolution 1920x1080
   ```

   Add `--fill` if the project uses *Scale full frame with crop*.

This mode reads clip **speed changes** from the OTIO export, which the scripting API can't do. It doesn't see Inspector zoom/position: it assumes clips fill the frame normally. The Fuse picks the data up automatically (it uses `latest.csv` when *Data File* is empty).

## Limitations / troubleshooting

* **Speed:** retimed clips are only handled in OTIO mode. In-app mode assumes 100% speed. Rotation and crop are ignored.
* **Cursor offset by a few frames:** adjust **Frame Offset** in the Inspector and tell me the value. It means Resolve numbers the generator's frames differently than expected, e.g. after trimming its head.
* **Cursor not visible:** check Workspace → Console for `[ScreenRecorder Cursor]` messages (usually "data not found": run the script). Also check the generator sits on a track above the screen clips.
* **Several Cursor Overlay generators:** each gets its own data file, which the script sets automatically. If that fails, point each one's **Data File** at its file in `%APPDATA%\ScreenRecorder\resolve\`.

## Tests

```
pip install lupa   # runs the Lua script; its tests are skipped without it
cd resolve && python -m unittest discover -s tests
```

The tests cover timeline mapping, trims, gaps, blade splits, scaling and zoom, clicks, OTIO import and the smoothing algorithm. The Fuse's smoothing function is a line-for-line port of the tested Python `smooth_position`.
