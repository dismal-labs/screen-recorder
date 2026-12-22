"""Runs the Lua script against a stand-in for Resolve's API. Needs lupa (pip install lupa); skipped without it."""
import os
import tempfile
import unittest

try:
    from lupa import LuaRuntime
except ImportError:
    LuaRuntime = None

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "ScreenRecorder Fusion Cursor.lua")

FAKE = r"""
function Clip(path) return { GetClipProperty = function(_, k) return k == "File Path" and path or nil end } end
function Item(clip, start, duration, left)
  local item = { enabled = true, comps = {}, start = start, duration = duration }
  function item:GetMediaPoolItem() return clip end
  function item:GetName() return "clip" end
  function item:GetStart() return self.start end
  function item:GetDuration() return self.duration end
  function item:GetLeftOffset() return left or 0 end
  function item:SetClipEnabled(on) self.enabled = on end
  function item:GetFusionCompCount() return #self.comps end
  function item:GetFusionCompByIndex(i) return self.comps[i] end
  function item:ImportFusionComp(path)
    if broken then return nil end
    self.imported = path
    self.comps[1] = { FindTool = function(_, n) return n == "CursorPosition" and {} or nil end }
    return self.comps[1]
  end
  return item
end
-- canInsert: whether this version knows AddTrack's index option
function App(tracks, rate, canInsert)
  local names = {}
  local timeline = {}
  function timeline:GetTrackCount() return #tracks end
  function timeline:GetItemListInTrack(_, i) return tracks[i] end
  function timeline:GetSetting() return rate end
  function timeline:AddTrack(_, options)
    table.insert(tracks, canInsert and options and options.index or #tracks + 1, {})
    return true
  end
  function timeline:SetTrackName(_, i, name) tracks[i].name = name end
  function timeline:DeleteTrack(_, i) table.remove(tracks, i) return true end
  function timeline:DeleteClips(items)
    for _, t in ipairs(tracks) do for i = #t, 1, -1 do if t[i] == items[1] then table.remove(t, i) end end end
  end
  local pool = { AppendToTimeline = function(_, infos)
    local c = infos[1]
    assert(c.mediaType == 1)
    local item = Item(c.mediaPoolItem, c.recordFrame, c.endFrame - c.startFrame)
    table.insert(tracks[c.trackIndex], item)
    return { item }
  end }
  local project = { GetCurrentTimeline = function() return timeline end, GetMediaPool = function() return pool end }
  return { GetProjectManager = function() return { GetCurrentProject = function() return project end } end }
end
"""


@unittest.skipIf(LuaRuntime is None, "lupa is not installed")
class FusionCursor(unittest.TestCase):
    def setUp(self):
        self.lua = LuaRuntime(unpack_returned_tuples=True)
        self.lua.execute(FAKE)
        g = self.lua.globals()
        g.SCREENRECORDER_TEST = True
        with open(SCRIPT, encoding="utf-8") as f:
            g.script = self.lua.execute(f.read())
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        g.take = os.path.join(tmp.name, "20261222_101500_")
        with open(g.take + "cursor.comp", "w") as f:
            f.write("Composition { Prefs = { Comp = { FrameFormat = { Rate = 60, }, }, }, }")
        self.log = []
        g.log = self.log.append
        self.lua.execute("""
            screen = Item(Clip(take .. "screen.mov"), 216000, 600)
            video = Item(Clip(take .. "cursor-overlay.mov"), 216000, 600)
            camera = Item(Clip(take .. "camera-1_Cam.mov"), 216000, 600)
        """)

    def test_adds_one_clip_above_the_screen_and_only_once(self):
        self.lua.execute("""
            tracks = { { screen }, { video }, { camera } }
            app = App(tracks, "60", true)
            first, second = script.run(app, log), script.run(app, log)
            cursor = tracks[2][1]
        """)
        g = self.lua.globals()
        self.assertEqual((g.first, g.second, len(g.tracks), g.tracks[2].name), (1, 0, 4, "Cursor"))
        self.assertEqual((g.cursor.start, g.cursor.duration, g.cursor.imported), (216000, 600, g.take + "cursor.comp"))
        self.assertEqual((g.screen.enabled, g.video.enabled, g.camera.enabled), (True, False, True))

    def test_versions_that_cannot_insert_a_track_use_the_top(self):
        self.lua.execute("""
            tracks = { { screen }, { camera } }
            added = script.run(App(tracks, 60, false), log)
        """)
        g = self.lua.globals()
        self.assertEqual((g.added, len(g.tracks), g.tracks[3].name, len(g.tracks[2])), (1, 3, "Cursor", 1))

    def test_a_failed_import_leaves_nothing_behind(self):
        self.lua.execute("""
            broken = true
            tracks = { { screen }, { video } }
            added = script.run(App(tracks, "60", true), log)
        """)
        g = self.lua.globals()
        self.assertEqual((g.added, len(g.tracks), g.video.enabled), (0, 2, True))
        self.assertIn("didn't import", self.log[-1])

    def refuses(self, tracks, rate, message):
        self.log.clear()
        g = self.lua.globals()
        self.lua.execute(f"tracks = {tracks}; before = #tracks; added = script.run(App(tracks, '{rate}', true), log)")
        self.assertEqual((g.added, len(g.tracks)), (0, g.before))
        self.assertEqual(len(self.log), 1)
        self.assertIn(message, self.log[0])

    def test_refuses_what_would_not_line_up(self):
        self.refuses("{ { screen } }", "30", "60 fps")
        self.refuses("{ { screen, Item(screen:GetMediaPoolItem(), 216700, 50, 700) } }", "60", "already cut")
        self.refuses("{ { Item(screen:GetMediaPoolItem(), 216000, 50, 10) } }", "60", "already cut")
        self.refuses("{ { Item(Clip('/elsewhere/screen.mov'), 0, 50) } }", "60", "not found")
        self.refuses("{ { camera } }", "60", "No ScreenRecorder")

    def test_takes(self):
        take = self.lua.globals().script.takeOf
        self.assertEqual(take("C:\\rec\\20261222_101500_screen.mov", "screen"), "C:\\rec\\20261222_101500_")
        self.assertEqual(take("/rec/screen.mkv", "screen"), "/rec/")  # recordings from before 0.4.1
        self.assertIsNone(take(None, "screen"))


if __name__ == "__main__":
    unittest.main()
