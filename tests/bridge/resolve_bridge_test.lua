-- Run from the repository root with Lua 5.1. Only Resolve and pipe I/O are simulated.
local file = assert(io.open("src/ResolveDuck.App/Resolve/ResolveDuck.lua", "r"))
local source = file:read("*a"):gsub("__RESOLVEDUCK_PIPES__", "fixture"):gsub("__RESOLVEDUCK_CHANNEL__", "menu")
file:close()

local passed = 0
local function scenario(name, inputs, expected, use_global, late_start)
    local output = {}
    local console = {}
    local handshake = false
    local connected = false
    local sleeps = 0
    local closed = 0
    local active_call
    local exceptions = 0
    local sample = 0
    local setting_reads = 0
    local calls = {}
    local function current() return inputs[sample] end

    local timeline = {
        GetUniqueId = function() return current().timeline or "timeline-a" end,
        GetSetting = function(_, key)
            assert(key == "timelineFrameRate")
            setting_reads = setting_reads + 1
            return current().rate
        end,
        GetCurrentTimecode = function()
            if current().api_error then error("temporary Resolve failure") end
            return current().tc
        end
    }
    local project = {
        GetUniqueId = function() return current().project or "project-a" end,
        GetCurrentTimeline = function()
            if not current().no_timeline then return timeline end
        end,
        GetSetting = function(_, key)
            assert(key == "timelineFrameRate")
            return "24"
        end
    }
    local manager = {
        GetCurrentProject = function()
            if not current().no_project then return project end
        end
    }
    local mock_resolve = {
        GetCurrentPage = function() return current().page or "edit" end,
        GetProjectManager = function() return manager end
    }

    local function close() closed = closed + 1 end
    local function unbuffered(_, mode) assert(mode == "no") end
    local pipes = {
        ["\\\\.\\pipe\\fixture-samples"] = {
            open_mode = "r+b", setvbuf = unbuffered, close = close,
            write = function(self, line)
                if line == "HELLO\tRD2\tmenu\n" then
                    handshake = true
                    return self
                end
                if line:match("^PONG\t%d+\n$") then
                    assert(line == "PONG\t" .. sample .. "\n")
                    return self
                end
                local started = line:match("^BEGIN\t(%a+)\n$")
                local finished = line:match("^END\t(%a+)\n$")
                local failed = line:match("^ERR\t(%a+)\t[^\n]+\n$")
                if started then
                    assert(not active_call)
                    active_call = started
                    calls[sample][#calls[sample] + 1] = started
                elseif finished or failed then
                    assert(finished == active_call or failed == active_call)
                    if failed then
                        assert(failed == "GetCurrentTimecode")
                        exceptions = exceptions + 1
                    end
                    active_call = nil
                else
                    assert(not active_call)
                    local result = line:match("^RESULT\t" .. sample .. "\t(.+)\n$")
                    assert(result, line)
                    output[#output + 1] = result
                end
                return self
            end
        },
        ["\\\\.\\pipe\\fixture-commands"] = {
            open_mode = "rb", setvbuf = unbuffered, close = close,
            read = function(_, count)
                assert(count == "*l" and handshake)
                if not connected then
                    connected = true
                    return "READY\tRD2"
                end
                sample = sample + 1
                if sample <= #inputs then
                    calls[sample] = {}
                    return (inputs[sample].kind or "S") .. "\t" .. sample
                end
            end
        }
    }

    local environment = setmetatable({
        resolve = use_global and mock_resolve or nil,
        bmd = {
            scriptapp = function(root)
                assert(root == "Resolve" and not use_global)
                if not current().unavailable then return mock_resolve end
            end
        },
        io = {
            open = function(path, mode)
                if closed == 2 or (late_start and sleeps == 0) then
                    return nil, "simulated endpoint unavailable", 2
                end
                local pipe = assert(pipes[path], path)
                assert(mode == pipe.open_mode)
                return pipe
            end
        },
        os = {
            execute = function(command)
                assert(command:find("127.0.0.1", 1, true))
                sleeps = sleeps + 1
            end
        },
        print = function(message) console[#console + 1] = message end
    }, { __index = _G })

    local script = assert(loadstring(source, "@ResolveDuck.lua"))
    setfenv(script, environment)()
    assert(#output == #expected, name .. ": unexpected record count")
    for i, record in ipairs(expected) do
        assert(output[i] == record, name .. ": expected " .. record .. " but got " .. output[i])
    end
    assert(closed == 2, name .. ": connections did not close")
    assert(handshake and connected and sleeps >= 17)
    assert(table.concat(console, "\n"):find("handshake accepted", 1, true))
    if late_start then assert(console[1]:find("errno 2", 1, true)) end
    local expected_errors = 0
    for _, input in ipairs(inputs) do
        if input.api_error then expected_errors = expected_errors + 1 end
    end
    assert(exceptions == expected_errors, name .. ": unexpected API exception count")
    passed = passed + 1
    print("PASS " .. name)
    return setting_reads, calls
end

assert(scenario("Read-only timecodes and timeline scope", {
    { tc = "01:00:00:00" },
    { tc = "01:00:00:01" },
    { tc = "02:00:00;02", timeline = "timeline-b", rate = "29.97 DF", page = "cut" },
    { tc = "01:00:00:00", project = "project-b" }
}, {
    "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:00",
    "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:01",
    "TC\tproject-a\ttimeline-b\tcut\t29.97 DF\t02:00:00;02",
    "TC\tproject-b\ttimeline-a\tedit\t24\t01:00:00:00"
}, true, true) == 3)

scenario("External binding, missing timeline, unreadable pages and recovery", {
    { unavailable = true },
    { no_project = true },
    { no_timeline = true },
    { page = "fusion" },
    { api_error = true },
    { tc = "01:00:00:18", rate = "25", page = "color" }
}, {
    "NO_RESOLVE", "NO_TIMELINE", "NO_TIMELINE", "PAGE", "READ_ERROR",
    "TC\tproject-a\ttimeline-a\tcolor\t25\t01:00:00:18"
})

local diagnostic_rate_reads, diagnostic_calls = scenario("Native diagnostic caches scope and reads only timecode", {
    { kind = "T", tc = "01:00:00:01", rate = "24" },
    { kind = "T", tc = "01:00:00:02", project = "project-b", timeline = "timeline-b", page = "cut", rate = "25" },
    { kind = "T" },
    { kind = "T", tc = "01:00:00:03" },
    { kind = "T", api_error = true },
    { kind = "T", tc = "02:00:00:00", timeline = "timeline-b", rate = "25" }
}, {
    "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:01",
    "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:02",
    "READ_ERROR",
    "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:03",
    "READ_ERROR",
    "TC\tproject-a\ttimeline-b\tedit\t25\t02:00:00:00"
})
assert(diagnostic_rate_reads == 2)
local bind_calls = "ScriptApp,GetProjectManager,GetCurrentProject,GetCurrentTimeline,GetCurrentPage,GetProjectId,GetTimelineId,GetTimelineRate,GetCurrentTimecode"
assert(table.concat(diagnostic_calls[1], ",") == bind_calls)
for index = 2, 5 do
    assert(table.concat(diagnostic_calls[index], ",") == "GetCurrentTimecode")
end
assert(table.concat(diagnostic_calls[6], ",") == bind_calls)

print(passed .. " Lua bridge scenarios passed")
