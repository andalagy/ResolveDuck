using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

internal enum BridgePhase { Disabled, Starting, Listening, Handshake, Ready, Fault }

internal sealed class ScriptBridge(string name, string prefix, string channel, Action<string> log,
    Func<bool>? directDiagnostic = null, Func<StudioWindowSnapshot>? studioWindowState = null,
    ResolvePlaybackTrace? trace = null)
{
    internal const string Protocol = "RD2";
    internal static readonly TimeSpan ResponseBudget = TimeSpan.FromMilliseconds(120);

    internal sealed record Reading(BridgeSample Sample, TimeSpan At, TimeSpan Latency, string Raw,
        bool CachedProbe = false);
    internal sealed record Request(TimeSpan Started, string Method, TimeSpan MethodStarted, bool DirectTimecode = false);
    private sealed record Response(Reading Reading, TimeSpan? DirectTimecodeDuration);
    internal sealed record Snapshot(BridgePhase Phase, Reading? Latest = null, Request? Pending = null,
        DateTimeOffset? LastContact = null, int Timeouts = 0, string? Detail = null, string? Timings = null)
    {
        internal bool Busy(TimeSpan now) => Pending is not null && now - Pending.Started >= ResponseBudget;
    }

    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private CancellationTokenSource? _sessionLifetime;
    private bool _enabled;
    private Snapshot _snapshot = new(BridgePhase.Disabled);
    private StudioTimingComparison _studioTiming = new();

    internal string Name => name;
    internal Snapshot State => Volatile.Read(ref _snapshot);
    internal string StudioTimingComparison => Volatile.Read(ref _studioTiming).Describe();
    internal void ResetTimingComparison() => Volatile.Write(ref _studioTiming, new StudioTimingComparison());

    internal void Restart()
    {
        lock (_lifecycle)
        {
            _sessionLifetime?.Cancel();
        }
    }

    internal void Enable(bool enabled)
    {
        lock (_lifecycle)
        {
            if (_enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
            _sessionLifetime?.Cancel();
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
    }

    internal async Task RunAsync(CancellationToken stop)
    {
        var generation = 0L;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                CancellationTokenSource? lifetime;
                lock (_lifecycle)
                {
                    lifetime = _enabled ? CancellationTokenSource.CreateLinkedTokenSource(stop) : null;
                    _sessionLifetime = lifetime;
                }

                if (lifetime is null)
                {
                    Publish(state => new Snapshot(BridgePhase.Disabled, Timeouts: state.Timeouts));
                    await _changed.WaitAsync(stop).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await ListenAsync(++generation, lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or OperationCanceledException or InvalidOperationException or InvalidDataException)
                {
                    var detail = error is OperationCanceledException
                        ? $"Handshake timed out. Close older {name} workers and reinstall the current Workspace script if used."
                        : $"{error.GetType().Name} · {error.Message}";
                    Publish(state => new Snapshot(BridgePhase.Fault, LastContact: state.LastContact,
                        Timeouts: state.Timeouts, Detail: detail));
                    log($"{name} bridge · {detail}");
                    await Task.Delay(200, lifetime.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                finally
                {
                    lock (_lifecycle)
                    {
                        _sessionLifetime = null;
                        lifetime.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            Publish(state => new Snapshot(BridgePhase.Disabled, Timeouts: state.Timeouts));
        }
    }

    private async Task ListenAsync(long generation, CancellationToken stop)
    {
        Publish(state => state with { Phase = BridgePhase.Starting, Latest = null, Pending = null, Timings = null });
        using var commands = Open("-commands", PipeDirection.Out);
        using var samples = Open("-samples", PipeDirection.InOut);
        Publish(state => state with { Phase = BridgePhase.Listening });

        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var commandsReady = commands.WaitForConnectionAsync(handshake.Token);
        var samplesReady = samples.WaitForConnectionAsync(handshake.Token);
        await Task.WhenAny(commandsReady, samplesReady).ConfigureAwait(false);
        handshake.CancelAfter(TimeSpan.FromSeconds(2));
        Publish(state => state with { Phase = BridgePhase.Handshake });
        await Task.WhenAll(commandsReady, samplesReady).ConfigureAwait(false);

        using var reader = new StreamReader(samples, Encoding.UTF8, false, 512, leaveOpen: true);
        var hello = await reader.ReadLineAsync(handshake.Token).ConfigureAwait(false);
        if (hello != $"HELLO\t{Protocol}\t{channel}")
        {
            throw new InvalidDataException($"Unexpected {name} handshake. Reinstall the current ResolveDuck script.");
        }

        // READY is only published after both pipes and the version/channel handshake have succeeded.
        await SendAsync(commands, $"READY\t{Protocol}\n", handshake.Token).ConfigureAwait(false);
        handshake.CancelAfter(Timeout.InfiniteTimeSpan);
        Publish(state => state with { Phase = BridgePhase.Ready, LastContact = DateTimeOffset.Now, Detail = null });
        log($"{name} bridge handshake accepted ({Protocol})");

        var context = $"{prefix}/{generation}";
        var cachedProbe = channel == "studio" && directDiagnostic?.Invoke() == true;
        TimelinePoint? previous = null;
        for (long requestId = 1; !stop.IsCancellationRequested; requestId++)
        {
            var comparison = Volatile.Read(ref _studioTiming);
            var window = cachedProbe ? studioWindowState?.Invoke() ?? default : default;
            var started = Clock.Now;
            var sequence = requestId.ToString(CultureInfo.InvariantCulture);
            var traceId = trace is null ? "" : $"{name}/{generation}/{sequence}";
            TimeSpan? observedBlock = null;
            Publish(state => state with { Pending = new Request(started, "waiting for worker heartbeat", started) });
            await SendAsync(commands, $"{(cachedProbe ? 'T' : 'S')}\t{sequence}\n", stop).ConfigureAwait(false);
            var response = ReadResponseAsync(reader, context, sequence, started, cachedProbe, traceId, stop);
            var remaining = ResponseBudget - (Clock.Now - started);
            if (await Task.WhenAny(response, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, stop))
                .ConfigureAwait(false) != response && !stop.IsCancellationRequested && State.Pending is { } pending)
            {
                var at = Clock.Now;
                observedBlock = pending.MethodStarted;
                if (pending.DirectTimecode && window.Known)
                {
                    comparison.SoftTimeout(window, studioWindowState?.Invoke() ?? default);
                }

                Publish(state => state with { Timeouts = state.Timeouts + 1 });
                var message = $"{name} API timeout · {pending.Method} · {(at - started).TotalMilliseconds:F0} ms";
                log(message + trace?.RecordDelay(traceId, message, observedBlock.Value, at));
            }

            // A blocked native call cannot answer again until Resolve returns. Keep the same request pending.
            var (reading, directTimecodeDuration) = await response.ConfigureAwait(false);
            trace?.RecordSample(traceId, reading.At, reading.Raw, reading.Sample, previous);
            previous = reading.Sample.Point;
            if (directTimecodeDuration is { } duration)
            {
                comparison.Observe(window, studioWindowState?.Invoke() ?? default, duration, reading.Sample.Point);
            }

            if (reading.Latency >= ResponseBudget)
            {
                var message = $"{name} API recovered · {reading.Latency.TotalMilliseconds:F0} ms round trip";
                log(message + trace?.RecordDelay(traceId, message, observedBlock ?? started, reading.At));
            }

            var interval = TimeSpan.FromMilliseconds(reading.Sample.Point is null ? 200 : 20);
            remaining = interval - (Clock.Now - started);
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, stop).ConfigureAwait(false);
            }
        }
    }

    private async Task<Response> ReadResponseAsync(StreamReader reader, string context, string sequence,
        TimeSpan started, bool cachedProbe, string traceId, CancellationToken stop)
    {
        if (await reader.ReadLineAsync(stop).ConfigureAwait(false) != $"PONG\t{sequence}")
        {
            throw new InvalidDataException($"Missing {name} worker heartbeat for request {sequence}.");
        }

        Publish(state => state with { LastContact = DateTimeOffset.Now });
        List<string> timings = [];
        TimeSpan? directTimecodeDuration = null;
        var resultPrefix = $"RESULT\t{sequence}\t";
        while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
        {
            var now = Clock.Now;
            if (line.StartsWith(resultPrefix, StringComparison.Ordinal))
            {
                var raw = line[resultPrefix.Length..];
                var reading = new Reading(BridgeProtocol.Read(raw, context), now, now - started, raw, cachedProbe);
                Publish(state => state with { Latest = reading, Pending = null, LastContact = DateTimeOffset.Now,
                    Timings = string.Join(" / ", timings) });
                return new Response(reading, timings.Count == 1 ? directTimecodeDuration : null);
            }

            var fields = line.Split('\t', 3);
            if (fields.Length < 2 || fields[1].Length > 32 || !fields[1].All(char.IsAsciiLetter))
            {
                throw new InvalidDataException($"Malformed {name} sample for request {sequence}.");
            }

            var method = fields[1];
            if (fields[0] == "BEGIN")
            {
                trace?.RecordCall(traceId, method, "BEGIN", now);
                var directTimecode = cachedProbe && timings.Count == 0 && method == "GetCurrentTimecode";
                Publish(state => state with { Pending = new Request(started, method, now, directTimecode) });
            }
            else if ((fields[0] is "END" or "ERR") && State.Pending is { } pending && method == pending.Method)
            {
                var duration = now - pending.MethodStarted;
                trace?.RecordCall(traceId, method, fields[0], now, duration);
                if (pending.DirectTimecode)
                {
                    directTimecodeDuration = duration;
                    Publish(state => state with { Pending = pending with { DirectTimecode = false } });
                }

                timings.Add($"{method} {duration.TotalMilliseconds:F1} ms");
                if (fields[0] == "ERR")
                {
                    log($"{name} API exception · {method} · {duration.TotalMilliseconds:F1} ms · {fields.ElementAtOrDefault(2)}");
                }
            }
            else
            {
                throw new InvalidDataException($"Unexpected {name} message during request {sequence}.");
            }
        }

        throw new EndOfStreamException($"{name} worker closed the response pipe.");
    }

    private void Publish(Func<Snapshot, Snapshot> update)
    {
        Snapshot prior;
        do
        {
            prior = State;
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, update(prior), prior), prior));
    }

    private static ValueTask SendAsync(Stream stream, string message, CancellationToken stop) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(message), stop);

    internal static string ScriptWithPrefix(string pipePrefix, string channel)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ResolveDuck.App.Resolve.ResolveDuck.lua")
            ?? throw new InvalidOperationException("Resolve script resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("__RESOLVEDUCK_PIPES__", pipePrefix, StringComparison.Ordinal)
            .Replace("__RESOLVEDUCK_CHANNEL__", channel, StringComparison.Ordinal);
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
