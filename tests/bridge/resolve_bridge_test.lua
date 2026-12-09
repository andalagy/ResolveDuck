-- Run from the repository root with Lua 5.1. Only Resolve and pipe I/O are simulated.
local file = assert(io.open("src/ResolveDuck.App/Resolve/ResolveDuck.lua", "r"))
local source = file:read("*a"):gsub("__RESOLVEDUCK_PIPES__", "fixture")
file:close()

local passed = 0
local function scenario(name, inputs, expected, use_global)
    local output = {}
    local closed = 0
    local active_call
    local exceptions = 0
    local sample = 0
    local setting_reads = 0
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
                local started = line:match("^BEGIN\t(%a+)\n$")
                local finished = line:match("^END\t(%a+)\n$")
                local failed = line:match("^ERR\t(%a+)\t[^\n]+\n$")
                if started then
                    assert(not active_call)
                    active_call = started
                elseif finished or failed then
                    assert(finished == active_call or failed == active_call)
                    if failed then
                        assert(failed == "GetCurrentTimecode")
                        exceptions = exceptions + 1
                    end
                    active_call = nil
                else
                    assert(not active_call)
                    output[#output + 1] = line
                end
                return self
            end
        },
        ["\\\\.\\pipe\\fixture-commands"] = {
            open_mode = "rb", setvbuf = unbuffered, close = close,
            read = function(_, count)
                assert(count == 1)
                sample = sample + 1
                if sample <= #inputs then return "s" end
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
                local pipe = assert(pipes[path], path)
                assert(mode == pipe.open_mode)
                return pipe
            end
        }
    }, { __index = _G })

    local script = assert(loadstring(source, "@ResolveDuck.lua"))
    setfenv(script, environment)()
    assert(#output == #expected, name .. ": unexpected record count")
    for i, record in ipairs(expected) do
        assert(output[i] == record .. "\n", name .. ": expected " .. record .. " but got " .. output[i])
    end
    assert(closed == 2, name .. ": connections did not close")
    local expected_errors = 0
    for _, input in ipairs(inputs) do
        if input.api_error then expected_errors = expected_errors + 1 end
    end
    assert(exceptions == expected_errors, name .. ": unexpected API exception count")
    passed = passed + 1
    print("PASS " .. name)
    return setting_reads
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
}, true) == 3)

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

print(passed .. " Lua bridge scenarios passed")
