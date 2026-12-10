-- This script reads playback position only. Start it from Resolve's Workspace > Scripts menu.
local prefix = "__RESOLVEDUCK_PIPES__"
local channel = "__RESOLVEDUCK_CHANNEL__"
local protocol = "RD2"
local pipe = "\\\\.\\pipe\\" .. prefix
local samples

-- Reopening after EOF also handles a brief app restart or a mode switch. Windows
-- ping provides a sleep on stock Lua 5.1, which has no portable sleep function.
-- It sends only to loopback, between failed connection attempts, never during sampling.
local function retry_delay()
    os.execute('ping -4 -n 2 -w 250 127.0.0.1 >nul 2>&1')
end

local function open_stream(side, mode)
    local stream, reason, errno = io.open(pipe .. side, mode)
    if not stream then
        return nil, side .. ": " .. tostring(reason) .. " (errno " .. tostring(errno) .. ")"
    end
    stream:setvbuf("no")
    return stream
end

local function connect()
    local replies, failure = open_stream("-samples", "r+b")
    if not replies then return nil, nil, failure end
    local commands
    commands, failure = open_stream("-commands", "rb")
    if not commands then
        replies:close()
        return nil, nil, failure
    end
    if not replies:write("HELLO\t" .. protocol .. "\t" .. channel .. "\n") or
        commands:read("*l") ~= "READY\t" .. protocol then
        commands:close()
        replies:close()
        return nil, nil, "The app did not accept the " .. protocol .. " handshake. Reinstall the script from this ResolveDuck build."
    end
    return commands, replies
end

local pages = { cut = true, edit = true, color = true, fairlight = true, deliver = true }
local resolveApp = resolve
local projectManager
local previousProject, previousTimeline, rate
local nextRateRead = 0
local sampleNumber = 0
local diagnosticTimeline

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

local function bind_timeline()
    if not resolveApp then
        resolveApp = call("ScriptApp", function() return bmd.scriptapp("Resolve") end)
        if not resolveApp then
            return nil, "NO_RESOLVE"
        end
    end

    projectManager = projectManager or call("GetProjectManager", function() return resolveApp:GetProjectManager() end)
    local project = projectManager and call("GetCurrentProject", function() return projectManager:GetCurrentProject() end)
    local timeline = project and call("GetCurrentTimeline", function() return project:GetCurrentTimeline() end)
    if not timeline then
        return nil, "NO_TIMELINE"
    end

    local page = call("GetCurrentPage", function() return resolveApp:GetCurrentPage() end)
    if not pages[page] then
        return nil, "PAGE"
    end

    local projectId = call("GetProjectId", function() return project:GetUniqueId() end)
    local timelineId = call("GetTimelineId", function() return timeline:GetUniqueId() end)
    if not projectId or not timelineId then
        return nil, "READ_ERROR"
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

    if not rate or rate == "" then
        return nil, "READ_ERROR"
    end
    return { handle = timeline, context = table.concat({"TC", projectId, timelineId, page, rate}, "\t") }
end

local function read_timeline(use_cached_timeline)
    if not use_cached_timeline then
        diagnosticTimeline = nil
    end

    local binding = diagnosticTimeline
    if not binding then
        local failure
        binding, failure = bind_timeline()
        if not binding then
            return failure
        end
    end

    -- Keep the reference and its metadata fixed for the native timing trial.
    -- Checking the active timeline again would mix API calls into the measurement.
    diagnosticTimeline = use_cached_timeline and binding or nil
    local timecode = call("GetCurrentTimecode", function() return binding.handle:GetCurrentTimecode() end)
    if not timecode or timecode == "" then
        return "READ_ERROR"
    end

    return binding.context .. "\t" .. timecode
end

local function serve(commands)
    while true do
        local request = commands:read("*l")
        local kind, sequence
        if request then
            kind, sequence = request:match("^([ST])\t(%d+)$")
        end
        if not sequence or not samples:write("PONG\t" .. sequence .. "\n") then
            return
        end
        local ok, line = pcall(read_timeline, kind == "T")
        if not ok then
            resolveApp, projectManager, diagnosticTimeline = nil, nil, nil
            nextRateRead = 0
            line = "READ_ERROR"
        end
        if not samples:write("RESULT\t" .. sequence .. "\t" .. line .. "\n") then
            return
        end
    end
end

local failures = 0
while failures < 18 do
    local commands, replies, failure = connect()
    if commands then
        samples = replies
        resolveApp, projectManager, diagnosticTimeline = resolve, nil, nil
        nextRateRead = 0
        failures = 0
        print("ResolveDuck: " .. channel .. " handshake accepted (" .. protocol .. ").")
        serve(commands)
        commands:close()
        samples:close()
    else
        failures = failures + 1
        if failures == 1 or failures == 18 then
            print("ResolveDuck [" .. channel .. "]: " .. failure)
            print("Select Workspace script or Hybrid for the menu worker. Run Resolve and ResolveDuck as the same Windows user and elevation. If ResolveDuck already shows a Workspace handshake, a worker is already running.")
        end
    end
    if failures < 18 then retry_delay() end
end
