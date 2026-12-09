using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

internal sealed class ScriptBridge(string prefix, Func<bool> selected, Action<string> log)
{
    internal sealed record Reading(BridgeSample Sample, TimeSpan At);

    private static readonly byte[] SampleCommand = [(byte)'s'];
    private Reading? _latest;
    internal Reading? Latest => Volatile.Read(ref _latest);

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
                log("Resolve script connected");
                using var reader = new StreamReader(samples, Encoding.ASCII, false, 512, leaveOpen: true);
                while (!stop.IsCancellationRequested)
                {
                    var started = Clock.Now;
                    using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    requestDeadline.CancelAfter(500);
                    await commands.WriteAsync(SampleCommand, requestDeadline.Token).ConfigureAwait(false);

                    var line = await reader.ReadLineAsync(requestDeadline.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    var at = Clock.Now;
                    var sample = BridgeProtocol.Read(line, context);
                    Volatile.Write(ref _latest, new Reading(sample, at));
                    var spacing = selected() && sample.Point is not null ? 20 : 200;
                    var remaining = TimeSpan.FromMilliseconds(spacing) - (at - started);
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
                log($"Resolve script connection ended ({error.GetType().Name})");
                await Task.Delay(250, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                Volatile.Write(ref _latest, null);
            }
        }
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
