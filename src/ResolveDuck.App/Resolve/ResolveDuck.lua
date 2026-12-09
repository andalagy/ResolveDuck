-- This script reads playback position only. Start it from Resolve's Workspace > Scripts menu.
local prefix = "__RESOLVEDUCK_PIPES__"
local samples = io.open("\\\\.\\pipe\\" .. prefix .. "-samples", "r+b")
if not samples then
    print("ResolveDuck: start the Windows application and select the matching detection method first.")
    return
end

local commands = io.open("\\\\.\\pipe\\" .. prefix .. "-commands", "rb")
if not commands then
    samples:close()
    print("ResolveDuck: could not open the command pipe.")
    return
end
samples:setvbuf("no")
commands:setvbuf("no")

local pages = { cut = true, edit = true, color = true, fairlight = true, deliver = true }
local resolveApp = resolve
local projectManager
local previousProject, previousTimeline, rate
local nextRateRead = 0
local sampleNumber = 0

-- Report progress before each native call so the host can identify a stalled method.
-- Measure wall time on the host. Lua os.clock reports CPU time, which is misleading here.
local function call(method, fn)
    assert(samples:write("BEGIN\t" .. method .. "\n"))
    local ok, value = pcall(fn)
    if not ok then
        local message = tostring(value):gsub("[%c]", " "):sub(1, 180)
        assert(samples:write("ERR\t" .. method .. "\t" .. message .. "\n"))
        error("Resolve API call failed", 0)
    end
    assert(samples:write("END\t" .. method .. "\n"))
    return value
end

local function read_timeline()
    if not resolveApp then
        resolveApp = call("ScriptApp", function() return bmd.scriptapp("Resolve") end)
        if not resolveApp then
            return "NO_RESOLVE"
        end
    end

    projectManager = projectManager or call("GetProjectManager", function() return resolveApp:GetProjectManager() end)
    local project = projectManager and call("GetCurrentProject", function() return projectManager:GetCurrentProject() end)
    local timeline = project and call("GetCurrentTimeline", function() return project:GetCurrentTimeline() end)
    if not timeline then
        return "NO_TIMELINE"
    end

    local page = call("GetCurrentPage", function() return resolveApp:GetCurrentPage() end)
    if not pages[page] then
        return "PAGE"
    end

    local projectId = call("GetProjectId", function() return project:GetUniqueId() end)
    local timelineId = call("GetTimelineId", function() return timeline:GetUniqueId() end)
    if not projectId or not timelineId then
        return "READ_ERROR"
    end

    sampleNumber = sampleNumber + 1
    if projectId ~= previousProject or timelineId ~= previousTimeline or sampleNumber >= nextRateRead then
        rate = call("GetTimelineRate", function() return timeline:GetSetting("timelineFrameRate") end)
        if not rate or rate == "" then
            rate = call("GetProjectRate", function() return project:GetSetting("timelineFrameRate") end)
        end
        previousProject, previousTimeline = projectId, timelineId
        nextRateRead = sampleNumber + 40
    end

    local timecode = call("GetCurrentTimecode", function() return timeline:GetCurrentTimecode() end)
    if not timecode or timecode == "" or not rate or rate == "" then
        return "READ_ERROR"
    end

    return table.concat({"TC", projectId, timelineId, page, rate, timecode}, "\t")
end

while commands:read(1) == "s" do
    local ok, line = pcall(read_timeline)
    if not ok then
        resolveApp, projectManager = nil, nil
        nextRateRead = 0
        line = "READ_ERROR"
    end
    if not samples:write(line .. "\n") then
        break
    end
end
commands:close()
samples:close()
