import importlib.util
import json
import os
import re
import tempfile
import unittest

os.environ["SCREENRECORDER_NO_MAIN"] = "1"
HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("transcript", os.path.join(HERE, "..", "ScreenRecorder Add Transcript.py"))
transcript = importlib.util.module_from_spec(spec)
spec.loader.exec_module(transcript)

START = 86400 * 30  # timeline start frame
SRT = "1\n00:00:02,000 --> 00:00:03,000\nHello\n\n2\n00:00:05,000 --> 00:00:06,000\nthere\n\n"
TIMECODED = SRT.replace("00:00:0", "24:00:0")


class Clip:
    def __init__(self, path):
        self.path = path

    def GetClipProperty(self, _):
        return self.path


class Item:
    def __init__(self, start, clip=None, left=0):
        self.start, self.clip, self.left = start, clip, left

    def GetStart(self): return self.start
    def GetLeftOffset(self): return self.left
    def GetMediaPoolItem(self): return self.clip
    def GetUniqueId(self): return id(self)


class Timeline:
    def __init__(self, items):
        self.tracks = {"video": [items], "audio": [], "subtitle": []}

    def GetTrackCount(self, kind): return len(self.tracks[kind])
    def GetItemListInTrack(self, kind, n): return list(self.tracks[kind][n - 1])
    def AddTrack(self, kind): self.tracks[kind].append([]); return True
    def SetTrackName(self, *_): return True

    def DeleteClips(self, items):
        for t in self.tracks["subtitle"]:
            t[:] = [i for i in t if i not in items]


class Pool:
    """place(times in seconds, recordFrame or None) -> start frames: one way Resolve might behave."""

    def __init__(self, timeline, place):
        self.timeline, self.place, self.imports = timeline, place, []

    def ImportMedia(self, paths):
        self.imports += paths
        return [Clip(p) for p in paths]

    def AppendToTimeline(self, infos):
        info = infos[0] if isinstance(infos[0], dict) else {"mediaPoolItem": infos[0]}
        with open(info["mediaPoolItem"].path) as f:
            times = [int(h) * 3600 + int(s) for h, s in re.findall(r"(\d\d):00:(\d\d),000 -->", f.read())]
        self.timeline.tracks["subtitle"][-1] += [Item(s) for s in self.place(times, info.get("recordFrame"))]


class AddTranscript(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.folder = self.dir.name
        for name, text in (("t.srt", SRT), ("t_tc.srt", TIMECODED), ("session.json", json.dumps({"tracks": []}))):
            with open(os.path.join(self.folder, name), "w") as f:
                f.write(text)
        self.track = {"name": "Transcript: Mic", "file": "t.srt", "timecodeFile": "t_tc.srt"}

    def tearDown(self):
        self.dir.cleanup()

    def run_with(self, place):
        tl = Timeline([])
        log = []
        ok = transcript.add_transcript(tl, Pool(tl, place), self.folder, self.track, START, 30.0, log.append)
        return ok, [i.start for i in tl.tracks["subtitle"][0]], log

    def test_every_plausible_placement_ends_up_right(self):
        right = [START + 60, START + 150]
        behaviours = {
            "file offset kept": lambda t, at: [(at if at is not None else 0) + s * 30 for s in t],
            "first caption at the record frame": lambda t, at: [(at if at is not None else 0) + (s - t[0]) * 30 for s in t],
            "always by timecode": lambda t, at: [s * 30 for s in t],
            "always from the timeline start": lambda t, at: [START + s * 30 for s in t],
        }
        for name, place in behaviours.items():
            with self.subTest(name):
                ok, starts, _ = self.run_with(place)
                self.assertTrue(ok)
                self.assertEqual(starts, right)

    def test_wrong_placement_is_removed_and_explained(self):
        ok, starts, log = self.run_with(lambda t, at: [7 for _ in t])
        self.assertFalse(ok)
        self.assertEqual(starts, [])
        self.assertIn("t.srt", log[-1])

    def test_finds_where_the_recording_starts(self):
        clip = Clip(os.path.join(self.folder, "screen.mov"))
        tl = Timeline([Item(START + 100, clip, left=100), Item(START + 400, clip, left=400), Item(0, Clip("/elsewhere/x.mov")), Item(5)])
        (folder, _, start), = transcript.find_recordings(tl)
        self.assertEqual((folder, start), (self.folder, START))

    def test_empty_transcript_adds_no_track(self):
        open(os.path.join(self.folder, "t.srt"), "w").close()
        tl = Timeline([])
        self.assertTrue(transcript.add_transcript(tl, None, self.folder, self.track, START, 30.0, lambda m: None))
        self.assertEqual(tl.tracks["subtitle"], [])

    def test_rates(self):
        self.assertAlmostEqual(transcript.parse_rate("29.97"), 30000 / 1001)
        self.assertAlmostEqual(transcript.parse_rate("23.976"), 24000 / 1001)
        self.assertEqual(transcript.parse_rate(25.0), 25)
        self.assertEqual(transcript.parse_rate("30 DF"), 30)


if __name__ == "__main__":
    unittest.main()
