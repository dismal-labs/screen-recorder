import importlib.util
import json
import os
import tempfile
import unittest
from fractions import Fraction

os.environ["SCREENRECORDER_NO_MAIN"] = "1"
HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("sync", os.path.join(HERE, "..", "ScreenRecorder Sync Cursor.py"))
sync = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sync)

HEADER = "time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down"


def make_session(folder, width=1920, height=1080, fps="60/1", scale=1.0, rows=None):
    os.makedirs(folder, exist_ok=True)
    rows = rows if rows is not None else [(i / 10, "sample", "", i * 10, i * 5) for i in range(0, 101)]
    with open(os.path.join(folder, "mouse.csv"), "w") as f:
        f.write(HEADER + "\n")
        for t, ev, b, x, y in rows:
            f.write(f"{t:.6f},0,00:00:00:00,{ev},{b},0,{x},{y},{x},{y},0,0,1,\n")
    manifest = {"tracks": [
        {"id": "screen", "kind": "video", "role": "screen", "file": "screen.mov", "width": width, "height": height,
         "frameRate": fps, "frames": 600, "startTimecode": "00:00:00:00", "captureArea": {"displayScale": scale}},
        {"id": "mouse", "kind": "mouse", "role": "pointer", "file": "mouse.csv"}]}
    with open(os.path.join(folder, "session.json"), "w") as f:
        json.dump(manifest, f)
    return os.path.join(folder, "screen.mov")


class RateAndPath(unittest.TestCase):
    def test_parse_rate(self):
        self.assertEqual(sync.parse_rate("60"), Fraction(60))
        self.assertEqual(sync.parse_rate("59.94"), Fraction(60000, 1001))
        self.assertEqual(sync.parse_rate("23.976"), Fraction(24000, 1001))
        self.assertEqual(sync.parse_rate("30000/1001"), Fraction(30000, 1001))
        self.assertEqual(sync.parse_rate(25.0), Fraction(25))

    def test_position_interpolates_and_holds(self):
        m = sync.MouseData.from_rows([(0, "sample", "", 0, 0), (0.1, "sample", "", 100, 50), (2, "sample", "", 500, 500),
                                      (1, "down", "left", 100, 50), (1.5, "up", "left", 100, 50)])
        self.assertEqual(m.position(0.05), (50, 25))
        self.assertEqual(m.position(1.2), (100, 50))      # long gap -> hold
        self.assertEqual(m.held(1.2), "left")
        self.assertEqual(m.held(1.6), "")
        self.assertEqual(len(m.clicks), 1)


class Geometry(unittest.TestCase):
    def test_fit_fill_crop_pan(self):
        p = sync.placement(2560, 1440, 1920, 1080)
        self.assertEqual(p.apply(0, 0), (0, 0))
        self.assertEqual(p.apply(2560, 1440), (1920, 1080))
        p = sync.placement(1920, 1200, 1920, 1080)          # 16:10 into 16:9: pillarboxed
        self.assertAlmostEqual(p.apply(0, 0)[0], (1920 - 1728) / 2)
        p = sync.placement(1920, 1200, 1920, 1080, "scaleToFill")
        self.assertAlmostEqual(p.apply(0, 0)[1], -60)
        p = sync.placement(1920, 1200, 1920, 1080, "scaleToCrop")   # Resolve's name for "scale full frame with crop"
        self.assertAlmostEqual(p.apply(0, 0)[1], -60)
        p = sync.placement(1920, 1080, 1920, 1080, zoom_x=2, zoom_y=2, pan=100, tilt=50)
        self.assertEqual(p.apply(960, 540), (1060, 490))      # centre moves by pan right / tilt up
        self.assertEqual(p.apply(970, 540), (1080, 490))      # 2x zoom


class BuildData(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.session = sync.find_session(make_session(os.path.join(self.tmp, "take1"), rows=[
            *[(i / 60, "sample", "", i, 2 * i) for i in range(0, 600)],
            (2.0, "down", "left", 120, 240), (2.1, "up", "left", 120, 240),
            (5.0, "down", "right", 300, 600)]))
        self.place = sync.placement(1920, 1080, 1920, 1080)

    def seg(self, start, end, src_in):
        return sync.Segment(start, end, src_in, self.session, self.place)

    def parse(self, text):
        p = [l.split(",") for l in text.splitlines() if l.startswith("P,")]
        c = [l.split(",") for l in text.splitlines() if l.startswith("C,")]
        h = next(l.split(",") for l in text.splitlines() if l.startswith("H,"))
        return h, p, c

    def test_maps_trimmed_clips_and_marks_jumps(self):
        rate = Fraction(60)
        # Clip A: timeline 0-60 shows source 1.0-2.0 s; clip B: 60-120 shows source 4.0-5.0 s (a jump).
        text = sync.build_cursor_data([self.seg(0, 60, 1.0), self.seg(60, 120, 4.0)], 0, 130, rate, 1920, 1080)
        h, p, c = self.parse(text)
        self.assertEqual(h, ["H", "1920", "1080", "60", "1", "130"])
        self.assertEqual(len(p), 130)
        self.assertEqual((float(p[0][2]), float(p[0][3]), p[0][4]), (60.0, 120.0, "0"))
        self.assertEqual((float(p[59][2]), p[59][4]), (119.0, "0"))
        self.assertEqual((float(p[60][2]), p[60][4]), (240.0, "1"))    # jump to source 4.0 s
        self.assertEqual(p[125][4], "-1")                               # past the clips: hidden
        # Click at 2.0 s is exactly at A's out-point (excluded); 2.1 up; click at 5.0 s is B's out-point (excluded).
        self.assertEqual(c, [])

    def test_clicks_inside_kept_ranges_only(self):
        rate = Fraction(60)
        text = sync.build_cursor_data([self.seg(0, 90, 1.5), self.seg(100, 160, 4.5)], 0, 160, rate, 1920, 1080)
        _, p, c = self.parse(text)
        self.assertEqual([(round(float(x[1]), 3), x[4]) for x in c], [(30.0, "left"), (130.0, "right")])
        self.assertEqual(p[30][6], "left")    # held while button down
        self.assertEqual(p[95][4], "-1")      # gap between clips

    def test_blade_split_is_not_a_jump(self):
        rate = Fraction(60)
        segs = [self.seg(0, 60, 1.0), self.seg(60, 120, 2.0), self.seg(120, 180, 5.0)]
        self.assertEqual(sync.continuity_ids(segs, rate), [0, 0, 1])

    def test_generator_offset(self):
        rate = Fraction(60)
        text = sync.build_cursor_data([self.seg(100, 160, 1.0)], 90, 20, rate, 1920, 1080)
        _, p, _ = self.parse(text)
        self.assertEqual(p[9][4], "-1")
        self.assertEqual(float(p[10][2]), 60.0)

    def test_session_must_match_screen_file(self):
        self.assertIsNone(sync.find_session(os.path.join(self.tmp, "take1", "camera-1.mov")))
        self.assertIsNone(sync.find_session(os.path.join(self.tmp, "nowhere", "screen.mov")))


# ───────── fake Resolve objects for the glue code ─────────

class FakeTool:
    def __init__(self):
        self.inputs = {}
    def GetAttrs(self):
        return {"TOOLS_RegID": sync.FUSE_ID, "TOOLS_Name": "ScreenRecorderCursor1"}
    def SetInput(self, name, value):
        self.inputs[name] = value


class FakeComp:
    def __init__(self, tool):
        self.tool = tool
    def GetToolList(self, selected):
        return {1: self.tool}


class FakeMPI:
    def __init__(self, path, fps="60"):
        self.props = {"File Path": path, "FPS": fps}
    def GetClipProperty(self, key):
        return self.props.get(key)


class FakeItem:
    def __init__(self, name, start, end, left=0, mpi=None, comp=None, props=None):
        self.name, self.start, self.end, self.left, self.mpi, self.comp = name, start, end, left, mpi, comp
        self.props = props or {}
    def GetName(self): return self.name
    def GetStart(self): return self.start
    def GetEnd(self): return self.end
    def GetLeftOffset(self): return self.left
    def GetSourceStartFrame(self): return self.left
    def GetMediaPoolItem(self): return self.mpi
    def GetUniqueId(self): return f"id-{self.name}-{self.start}"
    def GetProperty(self, key): return self.props.get(key)
    def GetFusionCompCount(self): return 1 if self.comp else 0
    def GetFusionCompByIndex(self, i): return self.comp


class FakeTimeline:
    def __init__(self, tracks):
        self.tracks = tracks
    def GetSetting(self, key):
        return {"timelineFrameRate": "60", "timelineResolutionWidth": "1920", "timelineResolutionHeight": "1080",
                "timelineInputResMismatchBehavior": "scaleToFit"}.get(key)
    def GetTrackCount(self, kind): return len(self.tracks)
    def GetItemListInTrack(self, kind, i): return self.tracks[i - 1]
    def GetName(self): return "Edit 1"
    def GetUniqueId(self): return "tl-1"


class FakeResolve:
    def __init__(self, timeline):
        self.timeline = timeline
    def GetProjectManager(self): return self
    def GetCurrentProject(self): return self
    def GetCurrentTimeline(self): return self.timeline
    def GetSetting(self, key): return self.timeline.GetSetting(key)


class Glue(unittest.TestCase):
    def test_main_writes_data_and_links_fuse(self):
        tmp = tempfile.mkdtemp()
        os.environ["APPDATA"] = tmp
        media = make_session(os.path.join(tmp, "take"), width=2560, height=1440, scale=1.5)
        tool = FakeTool()
        v1 = [FakeItem("screen.mov", 0, 300, left=60, mpi=FakeMPI(media)),
              FakeItem("screen.mov", 300, 600, left=900, mpi=FakeMPI(media))]
        v2 = [FakeItem("Cursor Overlay", 0, 600, comp=FakeComp(tool))]
        sync.resolve = FakeResolve(FakeTimeline([v1, v2]))
        try:
            self.assertEqual(sync.main(), 0)
        finally:
            del sync.resolve
        path = tool.inputs["DataFile"]
        self.assertTrue(os.path.isfile(path))
        lines = open(path).read().splitlines()
        p = [l.split(",") for l in lines if l.startswith("P,")]
        self.assertEqual(len(p), 600)
        # source frame 60 @60fps = 1.0 s -> mouse sample i=10 (x=100,y=50) scaled 0.75 -> (75, 37.5)
        self.assertEqual((float(p[0][2]), float(p[0][3])), (75.0, 37.5))
        self.assertAlmostEqual(float(p[0][5]), 0.75 * 1.5)
        self.assertEqual([x[4] for x in (p[299], p[300])], ["0", "1"])
        self.assertTrue(os.path.isfile(os.path.join(tmp, "ScreenRecorder", "resolve", "latest.csv")))

    def test_main_without_generator_explains(self):
        tmp = tempfile.mkdtemp()
        media = make_session(os.path.join(tmp, "take"))
        sync.resolve = FakeResolve(FakeTimeline([[FakeItem("screen.mov", 0, 10, mpi=FakeMPI(media))]]))
        try:
            self.assertEqual(sync.main(), 1)
        finally:
            del sync.resolve


if __name__ == "__main__":
    unittest.main()


class Smoothing(unittest.TestCase):
    CUT = (100, 0.0, 0.0, 1000.0, 0.0, 200, 200)   # A ends at x=0, B starts at x=1000

    def path(self, f):
        return (0.0, 0.0) if f < 100 else (1000.0, 0.0)

    def run_mode(self, mode, frames=20):
        return [sync.smooth_position(f, *self.path(f), [self.CUT], frames, mode)[0] for f in range(80, 130)]

    def test_center_is_continuous_and_monotonic(self):
        xs = self.run_mode("center")
        self.assertEqual(xs[0], 0.0)                      # untouched before the window
        self.assertEqual(xs[-1], 1000.0)                  # untouched after
        self.assertTrue(all(b >= a for a, b in zip(xs, xs[1:])))
        self.assertLess(max(b - a for a, b in zip(xs, xs[1:])), 1000 / 20 * 1.6)  # no big jump anywhere
        self.assertAlmostEqual(xs[100 - 80 - 1] + (xs[100 - 80] - xs[100 - 80 - 1]) / 2, 500, delta=60)

    def test_after_starts_at_a_and_lands_on_b(self):
        xs = self.run_mode("after")
        self.assertEqual(xs[100 - 80 - 1], 0.0)           # before the cut: real A path
        self.assertLess(xs[100 - 80], 50)                 # first frame of B: still near A's end
        self.assertEqual(xs[120 - 80], 1000.0)            # after the window: real B path
        self.assertTrue(all(b >= a for a, b in zip(xs, xs[1:])))

    def test_small_jumps_and_short_runs(self):
        tiny = (100, 0.0, 0.0, 2.0, 0.0, 200, 200)
        self.assertEqual(sync.smooth_position(100, 2.0, 0.0, [tiny], 20), (2.0, 0.0))
        short = (100, 0.0, 0.0, 1000.0, 0.0, 4, 200)        # A only 4 frames long: window shrinks to 2 each side
        self.assertEqual(sync.smooth_position(97, 0.0, 0.0, [short], 20), (0.0, 0.0))
        self.assertNotEqual(sync.smooth_position(99, 0.0, 0.0, [short], 20), (0.0, 0.0))

    def test_cut_rows(self):
        p = ["P,0,1,1,0,1,", "P,1,2,2,0,1,", "P,2,9,9,1,1,", "P,3,0,0,-1,1,", "P,4,5,5,2,1,"]
        self.assertEqual(sync.cut_rows(p), ["K,2,2,2,9,9,2,1"])   # hidden gap before seg 2: no smoothing


def rt(v, rate=60):
    return {"OTIO_SCHEMA": "RationalTime.1", "rate": rate, "value": v}


def tr(start, dur, rate=60):
    return {"OTIO_SCHEMA": "TimeRange.1", "start_time": rt(start, rate), "duration": rt(dur, rate)}


class OtioMode(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.media = make_session(os.path.join(self.tmp, "take 1"), rows=[(i / 60, "sample", "", i, i) for i in range(600)])
        with open(os.path.join(self.tmp, "take 1", "session.json")) as f:
            m = json.load(f)
        m["tracks"][0]["startTimecode"] = "01:00:00:00"
        with open(os.path.join(self.tmp, "take 1", "session.json"), "w") as f:
            json.dump(m, f)
        url = "file://" + self.media.replace(" ", "%20")
        clip = lambda start, dur, fx=None: {"OTIO_SCHEMA": "Clip.2", "name": "screen.mov",
                                            "source_range": tr(216000 + start, dur), "effects": fx or [],
                                            "media_references": {"DEFAULT_MEDIA": {"OTIO_SCHEMA": "ExternalReference.1", "target_url": url}},
                                            "active_media_reference_key": "DEFAULT_MEDIA"}
        self.otio = {"OTIO_SCHEMA": "Timeline.1", "global_start_time": rt(216000),
                     "tracks": {"OTIO_SCHEMA": "Stack.1", "children": [
                         {"OTIO_SCHEMA": "Track.1", "kind": "Video", "children": [
                             clip(60, 60),                                    # source 1.0-2.0 s
                             {"OTIO_SCHEMA": "Gap.1", "source_range": tr(0, 30)},
                             clip(240, 60, [{"OTIO_SCHEMA": "LinearTimeWarp.1", "time_scalar": 2.0}]),
                         ]},
                         {"OTIO_SCHEMA": "Track.1", "kind": "Video", "children": [
                             {"OTIO_SCHEMA": "Clip.1", "name": "Cursor Overlay", "source_range": tr(0, 150), "media_reference": None},
                         ]},
                         {"OTIO_SCHEMA": "Track.1", "kind": "Audio", "children": []}]}}

    def test_segments_and_generator(self):
        rate, segs, gens = sync.segments_from_otio(self.otio, 1920, 1080)
        self.assertEqual(rate, Fraction(60))
        self.assertEqual([(s.start, s.end, round(s.src_in, 4), s.speed) for s in segs],
                         [(216000, 216060, 1.0, 1.0), (216090, 216150, 4.0, 2.0)])
        self.assertEqual(gens, [(216000, 216150, 0)])

    def test_cli_writes_data(self):
        path = os.path.join(self.tmp, "edit.otio")
        with open(path, "w") as f:
            json.dump(self.otio, f)
        out = os.path.join(self.tmp, "data.csv")
        self.assertEqual(sync.cli(["--otio", path, "--out", out]), 0)
        p = [l.split(",") for l in open(out).read().splitlines() if l.startswith("P,")]
        self.assertEqual(len(p), 150)
        self.assertEqual(float(p[0][2]), 60.0)       # source 1.0 s -> sample 60
        self.assertEqual(p[70][4], "-1")              # gap
        self.assertEqual(float(p[100][2]), 260.0)     # 4.0 s + 10 frames at 2x speed = 4.333 s -> 260
        k = [l for l in open(out).read().splitlines() if l.startswith("K,")]
        self.assertEqual(k, [])                       # a gap separates the runs: no glide

    def test_tc_to_seconds(self):
        self.assertEqual(sync.tc_to_seconds("01:00:00:00", Fraction(60)), 3600.0)
        self.assertAlmostEqual(sync.tc_to_seconds("01:00:00;00", Fraction(30000, 1001)), 3600 - 0.0036, places=3)
