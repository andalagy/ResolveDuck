using System.Globalization;
using System.Text;
using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

/// <summary>Correlates observations on the host clock without deciding whether Resolve is playing.</summary>
internal sealed class ResolvePlaybackTrace
{
    private const int NativeHistory = 8192;
    private const int InputHistory = 384;
    private const int IncidentHistory = 128;
    private readonly object _sync = new();
    private readonly TimeSpan _clockOrigin = Clock.Now;
    private readonly DateTimeOffset _utcOrigin = DateTimeOffset.UtcNow;
    private readonly Queue<TraceLine> _native = new(NativeHistory);
    private readonly Queue<Signal> _inputs = new(InputHistory);
    private readonly Queue<TraceLine> _incidents = new(IncidentHistory);
    private TimelineActivity? _lastVisual;

    internal void RecordKeyboard(TransportKey key, TimeSpan at)
    {
        lock (_sync)
        {
            Append(_inputs, new Signal(at, $"Key {key}", false), InputHistory);
        }
    }

    internal void RecordVisual(TimelineActivity activity, TimeSpan at)
    {
        lock (_sync)
        {
            if (_lastVisual != activity)
            {
                _lastVisual = activity;
                Append(_inputs, new Signal(at, $"Visual {activity}", true), InputHistory);
            }
        }
    }

    internal void RecordCall(string request, string method, string phase, TimeSpan at, TimeSpan? elapsed = null)
    {
        var duration = elapsed is { } delay ? $" · {Milliseconds(delay)}" : "";
        lock (_sync)
        {
            Append(_native, new TraceLine(at, $"{request} · {method} {phase}{duration}"), NativeHistory);
        }
    }

    internal void RecordSample(string request, TimeSpan at, string raw, BridgeSample sample, TimelinePoint? previous)
    {
        var current = sample.Point;
        var delta = current is { } next && previous is { } prior && next.Context == prior.Context &&
            next.Rate == prior.Rate
            ? next.Rate.Distance(prior.Frame, next.Frame).ToString("+0;-0;0", CultureInfo.InvariantCulture)
            : "—";
        var timecode = raw.StartsWith("TC\t", StringComparison.Ordinal) ? raw[(raw.LastIndexOf('\t') + 1)..] : null;
        var value = timecode is { Length: > 0 and <= 32 } ? timecode : "—";
        var status = current is null ? $" · {sample.Status}" : "";
        lock (_sync)
        {
            Append(_native, new TraceLine(at, $"{request} · timecode {value} · delta {delta} frames{status}"), NativeHistory);
        }
    }

    internal string RecordDelay(string request, string description, TimeSpan since, TimeSpan at)
    {
        lock (_sync)
        {
            var priorVisual = LastBefore(since, visual: true);
            var latestVisual = LastBefore(at, visual: true);
            var priorKey = LastBefore(since, visual: false);
            var during = _inputs.Where(item => item.At > since && item.At <= at).OrderBy(item => item.At).TakeLast(8);
            var events = string.Join(", ", during.Select(item => Context(item)));
            var correlation = $"from {UtcAt(since)} · visual at start {Context(priorVisual)} · " +
                $"visual at observation {Context(latestVisual)} · key at start {Context(priorKey)}";
            if (events.Length > 0)
            {
                correlation += $" · changes during interval {events}";
            }

            Append(_incidents, new TraceLine(at, $"{request} · {description} · {correlation}"), IncidentHistory);
            return $" · {request} · {correlation}";
        }
    }

    internal string DescribeRecent()
    {
        TraceLine[] history;
        lock (_sync)
        {
            history = _native.Concat(_incidents).Concat(_inputs.Select(item => new TraceLine(item.At, item.Message))).ToArray();
        }

        var report = new StringBuilder("Playback trace (UTC, observed by ResolveDuck)\n");
        foreach (var entry in history.OrderBy(entry => entry.At))
        {
            report.Append('[').Append(UtcAt(entry.At)).Append("] ").AppendLine(entry.Message);
        }

        return report.ToString().TrimEnd();
    }

    private Signal LastBefore(TimeSpan at, bool visual) =>
        _inputs.Where(item => item.Visual == visual && item.At <= at).OrderBy(item => item.At).LastOrDefault();

    private string Context(Signal signal) => signal.Message is { } message ? $"{message} @ {UtcAt(signal.At)}" : "—";

    private string UtcAt(TimeSpan at) =>
        (_utcOrigin + (at - _clockOrigin)).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static string Milliseconds(TimeSpan duration) =>
        duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms";

    private static void Append<T>(Queue<T> queue, T item, int capacity)
    {
        if (queue.Count == capacity)
        {
            queue.Dequeue();
        }

        queue.Enqueue(item);
    }

    private readonly record struct TraceLine(TimeSpan At, string Message);
    private readonly record struct Signal(TimeSpan At, string Message, bool Visual);
}
