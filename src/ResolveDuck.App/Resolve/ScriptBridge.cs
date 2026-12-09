using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

internal sealed class ScriptBridge(string name, string prefix, Func<bool> selected, Action<string> log)
{
    internal sealed record Reading(BridgeSample Sample, TimeSpan At, TimeSpan Latency, string Raw);
    internal sealed record Request(TimeSpan Started, string Method, TimeSpan MethodStarted);
    private static readonly byte[] SampleCommand = [(byte)'s'];
    internal static readonly TimeSpan ResponseBudget = TimeSpan.FromMilliseconds(120);

    private Reading? _latest;
    private Request? _pending;
    private bool _connected;
    private string _timings = "";
    internal string Name => name;
    internal Reading? Latest => Volatile.Read(ref _latest);
    internal Request? Pending => Volatile.Read(ref _pending);
    internal bool Connected => Volatile.Read(ref _connected);
    internal string Timings => Volatile.Read(ref _timings);

    internal async Task RunAsync(CancellationToken stop)
    {
        var generation = 0L;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var commands = Open("-commands", PipeDirection.Out);
                using var samples = Open("-samples", PipeDirection.InOut);
                using var connectionDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var commandsReady = commands.WaitForConnectionAsync(connectionDeadline.Token);
                var samplesReady = samples.WaitForConnectionAsync(connectionDeadline.Token);
                await Task.WhenAny(commandsReady, samplesReady).ConfigureAwait(false);
                connectionDeadline.CancelAfter(1_000);
                await Task.WhenAll(commandsReady, samplesReady).ConfigureAwait(false);

                var context = $"{prefix}/{++generation}";
                Volatile.Write(ref _connected, true);
                log($"{name} scripting worker connected");
                using var reader = new StreamReader(samples, Encoding.UTF8, false, 512, leaveOpen: true);
                while (!stop.IsCancellationRequested)
                {
                    var started = Clock.Now;
                    Volatile.Write(ref _pending, new Request(started, "timeline sample", started));
                    await commands.WriteAsync(SampleCommand, stop).ConfigureAwait(false);

                    // Keep this one read alive through a busy period. Cancelling it on the
                    // response budget would also discard the first sample after playback.
                    var response = ReadResponseAsync(reader, context, started, stop);
                    var elapsed = Clock.Now - started;
                    if (await Task.WhenAny(response, Task.Delay(
                        elapsed < ResponseBudget ? ResponseBudget - elapsed : TimeSpan.Zero, stop))
                        .ConfigureAwait(false) != response && !stop.IsCancellationRequested)
                    {
                        var pending = Pending;
                        log($"{name} API soft timeout · {pending?.Method ?? "timeline sample"}" +
                            $" · {Clock.Now.Subtract(started).TotalMilliseconds:F0} ms elapsed");
                    }

                    var reading = await response.ConfigureAwait(false);
                    if (reading is null)
                    {
                        break;
                    }

                    Volatile.Write(ref _latest, reading);
                    Volatile.Write(ref _pending, null);
                    if (reading.Latency >= ResponseBudget)
                    {
                        log($"{name} API responded after {reading.Latency.TotalMilliseconds:F0} ms");
                    }

                    var spacing = selected() && reading.Sample.Point is not null ? 20 : 200;
                    var remaining = TimeSpan.FromMilliseconds(spacing) - (Clock.Now - started);
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, stop).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                log($"{name} scripting connection ended ({error.GetType().Name})");
            }
            finally
            {
                Volatile.Write(ref _connected, false);
                Volatile.Write(ref _latest, null);
                Volatile.Write(ref _pending, null);
                Volatile.Write(ref _timings, "");
            }

            await Task.Delay(250, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<Reading?> ReadResponseAsync(StreamReader reader, string context,
        TimeSpan started, CancellationToken stop)
    {
        List<string> timings = [];
        while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
        {
            var now = Clock.Now;
            var fields = line.Split('\t', 3);
            if (fields.Length >= 2 && fields[1].Length <= 32 && fields[1].All(char.IsAsciiLetter))
            {
                var method = fields[1];
                switch (fields[0])
                {
                    case "BEGIN":
                        Volatile.Write(ref _pending, new Request(started, method, now));
                        continue;
                    case "END" or "ERR":
                        if (Pending is { } pending && method == pending.Method)
                        {
                            var duration = (now - pending.MethodStarted).TotalMilliseconds;
                            timings.Add($"{method} {duration:F1} ms");
                            if (fields[0] == "ERR")
                            {
                                log($"{name} API exception · {method} · {duration:F1} ms · {fields.ElementAtOrDefault(2)}");
                            }
                        }

                        continue;
                }
            }

            Volatile.Write(ref _timings, string.Join(" / ", timings));
            return new Reading(BridgeProtocol.Read(line, context), now, now - started, line);
        }

        return null;
    }

    internal static string ScriptWithPrefix(string pipePrefix)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ResolveDuck.App.Resolve.ResolveDuck.lua")
            ?? throw new InvalidOperationException("Resolve script resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("__RESOLVEDUCK_PIPES__", pipePrefix, StringComparison.Ordinal);
    }

    private NamedPipeServerStream Open(string suffix, PipeDirection direction) =>
        new(prefix + suffix, direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1_024, 1_024);
}

internal static class Clock
{
    private static readonly long Started = Stopwatch.GetTimestamp();
    internal static TimeSpan Now => Stopwatch.GetElapsedTime(Started);
}
