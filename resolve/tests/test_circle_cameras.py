"""Runs the Lua script against a stand-in for Resolve's API. Needs lupa (pip install lupa); skipped without it."""
import os
import unittest

try:
    from lupa import LuaRuntime
except ImportError:
    LuaRuntime = None

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "ScreenRecorder Circle Cameras.lua")

FAKE = r"""
function Tool(id)
  return { id = id, inputs = {},
    SetInput = function(s, k, v) s.inputs[k] = v end,
    ConnectInput = function(s, k, tool) s.inputs[k] = tool.id end }
end
function Item(path, resolution, zoom, comps)
  local item = { comps = comps or 0 }
  function item:GetMediaPoolItem()
    if not path then return nil end
    return { GetClipProperty = function(_, k) return ({ ["File Path"] = path, Resolution = resolution })[k] end }
  end
  function item:GetName() return "clip" end
  function item:GetProperty(k) return ({ ZoomX = zoom })[k] end
  function item:GetFusionCompCount() return self.comps end
  function item:AddFusionComp()
    self.comps = self.comps + 1
    self.tools = { MediaIn1 = Tool("MediaIn1"), MediaOut1 = Tool("MediaOut1") }
    return { FindTool = function(_, n) return self.tools[n] end,
             AddTool = function(_, id) self.tools[id] = Tool(id); return self.tools[id] end }
  end
  return item
end
function App(tracks)
  local timeline = { GetTrackCount = function() return #tracks end,
                     GetItemListInTrack = function(_, _, i) return tracks[i] end }
  local project = { GetCurrentTimeline = function() return tracks and timeline end }
  return { GetProjectManager = function() return { GetCurrentProject = function() return project end } end }
end
function quiet() end
"""


@unittest.skipIf(LuaRuntime is None, "lupa is not installed")
class CircleCameras(unittest.TestCase):
    def setUp(self):
        self.lua = LuaRuntime(unpack_returned_tuples=True)
        self.lua.execute(FAKE)
        self.lua.globals().SCREENRECORDER_TEST = True
        with open(SCRIPT, encoding="utf-8") as f:
            self.lua.globals().script = self.lua.execute(f.read())

    def test_masks_only_placed_cameras_and_only_once(self):
        added, again, cam, screen, full, own, title = self.lua.execute(r"""
            local cam = Item("C:\\rec\\camera-1_Cam.mov", "1920x1080", 0.25)
            local screen = Item("C:\\rec\\screen.mov", "1920x1080", 0.5)
            local full = Item("/rec/camera-2_Cam.mov", "1280x720", 1.0)
            local own = Item("/rec/camera-3_Cam.mov", "1280x720", 0.25, 1)
            local title = Item(nil, nil, 0.5)
            local app = App({ { screen }, { cam, title }, { full, own } })
            return script.run(app, quiet), script.run(app, quiet), cam, screen, full, own, title
        """)
        self.assertEqual((added, again), (1, 0))
        self.assertEqual([i.comps for i in (cam, screen, full, own, title)], [1, 0, 0, 1, 0])
        t = cam.tools
        self.assertEqual(t.MediaIn1.inputs.EffectMask, "EllipseMask")
        self.assertEqual(t.MediaOut1.inputs.Input, "MediaIn1")
        self.assertEqual((t.EllipseMask.inputs.Width, t.EllipseMask.inputs.Height), (0.5625, 0.5625))

    def test_circle_fits_the_short_side(self):
        size = self.lua.globals().script.ellipseSize
        self.assertEqual(size("640x480"), 0.75)
        self.assertEqual(size("1080x1920"), 1)
        self.assertIsNone(size(""))

    def test_camera_file_names(self):
        is_camera = self.lua.globals().script.isCamera
        self.assertTrue(is_camera("/a/camera-12_Cam.mov"))
        self.assertFalse(is_camera("/camera-1_x/screen.mov"))
        self.assertFalse(is_camera(None))


if __name__ == "__main__":
    unittest.main()
