--[[
ScreenRecorder – Circle Cameras  (DaVinci Resolve script)

Gives every camera placed by timeline.otio the usual Fusion circle: an Ellipse mask on the clip's MediaIn.

Run from  Workspace > Scripts > ScreenRecorder Circle Cameras  after importing timeline.otio. (A timeline file can't
carry Fusion compositions, so they are added here.) Lua, because Resolve 21.1 Free no longer runs Python scripts.

Clips that already have a Fusion composition, and cameras left at full frame, are not touched; running it again is safe.
]]

-- The recorder names camera files "camera-1_<device>.mov".
local function isCamera(path)
  local name = tostring(path or ""):match("([^/\\]+)$")
  return name ~= nil and name:match("^camera%-%d+_") ~= nil
end

-- Largest circle in the picture. Fusion measures both ellipse axes in picture widths, so equal numbers make a circle.
local function ellipseSize(resolution)
  local w, h = tostring(resolution or ""):match("(%d+)%s*x%s*(%d+)")
  w, h = tonumber(w), tonumber(h)
  if not w or not h or w == 0 or h == 0 then return nil end
  return math.min(w, h) / w
end

local function addCircle(item, size)
  local comp = item:AddFusionComp()
  if not comp then return false, "Resolve didn't add a Fusion composition" end
  local mediaIn, mediaOut = comp:FindTool("MediaIn1"), comp:FindTool("MediaOut1")
  if not mediaIn or not mediaOut then return false, "its Fusion composition has no MediaIn1/MediaOut1" end
  local ellipse = comp:AddTool("EllipseMask", 0, -1)
  if not ellipse then return false, "Fusion didn't add an Ellipse" end

  -- Don't wrap this in comp:Lock(): values set under a lock can be missing from the render.
  ellipse:SetInput("Width", size)
  ellipse:SetInput("Height", size)
  mediaOut:ConnectInput("Input", mediaIn)
  mediaIn:ConnectInput("EffectMask", ellipse)
  return true
end

local function run(resolve, log)
  local project = resolve and resolve:GetProjectManager():GetCurrentProject()
  local timeline = project and project:GetCurrentTimeline()
  if not timeline then
    log("Import a recording's timeline.otio first (File > Import > Timeline) and open it.")
    return 0
  end

  local cameras, added = 0, 0
  for track = 1, timeline:GetTrackCount("video") do
    for _, item in ipairs(timeline:GetItemListInTrack("video", track) or {}) do
      local clip = item:GetMediaPoolItem()
      if clip and isCamera(clip:GetClipProperty("File Path")) then
        cameras = cameras + 1
        local name = item:GetName()
        local size = ellipseSize(clip:GetClipProperty("Resolution"))
        if (item:GetFusionCompCount() or 0) > 0 then
          log(name .. ": already has a Fusion composition, left alone.")
        elseif tonumber(item:GetProperty("ZoomX")) == 1 then
          log(name .. ": fills the frame, left alone. Shrink it (Inspector > Zoom) and run this again for a circle.")
        elseif not size then
          log(name .. ": unknown picture size, left alone.")
        else
          local ok, problem = addCircle(item, size)
          if ok then
            added = added + 1
            log(name .. ": circle added.")
          else
            log(name .. ": " .. problem .. ".")
          end
        end
      end
    end
  end
  if cameras == 0 then log("No ScreenRecorder cameras (camera-1_….mov) on this timeline.") end
  return added
end

if SCREENRECORDER_TEST then return { run = run, isCamera = isCamera, ellipseSize = ellipseSize } end

local app = resolve or (Resolve and Resolve()) or (fusion and fusion.GetResolve and fusion:GetResolve())
run(app, function(text) print("ScreenRecorder: " .. text) end)
