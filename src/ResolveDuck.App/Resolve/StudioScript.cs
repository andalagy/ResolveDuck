using System.Diagnostics;
using System.Text;

namespace ResolveDuck.App.Resolve;

internal sealed class StudioScript(string prefix, Func<bool> selected, Func<bool> listening, Func<bool> connected,
    Action<string> log)
{
    internal async Task RunAsync(CancellationToken stop)
    {
        Process? child = null;
        int? resolvePid = null;
        var retryAt = TimeSpan.Zero;
        var startedAt = TimeSpan.Zero;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (selected())
                {
                    using var resolve = FindResolve();
                    if (resolve?.Id != resolvePid || child is { HasExited: true } ||
                        (child is not null && !connected() && Clock.Now - startedAt > TimeSpan.FromSeconds(5)))
                    {
                        Stop(ref child);
                    }

                    if (child is null && resolve is not null && listening() && Clock.Now >= retryAt)
                    {
                        retryAt = Clock.Now + TimeSpan.FromSeconds(4);
                        child = await StartAsync(resolve, stop).ConfigureAwait(false);
                        startedAt = Clock.Now;
                    }

                    resolvePid = resolve?.Id;
                }
                else if (child is not null)
                {
                    Stop(ref child);
                    resolvePid = null;
                }

                await Task.Delay(650, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            Stop(ref child);
        }
    }

    private async Task<Process?> StartAsync(Process resolve, CancellationToken stop)
    {
        Process? process = null;
        try
        {
            var directory = Path.GetDirectoryName(resolve.MainModule?.FileName);
            var executable = directory is null ? "" : Path.Combine(directory, "fuscript.exe");
            if (!File.Exists(executable))
            {
                log("FuScript was not found alongside Resolve. Try the Resolve menu script.");
                return null;
            }

            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory!,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Encoding.ASCII
            };
            start.ArgumentList.Add("-i");
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not start FuScript.");
            process.OutputDataReceived += (_, output) =>
            {
                if (output.Data is { } line && line.Contains("ResolveDuck", StringComparison.Ordinal))
                {
                    log($"FuScript · {line[..Math.Min(line.Length, 350)]}");
                }
            };
            process.ErrorDataReceived += (_, output) =>
            {
                if (output.Data is { Length: > 0 } line)
                {
                    log($"FuScript error · {line[..Math.Min(line.Length, 350)]}");
                }
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Feed short ASCII lines to FuScript's Lua console so Unicode install paths and
            // console line length limits do not constrain the script. Each chunk is a Lua string.
            var script = ScriptBridge.ScriptWithPrefix(prefix, "studio");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop);
            startup.CancelAfter(2_000);
            var writer = process.StandardInput;
            await writer.WriteLineAsync("localCode = {}".AsMemory(), startup.Token).ConfigureAwait(false);
            foreach (var chunk in script.Chunk(100))
            {
                var escaped = new string(chunk).Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\"", "\\\"", StringComparison.Ordinal)
                    .Replace("\r", "\\r", StringComparison.Ordinal)
                    .Replace("\n", "\\n", StringComparison.Ordinal);
                await writer.WriteLineAsync($"table.insert(localCode, \"{escaped}\")".AsMemory(),
                    startup.Token).ConfigureAwait(false);
            }

            await writer.WriteLineAsync("assert(loadstring(table.concat(localCode)))()".AsMemory(),
                startup.Token).ConfigureAwait(false);
            await writer.FlushAsync(startup.Token).ConfigureAwait(false);
            log("Studio local scripting process started");
            return process;
        }
        catch (Exception error)
        {
            Stop(ref process);
            if (!stop.IsCancellationRequested)
            {
                log($"Could not start Studio local scripting ({error.GetType().Name})");
            }

            return null;
        }
    }

    internal static Process? FindResolve()
    {
        using var app = Process.GetCurrentProcess();
        Process? candidate = null;
        foreach (var process in Process.GetProcessesByName("Resolve"))
        {
            try
            {
                if (candidate is null && process.SessionId == app.SessionId && !process.HasExited)
                {
                    candidate = process;
                    continue;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // A process can exit between listing it and reading its session.
            }

            process.Dispose();
        }

        return candidate;
    }

    private static void Stop(ref Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It may already have closed when the pipe disconnected.
        }
        finally
        {
            process.Dispose();
            process = null;
        }
    }
}
