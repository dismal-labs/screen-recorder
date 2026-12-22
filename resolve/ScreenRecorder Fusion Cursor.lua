--[[
ScreenRecorder – Fusion Cursor  (DaVinci Resolve script)

Adds the recorded mouse as its own track: a Fusion shape whose position is animated with ordinary keyframes.

Run from  Workspace > Scripts > ScreenRecorder Fusion Cursor  after importing timeline.otio and before cutting. It needs
the recording's cursor.comp (in the recorder: Mouse > Format > Fusion composition) next to screen.mov.

The new clip is the screen recording once more, with a Fusion composition that draws only the cursor. That gives it the
right length, size and timecode, and it can be cut together with the screen. Running the script again is safe.
Lua, because Resolve 21.1 Free no longer runs Python scripts.
]]

local TRACK_NAME = "Cursor"

-- "C:\rec\20261222_101500_screen.mov" -> "C:\rec\20261222_101500_", the start of every file name of the take.
local function takeOf(path, file)
  return tostring(path or ""):match("^(.*)" .. file .. "%.%w+$")
end

local function pathOf(item)
  local clip = item:GetMediaPoolItem()
  return clip and clip:GetClipProperty("File Path")
end

local function readFile(path)
  local f = io.open(path, "rb")
  if not f then return nil end
  local text = f:read("*a")
  f:close()
  return text
end

local function isFusionCursor(item)
  for i = 1, item:GetFusionCompCount() or 0 do
    local comp = item:GetFusionCompByIndex(i)
    if comp and comp:FindTool("CursorPosition") then return true end
  end
  return false
end

-- Adds an empty track directly above `below`. Versions that can't insert put it on top, which works too.
local function addTrack(timeline, below)
  local count = timeline:GetTrackCount("video")
  local added
  if below < count then added = timeline:AddTrack("video", { index = below + 1 }) else added = timeline:AddTrack("video") end
  if not added or timeline:GetTrackCount("video") ~= count + 1 then return nil end
  local index = below + 1
  if #(timeline:GetItemListInTrack("video", index) or {}) > 0 then index = count + 1 end
  timeline:SetTrackName("video", index, TRACK_NAME)
  return index
end

local function addCursor(project, timeline, screen, compPath)
  local track = addTrack(timeline, screen.track)
  if not track then return false, "Resolve didn't add a video track" end
  local placed = project:GetMediaPool():AppendToTimeline({ {
    mediaPoolItem = screen.item:GetMediaPoolItem(), mediaType = 1, trackIndex = track,
    startFrame = 0, endFrame = screen.item:GetDuration(), recordFrame = screen.item:GetStart(),
  } })
  local item = type(placed) == "table" and placed[1]
  local problem
  if not item then
    problem = "Resolve didn't add the clip"
  elseif item:GetStart() ~= screen.item:GetStart() then
    problem = "Resolve put the clip in the wrong place"
  else
    item:ImportFusionComp(compPath)
    if isFusionCursor(item) then return true, nil, math.abs(item:GetDuration() - screen.item:GetDuration()) end
    problem = "Resolve didn't import the Fusion composition"
  end
  -- Without its composition the clip is a second screen recording: don't leave it behind.
  if item then timeline:DeleteClips({ item }) end
  timeline:DeleteTrack("video", track)
  return false, problem
end

local function run(resolve, log)
  local project = resolve and resolve:GetProjectManager():GetCurrentProject()
  local timeline = project and project:GetCurrentTimeline()
  if not timeline then
    log("Import a recording's timeline.otio first (File > Import > Timeline) and open it.")
    return 0
  end

  local screens, pieces, done, videos = {}, {}, {}, {}
  for track = 1, timeline:GetTrackCount("video") do
    for _, item in ipairs(timeline:GetItemListInTrack("video", track) or {}) do
      local path = pathOf(item)
      local take, video = takeOf(path, "screen"), takeOf(path, "cursor%-overlay")
      if take and isFusionCursor(item) then
        done[take] = true
      elseif take then
        pieces[take] = (pieces[take] or 0) + 1
        table.insert(screens, 1, { item = item, track = track, take = take }) -- top first: new tracks move the ones above
      elseif video then
        videos[video] = videos[video] or {}
        table.insert(videos[video], item)
      end
    end
  end
  if #screens == 0 then log("No ScreenRecorder screen recording (…screen.mov) on this timeline.") end

  local timelineRate = tonumber(tostring(timeline:GetSetting("timelineFrameRate")):match("[%d.]+"))
  local added, reported = 0, {}
  for _, screen in ipairs(screens) do
    local compPath, name = screen.take .. "cursor.comp", screen.item:GetName()
    local text = readFile(compPath)
    local rate = text and tonumber(text:match("Rate = ([%d.]+)"))
    if reported[screen.take] then
      -- another piece of a take that was already explained
    elseif done[screen.take] then
      log(name .. ": already has a Fusion cursor. To replace it, delete its clip and run this again.")
    elseif not text then
      log(name .. ": " .. compPath .. " not found. In the recorder, choose Mouse > Format > Fusion composition, then \"Create for an older recording\".")
    elseif pieces[screen.take] > 1 or (screen.item:GetLeftOffset() or 0) > 0 then
      log(name .. ": already cut. Run this on the imported timeline before cutting, then cut both tracks together.")
    elseif rate and timelineRate and math.abs(rate - timelineRate) > 0.01 then
      log(string.format("%s: recorded at %s fps, but the timeline runs at %s fps, so the keyframes wouldn't line up.", name, rate, timelineRate))
    else
      local ok, problem, difference = addCursor(project, timeline, screen, compPath)
      if ok then
        added = added + 1
        log(name .. ": Fusion cursor added." .. (difference > 0 and string.format(" It is %d frame(s) off the screen's length.", difference) or ""))
        for _, item in ipairs(videos[screen.take] or {}) do
          item:SetClipEnabled(false)
          log(name .. ": the cursor video is now disabled, so there is only one cursor.")
        end
      else
        log(name .. ": " .. problem .. ".")
      end
    end
    reported[screen.take] = true
  end
  return added
end

if SCREENRECORDER_TEST then return { run = run, takeOf = takeOf } end

local app = resolve or (Resolve and Resolve()) or (fusion and fusion.GetResolve and fusion:GetResolve())
run(app, function(text) print("ScreenRecorder: " .. text) end)
