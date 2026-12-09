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

local function read_timeline()
    if not resolveApp then
        resolveApp = bmd.scriptapp("Resolve")
        if not resolveApp then
            return "NO_RESOLVE"
        end
    end

    projectManager = projectManager or resolveApp:GetProjectManager()
    local project = projectManager and projectManager:GetCurrentProject()
    local timeline = project and project:GetCurrentTimeline()
    if not timeline then
        return "NO_TIMELINE"
    end

    local page = resolveApp:GetCurrentPage()
    if not pages[page] then
        return "PAGE"
    end

    local projectId = project:GetUniqueId()
    local timelineId = timeline:GetUniqueId()
    if not projectId or not timelineId then
        return "READ_ERROR"
    end

    sampleNumber = sampleNumber + 1
    if projectId ~= previousProject or timelineId ~= previousTimeline or sampleNumber >= nextRateRead then
        rate = timeline:GetSetting("timelineFrameRate")
        if not rate or rate == "" then
            rate = project:GetSetting("timelineFrameRate")
        end
        previousProject, previousTimeline = projectId, timelineId
        nextRateRead = sampleNumber + 40
    end

    local timecode = timeline:GetCurrentTimecode()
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
