"""
ScreenRecorder – Add Transcript  (DaVinci Resolve script)

Puts the transcript of a recording on the current timeline as a subtitle track.

Run from  Workspace > Scripts > ScreenRecorder Add Transcript  right after importing timeline.otio, before cutting:
the captions are placed where the recording starts, and don't follow cuts made earlier. (Resolve 21.1 Free no longer
runs Python scripts inside Resolve; import the .srt by hand there, see README.md.)
"""
import json
import os
import re
import sys


def get_resolve():
    g = globals()
    if g.get("resolve"):
        return g["resolve"]
    for name in ("app", "fusion", "fu", "bmd"):
        obj = g.get(name)
        try:
            r = obj.scriptapp("Resolve") if name == "bmd" else obj.GetResolve()
            if r:
                return r
        except Exception:
            pass
    try:
        import DaVinciResolveScript as dvr  # external scripting (Studio)
        return dvr.scriptapp("Resolve")
    except Exception:
        return None


def parse_rate(text):
    """Frames per second as a float; Resolve rounds NTSC rates ("29.97", "23.976")."""
    value = float(re.match(r"[\d.]+", str(text)).group())
    nearest = round(value)
    ntsc = nearest * 1000 / 1001
    return ntsc if abs(value - ntsc) < 0.01 and abs(value - nearest) > 0.001 else value


def first_caption_seconds(srt_path):
    """Start of the first caption, or None for an empty file."""
    with open(srt_path, encoding="utf-8-sig") as f:
        m = re.search(r"(\d+):(\d\d):(\d\d)[,.](\d{3})\s*-->", f.read())
    if not m:
        return None
    h, mi, s, ms = (int(x) for x in m.groups())
    return h * 3600 + mi * 60 + s + ms / 1000


def find_recordings(timeline):
    """Recordings on the timeline: [(folder, manifest, timeline frame where the recording starts)], in order."""
    found = {}
    for kind in ("video", "audio"):
        for track in range(1, int(timeline.GetTrackCount(kind) or 0) + 1):
            for item in timeline.GetItemListInTrack(kind, track) or []:
                mpi = item.GetMediaPoolItem()
                path = mpi.GetClipProperty("File Path") if mpi else None
                folder = os.path.dirname(path) if path else ""
                manifest = os.path.join(folder, "session.json")
                if not folder or not os.path.isfile(manifest):
                    continue
                if folder not in found:
                    with open(manifest, encoding="utf-8") as f:
                        found[folder] = (json.load(f), [])
                # A trimmed head means the recording started before the clip does.
                found[folder][1].append(int(item.GetStart()) - int(item.GetLeftOffset() or 0))
    return sorted(((folder, m, min(starts)) for folder, (m, starts) in found.items()), key=lambda r: r[2])


def add_transcript(timeline, pool, folder, transcript, start, rate, log):
    """Adds one subtitle track. True if the captions are where they belong."""
    from_zero = os.path.join(folder, transcript["file"])
    timecoded = os.path.join(folder, transcript.get("timecodeFile") or transcript["file"])
    first = first_caption_seconds(from_zero)
    if first is None:
        log(f"{transcript['name']}: nothing was said.")
        return True
    expected = start + round(first * rate)

    if not timeline.AddTrack("subtitle"):
        log("Resolve didn't add a subtitle track.")
        return False
    track = int(timeline.GetTrackCount("subtitle"))
    try:
        timeline.SetTrackName("subtitle", track, transcript["name"])
    except Exception:
        pass

    # How Resolve places subtitles added by a script isn't documented. Try the ways it could be, and check the result.
    attempts = [
        (from_zero, {"recordFrame": start}),
        (from_zero, {"recordFrame": expected}),
        (timecoded, {}),
        (from_zero, {}),
    ]
    imported = {}
    for path, where in attempts:
        if path not in imported:
            clips = pool.ImportMedia([path]) or []
            imported[path] = clips[0] if clips else None
        clip = imported[path]
        if clip is None:
            continue
        before = {id_of(i) for i in subtitle_items(timeline)}
        pool.AppendToTimeline([{"mediaPoolItem": clip, "trackIndex": track, **where}] if where else [clip])
        added = [i for i in subtitle_items(timeline) if id_of(i) not in before]
        if added and abs(min(int(i.GetStart()) for i in added) - expected) <= 2:
            log(f"{transcript['name']}: {len(added)} captions added.")
            return True
        if added:
            timeline.DeleteClips(added)
    log(f"{transcript['name']}: Resolve didn't put the captions in the right place, so they were removed again.\n"
        f"  Drag this file from the Media Pool to the start of the recording on the subtitle track instead:\n  {from_zero}")
    return False


def subtitle_items(timeline):
    return [i for t in range(1, int(timeline.GetTrackCount("subtitle") or 0) + 1)
            for i in timeline.GetItemListInTrack("subtitle", t) or []]


def id_of(item):
    try:
        return item.GetUniqueId()
    except Exception:
        return (item.GetStart(), item.GetName())


def main():
    resolve = get_resolve()
    if resolve is None:
        print("ScreenRecorder: could not connect to DaVinci Resolve.")
        return 1
    project = resolve.GetProjectManager().GetCurrentProject()
    timeline = project.GetCurrentTimeline() if project else None
    if timeline is None:
        print("Import a recording's timeline.otio first (File > Import > Timeline) and open it.")
        return 1
    recordings = find_recordings(timeline)
    if not recordings:
        print("No ScreenRecorder recordings found on this timeline (session.json must sit next to the files).")
        return 1
    rate = parse_rate(timeline.GetSetting("timelineFrameRate"))
    ok = True
    for folder, manifest, start in recordings:
        transcripts = [t for t in manifest.get("tracks", []) if t.get("kind") == "transcript"
                       and os.path.isfile(os.path.join(folder, t["file"]))]
        if not transcripts:
            print(f"{os.path.basename(folder)}: recorded without a transcript.")
        for t in transcripts:
            ok &= add_transcript(timeline, project.GetMediaPool(), folder, t, start, rate, print)
    return 0 if ok else 1


if not os.environ.get("SCREENRECORDER_NO_MAIN"):
    if __name__ == "__main__" or any(n in globals() for n in ("resolve", "app", "fusion", "bmd")):
        main()
