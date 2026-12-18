"""
ScreenRecorder – Sync Cursor to Edit  (DaVinci Resolve script)

Run from  Workspace > Scripts > ScreenRecorder Sync Cursor  after editing (Resolve Studio, or the
free version up to 21.0 - Resolve 21.1 Free no longer runs Python scripts inside Resolve).

Resolve 21.1 Free / no in-app scripting: export the timeline (File > Export > Timeline > OpenTimelineIO)
and run this file with Python outside Resolve:
    python "ScreenRecorder Sync Cursor.py" --otio "My Edit.otio" [--resolution 1920x1080] [--fill]

It finds every "Cursor Overlay" generator on the current timeline, works out which recorded
screen.mov clips play underneath it (with their trims), maps every timeline frame back to the
recording's mouse.csv, and writes a small data file the "Cursor Overlay" Fuse draws from.
The Fuse smooths the jumps at cuts live, so re-run this script only after changing the edit.
"""

import csv
import json
import math
import os
import sys
from bisect import bisect_left, bisect_right
from dataclasses import dataclass, field
from fractions import Fraction

GENERATOR_NAME = "Cursor Overlay"
FUSE_ID = "Fuse.ScreenRecorderCursor"
DATA_VERSION = 1


# ───────────────────────────── recording data ─────────────────────────────

def parse_rate(text) -> Fraction:
    """'60', '59.94', '29.97', '30000/1001', 23.976 -> exact Fraction."""
    s = str(text).strip().lower().replace("fps", "").replace("ndf", "").replace("df", "").strip()
    if "/" in s:
        n, d = s.split("/", 1)
        return Fraction(int(n), int(d))
    v = float(s)
    if abs(v - round(v)) < 1e-6:
        return Fraction(int(round(v)))
    nominal = round(v * 1.001)
    if abs(nominal * 1000 / 1001 - v) < 0.01:
        return Fraction(nominal * 1000, 1001)
    return Fraction(s)


@dataclass
class MouseData:
    times: list = field(default_factory=list)
    xs: list = field(default_factory=list)
    ys: list = field(default_factory=list)
    clicks: list = field(default_factory=list)   # (time, x, y, button)
    holds: list = field(default_factory=list)    # (start, end, button)

    MAX_GAP = 0.25

    @classmethod
    def from_rows(cls, rows):
        rows = sorted(rows, key=lambda r: r[0])
        m = cls()
        open_holds = {}
        for t, ev, button, x, y in rows:
            if ev in ("sample", "move", "down", "up", "wheel", "hwheel"):
                m.times.append(t); m.xs.append(x); m.ys.append(y)
            if ev == "down":
                m.clicks.append((t, x, y, button))
                open_holds[button] = t
            elif ev == "up" and button in open_holds:
                m.holds.append((open_holds.pop(button), t, button))
        for b, t in open_holds.items():
            m.holds.append((t, math.inf, b))
        return m

    @classmethod
    def read_csv(cls, path):
        rows = []
        with open(path, newline="", encoding="utf-8") as f:
            for r in csv.DictReader(f):
                rows.append((float(r["time_s"]), r["event"], r.get("button", ""), float(r["video_x"]), float(r["video_y"])))
        return cls.from_rows(rows)

    def position(self, t):
        if not self.times:
            return None
        i = bisect_right(self.times, t)
        if i == 0:
            return self.xs[0], self.ys[0]
        if i >= len(self.times):
            return self.xs[-1], self.ys[-1]
        a = i - 1
        if self.times[a] == t:
            return self.xs[a], self.ys[a]
        gap = self.times[i] - self.times[a]
        if gap <= 0 or gap > self.MAX_GAP:
            return self.xs[a], self.ys[a]
        f = (t - self.times[a]) / gap
        return self.xs[a] + (self.xs[i] - self.xs[a]) * f, self.ys[a] + (self.ys[i] - self.ys[a]) * f

    def held(self, t):
        for start, end, button in self.holds:
            if start <= t < end:
                return button
        return ""


@dataclass
class Session:
    folder: str
    width: int
    height: int
    rate: Fraction
    display_scale: float
    mouse: MouseData


def find_session(media_path, cache=None):
    """Returns the Session for a recorded screen.mov (session.json + mouse.csv beside it), else None."""
    if not media_path:
        return None
    folder = os.path.dirname(os.path.abspath(media_path))
    if cache is not None and folder in cache:
        return cache[folder]
    result = None
    manifest = os.path.join(folder, "session.json")
    if os.path.isfile(manifest):
        with open(manifest, encoding="utf-8") as f:
            m = json.load(f)
        tracks = m.get("tracks", [])
        screen = next((t for t in tracks if t.get("role") == "screen"), None)
        mouse = next((t for t in tracks if t.get("kind") == "mouse"), None)
        if screen and mouse and os.path.basename(media_path).lower() == str(screen.get("file", "")).lower():
            area = screen.get("captureArea") or {}
            result = Session(folder, int(screen["width"]), int(screen["height"]), parse_rate(screen["frameRate"]),
                             float(area.get("displayScale") or 1.0),
                             MouseData.read_csv(os.path.join(folder, mouse["file"])))
    if cache is not None:
        cache[folder] = result
    return result


# ───────────────────────────── timeline geometry ─────────────────────────────

@dataclass
class Placement:
    """How a source frame lands in the timeline frame (Resolve's input-scaling + Inspector transform)."""
    sx: float
    sy: float
    ox: float
    oy: float

    def apply(self, x, y):
        return self.ox + x * self.sx, self.oy + y * self.sy


def placement(src_w, src_h, tl_w, tl_h, mismatch="scaleToFit", zoom_x=1.0, zoom_y=1.0, pan=0.0, tilt=0.0,
              flip_x=False, flip_y=False):
    mode = (mismatch or "scaleToFit").lower()
    if mode in ("scaletocrop", "scaletofill", "fill"):
        sx = sy = max(tl_w / src_w, tl_h / src_h)
    elif mode in ("centercrop", "crop"):
        sx = sy = 1.0
    elif mode in ("stretch", "stretchframetoallcorners"):
        sx, sy = tl_w / src_w, tl_h / src_h
    else:
        sx = sy = min(tl_w / src_w, tl_h / src_h)
    sx *= zoom_x * (-1 if flip_x else 1)
    sy *= zoom_y * (-1 if flip_y else 1)
    # Source centre maps to timeline centre, shifted by Pan (right) / Tilt (up).
    ox = tl_w / 2 + pan - (src_w / 2) * sx
    oy = tl_h / 2 - tilt - (src_h / 2) * sy
    return Placement(sx, sy, ox, oy)


@dataclass
class Segment:
    """A screen clip on the timeline: timeline frames [start, end) play source time from src_in."""
    start: int
    end: int
    src_in: float          # source seconds shown at timeline frame `start`
    session: Session
    place: Placement
    speed: float = 1.0     # source seconds per timeline second

    def src_time(self, timeline_frame, tl_rate):
        return self.src_in + (timeline_frame - self.start) / float(tl_rate) * self.speed

    @property
    def scale(self):
        return (abs(self.place.sx) + abs(self.place.sy)) / 2


def continuity_ids(segments, tl_rate, tolerance_frames=0.5):
    """
    Groups segments into continuous runs: a blade split with nothing removed (same recording, source
    continues where the previous clip ended, and they're adjacent) is not a jump and gets the same id.
    """
    ids, current, prev = [], 0, None
    for s in segments:
        if prev is not None:
            contiguous = (prev.session is s.session and prev.end == s.start and
                          abs(prev.src_time(prev.end, tl_rate) - s.src_in) <= tolerance_frames / float(tl_rate) and
                          prev.place == s.place)
            if not contiguous:
                current += 1
        ids.append(current)
        prev = s
    return ids


def build_cursor_data(segments, gen_start, gen_frames, tl_rate, tl_w, tl_h):
    """
    Per-frame cursor state for a generator that starts at timeline frame `gen_start` and lasts
    `gen_frames` frames. Returns the data-file text the Fuse reads.
    Rows:  P,<frame>,<x>,<y>,<segment>,<scale>,<held>   (segment -1 = no screen clip: cursor hidden)
           K,<cut frame>,<ax>,<ay>,<bx>,<by>,<frames of A>,<frames of B>   (a jump between visible runs)
           C,<frame (fractional)>,<x>,<y>,<button>,<scale>
    Coordinates are timeline pixels, origin top-left.
    """
    segments = sorted(segments, key=lambda s: s.start)
    ids = continuity_ids(segments, tl_rate)
    starts = [s.start for s in segments]
    lines = [f"# ScreenRecorder cursor data v{DATA_VERSION}",
             f"H,{tl_w},{tl_h},{tl_rate.numerator},{tl_rate.denominator},{gen_frames}"]
    for i in range(gen_frames):
        tf = gen_start + i
        k = bisect_right(starts, tf) - 1
        seg = segments[k] if k >= 0 and tf < segments[k].end else None
        pos = seg.session.mouse.position(seg.src_time(tf, tl_rate)) if seg else None
        if seg is None or pos is None:
            lines.append(f"P,{i},0,0,-1,1,")
            continue
        x, y = seg.place.apply(*pos)
        held = seg.session.mouse.held(seg.src_time(tf, tl_rate))
        lines.append(f"P,{i},{x:.2f},{y:.2f},{ids[k]},{seg.scale * seg.session.display_scale:.4f},{held}")

    lines.extend(cut_rows([l for l in lines if l.startswith("P,")]))

    gen_end = gen_start + gen_frames
    for s in segments:
        if s.end <= gen_start or s.start >= gen_end:
            continue
        lo = s.src_time(max(s.start, gen_start), tl_rate)
        hi = s.src_time(min(s.end, gen_end), tl_rate)
        clicks = s.session.mouse.clicks
        times = [c[0] for c in clicks]
        for t, x, y, button in clicks[bisect_left(times, lo):bisect_left(times, hi)]:
            frame = s.start - gen_start + (t - s.src_in) / s.speed * float(tl_rate)
            px, py = s.place.apply(x, y)
            lines.append(f"C,{frame:.3f},{px:.2f},{py:.2f},{button},{s.scale * s.session.display_scale:.4f}")
    return "\n".join(lines) + "\n"


def cut_rows(p_lines):
    """K rows: frame c where a visible run (A) is followed directly by a different visible run (B)."""
    rows = [l.split(",") for l in p_lines]
    segs = [r[4] for r in rows]
    # run lengths
    run_start = [0] * len(rows)
    for i in range(1, len(rows)):
        run_start[i] = run_start[i - 1] if segs[i] == segs[i - 1] else i
    run_end = [len(rows)] * len(rows)
    for i in range(len(rows) - 2, -1, -1):
        run_end[i] = run_end[i + 1] if segs[i] == segs[i + 1] else i + 1
    out = []
    for c in range(1, len(rows)):
        a, b = rows[c - 1], rows[c]
        if segs[c] != segs[c - 1] and segs[c] != "-1" and segs[c - 1] != "-1":
            out.append(f"K,{c},{a[2]},{a[3]},{b[2]},{b[3]},{c - run_start[c - 1]},{run_end[c] - c}")
    return out


# ───────────────────────────── smoothing (reference for the Fuse) ─────────────────────────────

def smoothstep(u):
    u = min(1.0, max(0.0, u))
    return u * u * (3 - 2 * u)


def smooth_position(f, x, y, cuts, frames, mode="center", min_jump=4.0):
    """
    Cursor position at frame f after smoothing jumps at cuts. Reference implementation: the Fuse
    ports this function line for line (SmoothPosition) so it can run live with Inspector settings.
    cuts: list of (c, ax, ay, bx, by, len_a, len_b); x, y: unsmoothed position at f.
    """
    for c, ax, ay, bx, by, len_a, len_b in cuts:
        if math.hypot(bx - ax, by - ay) < min_jump:
            continue
        if mode == "after":
            w = min(frames, len_b)
            if w >= 1 and c <= f < c + w:
                s = smoothstep((f - c + 1) / (w + 1))
                return ax + (x - ax) * s, ay + (y - ay) * s
        else:
            h = min(frames / 2.0, len_a / 2.0, len_b / 2.0)
            if h >= 1 and c - h <= f < c + h:
                s = smoothstep((f - (c - h) + 0.5) / (2 * h))
                if f < c:
                    return x + (bx - x) * s, y + (by - y) * s
                return ax + (x - ax) * s, ay + (y - ay) * s
    return x, y


# ───────────────────────────── Resolve glue ─────────────────────────────

def get_resolve():
    g = globals()
    if g.get("resolve"):
        return g["resolve"]
    for name in ("app", "fusion", "fu", "bmd"):
        obj = g.get(name)
        try:
            if name == "bmd":
                r = obj.scriptapp("Resolve")
            else:
                r = obj.GetResolve()
            if r:
                return r
        except Exception:
            pass
    try:
        import DaVinciResolveScript as dvr  # external scripting (Studio) fallback
        return dvr.scriptapp("Resolve")
    except Exception:
        return None


def data_dir():
    base = os.environ.get("APPDATA") or os.path.expanduser("~")
    d = os.path.join(base, "ScreenRecorder", "resolve")
    os.makedirs(d, exist_ok=True)
    return d


def safe_name(text):
    return "".join(c if c.isalnum() or c in "-_" else "_" for c in str(text))[:80]


def _prop(item, key, default):
    try:
        v = item.GetProperty(key)
        return default if v in (None, "") else v
    except Exception:
        return default


def collect_segments(timeline, project, tl_rate, tl_w, tl_h, log):
    mismatch = None
    try:
        mismatch = timeline.GetSetting("timelineInputResMismatchBehavior") or project.GetSetting("timelineInputResMismatchBehavior")
    except Exception:
        pass
    cache, segments, warned = {}, [], set()
    for track in range(1, int(timeline.GetTrackCount("video")) + 1):
        for item in timeline.GetItemListInTrack("video", track) or []:
            mpi = item.GetMediaPoolItem()
            if not mpi:
                continue
            path = clip_path(mpi)
            session = find_session(path, cache)
            if session is None:
                continue
            src_rate = session.rate
            try:
                src_rate = parse_rate(mpi.GetClipProperty("FPS") or session.rate)
            except Exception:
                pass
            # Source in-point: GetSourceStartFrame (Resolve 19.1+, source frames), else the trimmed head
            # (GetLeftOffset, timeline frames). The scripting API can't read clip speed: 100% is assumed.
            src_in = None
            try:
                v = item.GetSourceStartFrame()
                if v is not None:
                    src_in = float(v) / float(src_rate)
            except Exception:
                pass
            if src_in is None:
                src_in = float(item.GetLeftOffset() or 0) / float(tl_rate)
            speed = 1.0
            rot = float(_prop(item, "RotationAngle", 0) or 0)
            if abs(rot) > 0.01:
                log(f"Note: '{item.GetName()}' is rotated; the cursor ignores rotation.")
            place = placement(session.width, session.height, tl_w, tl_h, mismatch,
                              float(_prop(item, "ZoomX", 1.0)), float(_prop(item, "ZoomY", 1.0)),
                              float(_prop(item, "Pan", 0.0)), float(_prop(item, "Tilt", 0.0)),
                              bool(_prop(item, "FlipX", False)), bool(_prop(item, "FlipY", False)))
            segments.append(Segment(int(item.GetStart()), int(item.GetEnd()), src_in, session, place, speed))
    return segments


def clip_path(mpi):
    try:
        path = mpi.GetClipProperty("File Path")
        if path:
            return path
        props = mpi.GetClipProperty() or {}
        return next((v for k, v in props.items() if "path" in str(k).lower() and v), None)
    except Exception:
        return None


def find_generators(timeline):
    gens = []
    for track in range(1, int(timeline.GetTrackCount("video")) + 1):
        for item in timeline.GetItemListInTrack("video", track) or []:
            if GENERATOR_NAME.lower() in str(item.GetName()).lower():
                gens.append(item)
    return gens


def point_fuse_at(item, data_path, log):
    try:
        n = int(item.GetFusionCompCount() or 0)
        for i in range(1, n + 1):
            comp = item.GetFusionCompByIndex(i)
            tools = comp.GetToolList(False) or {}
            for tool in tools.values():
                if tool.GetAttrs().get("TOOLS_RegID") == FUSE_ID:
                    tool.SetInput("DataFile", data_path)
                    return True
    except Exception as e:
        log(f"Could not set the data file on '{item.GetName()}' automatically ({e}).")
    return False


# ───────────────────────────── OTIO mode (no in-app scripting) ─────────────────────────────

def tc_to_seconds(tc, rate):
    """'01:00:00:00' / '01:00:00;00' at rate -> seconds (drop-frame aware)."""
    if not tc:
        return 0.0
    df = ";" in tc
    h, m, sec, f = (int(x) for x in tc.replace(";", ":").split(":"))
    base = round(float(rate))
    frames = ((h * 60 + m) * 60 + sec) * base + f
    if df:
        total_min = h * 60 + m
        frames -= (base // 30 * 2) * (total_min - total_min // 10)
    return frames / float(rate)


def _rt(node):
    return float(node["value"]) / float(node["rate"]) if node else 0.0


def _rt_frames(node, rate):
    return round(_rt(node) * float(rate)) if node else 0


def _media_url(clip):
    ref = clip.get("media_reference")
    if ref is None and clip.get("media_references"):
        ref = clip["media_references"].get(clip.get("active_media_reference_key", "DEFAULT_MEDIA"))
    return ref or {}


def _url_to_path(url):
    if not url:
        return None
    if url.startswith("file://"):
        from urllib.parse import unquote, urlparse
        p = unquote(urlparse(url).path)
        if len(p) > 2 and p[0] == "/" and p[2] == ":":   # /C:/... -> C:/...
            p = p[1:]
        return p
    return url


def segments_from_otio(otio, tl_w, tl_h, mismatch="scaleToFit", log=print):
    """
    Screen-clip segments and 'Cursor Overlay' generator ranges from an OpenTimelineIO export.
    Timeline frames are absolute (include the timeline's global start), like Resolve's API.
    """
    gst = otio.get("global_start_time")
    tl_rate = parse_rate(gst["rate"]) if gst else None
    tracks = [t for t in otio["tracks"]["children"] if t.get("kind", "Video") == "Video"]
    if tl_rate is None:
        for t in tracks:
            for c in t["children"]:
                if c.get("source_range"):
                    tl_rate = parse_rate(c["source_range"]["duration"]["rate"])
                    break
            if tl_rate:
                break
    tl_rate = tl_rate or Fraction(30)
    start = _rt_frames(gst, tl_rate) if gst else 0
    cache, segments, generators = {}, [], []
    for track in tracks:
        pos = start
        for item in track["children"]:
            schema = item.get("OTIO_SCHEMA", "")
            if schema.startswith("Transition"):
                continue
            sr = item.get("source_range")
            dur = _rt_frames(sr["duration"], tl_rate) if sr else 0
            if schema.startswith("Clip"):
                name = item.get("name", "")
                if GENERATOR_NAME.lower() in name.lower():
                    head = _rt_frames(sr.get("start_time"), tl_rate) if sr else 0
                    generators.append((pos, pos + dur, head))
                else:
                    ref = _media_url(item)
                    session = find_session(_url_to_path(ref.get("target_url")), cache)
                    if session is not None:
                        speed = 1.0
                        for fx in item.get("effects", []):
                            if fx.get("OTIO_SCHEMA", "").startswith(("LinearTimeWarp", "FreezeFrame")):
                                speed = float(fx.get("time_scalar", 1.0))
                        avail = ref.get("available_range")
                        if avail:
                            media_start = _rt(avail["start_time"])
                        else:
                            screen_tc = session_start_tc(session)
                            media_start = tc_to_seconds(screen_tc, session.rate)
                        src_in = _rt(sr["start_time"]) - media_start
                        segments.append(Segment(pos, pos + dur, src_in, session,
                                                placement(session.width, session.height, tl_w, tl_h, mismatch), speed))
            pos += dur
    return tl_rate, segments, generators


def session_start_tc(session):
    with open(os.path.join(session.folder, "session.json"), encoding="utf-8") as f:
        m = json.load(f)
    screen = next((t for t in m.get("tracks", []) if t.get("role") == "screen"), {})
    return screen.get("startTimecode", "00:00:00:00")


def cli(argv):
    import argparse
    ap = argparse.ArgumentParser(description="Build Cursor Overlay data from an OpenTimelineIO export of a Resolve timeline.")
    ap.add_argument("--otio", required=True, help="timeline exported with File > Export > Timeline > OpenTimelineIO")
    ap.add_argument("--resolution", default="1920x1080", help="timeline resolution, e.g. 3840x2160")
    ap.add_argument("--fill", action="store_true", help="timeline uses 'Scale full frame with crop' instead of 'Scale entire image to fit'")
    ap.add_argument("--out", help="output data file (default: %%APPDATA%%/ScreenRecorder/resolve/latest.csv)")
    a = ap.parse_args(argv)
    tl_w, tl_h = (int(v) for v in a.resolution.lower().split("x"))
    with open(a.otio, encoding="utf-8") as f:
        otio = json.load(f)
    tl_rate, segments, generators = segments_from_otio(otio, tl_w, tl_h, "scaleToFill" if a.fill else "scaleToFit")
    if not segments:
        print("No ScreenRecorder screen.mov clips found in this timeline (session.json must sit next to the file).")
        return 1
    if generators:
        gstart, gend, head = generators[0]
        comp_start, frames = gstart - head, gend - (gstart - head)
    else:
        comp_start = min(s.start for s in segments)
        frames = max(s.end for s in segments) - comp_start
        print("No 'Cursor Overlay' generator in the export; data starts at the first screen clip "
              "(put the generator there, or use the Fuse's Frame Offset).")
    text = build_cursor_data(segments, comp_start, frames, tl_rate, tl_w, tl_h)
    out = a.out or os.path.join(data_dir(), "latest.csv")
    with open(out, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    print(f"{len(segments)} screen clip(s), {frames} frames -> {out}")
    print("Leave the Cursor Overlay's Data File empty to use latest.csv, or point it at this file.")
    return 0


def main():
    out = []

    def log(msg):
        out.append(msg)
        print(msg)

    resolve = get_resolve()
    if resolve is None:
        print("ScreenRecorder: could not connect to DaVinci Resolve.")
        return 1
    project = resolve.GetProjectManager().GetCurrentProject()
    timeline = project.GetCurrentTimeline() if project else None
    if timeline is None:
        log("Open a timeline first.")
        return 1

    tl_rate = parse_rate(timeline.GetSetting("timelineFrameRate"))
    tl_w = int(timeline.GetSetting("timelineResolutionWidth") or project.GetSetting("timelineResolutionWidth"))
    tl_h = int(timeline.GetSetting("timelineResolutionHeight") or project.GetSetting("timelineResolutionHeight"))

    segments = collect_segments(timeline, project, tl_rate, tl_w, tl_h, log)
    if not segments:
        log("No ScreenRecorder screen.mov clips found on this timeline (session.json must sit next to the file).")
        return 1
    generators = find_generators(timeline)
    if not generators:
        log(f"Add the '{GENERATOR_NAME}' generator (Effects > Generators) on a track above your screen clips, then run this again.")
        return 1

    tl_id = safe_name(timeline.GetUniqueId() if hasattr(timeline, "GetUniqueId") else timeline.GetName())
    for gen in generators:
        start, end = int(gen.GetStart()), int(gen.GetEnd())
        # The generator's composition frame 0 is its first source frame; a trimmed head shifts it.
        head = int(gen.GetLeftOffset() or 0)
        comp_start = start - head
        frames = end - comp_start
        text = build_cursor_data(segments, comp_start, frames, tl_rate, tl_w, tl_h)
        uid = safe_name(gen.GetUniqueId() if hasattr(gen, "GetUniqueId") else f"{start}")
        path = os.path.join(data_dir(), f"{tl_id}_{uid}.csv")
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        with open(os.path.join(data_dir(), "latest.csv"), "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        linked = point_fuse_at(gen, path, log)
        log(f"{gen.GetName()} @ {start}-{end}: {len(segments)} screen clip(s) -> {path}"
            + ("" if linked else "  (set the Fuse's Data File to this path, or leave it empty to use latest.csv)"))
    log("Done. Adjust smoothing and looks in the Cursor Overlay's Inspector.")
    return 0


if not os.environ.get("SCREENRECORDER_NO_MAIN"):
    if "--otio" in sys.argv:
        sys.exit(cli(sys.argv[1:]))
    elif __name__ == "__main__" or any(n in globals() for n in ("resolve", "app", "fusion", "bmd")):
        main()
