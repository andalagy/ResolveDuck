using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

internal enum StudioWindowMode { Unknown, Windowed, Maximized }

internal readonly record struct StudioWindowSnapshot(nint Handle, StudioWindowMode Mode)
{
    internal bool Known => Handle != 0 && Mode is StudioWindowMode.Windowed or StudioWindowMode.Maximized;
}

internal sealed class StudioTimingComparison
{
    private readonly object _sync = new();
    private readonly Totals _windowed = new();
    private readonly Totals _maximized = new();
    private StudioWindowSnapshot _lastWindow;
    private TimelinePoint? _lastPoint;

    internal void Observe(StudioWindowSnapshot before, StudioWindowSnapshot after,
        TimeSpan duration, TimelinePoint? point)
    {
        lock (_sync)
        {
            if (!before.Known || before != after)
            {
                _lastWindow = default;
                _lastPoint = null;
                return;
            }

            var totals = For(before);
            totals.Calls++;
            totals.Milliseconds += duration.TotalMilliseconds;
            totals.Longest = Math.Max(totals.Longest, duration.TotalMilliseconds);
            if (point is { } current)
            {
                totals.Valid++;
                if (_lastWindow == before && _lastPoint is { } previous &&
                    previous.Context == current.Context && previous.Rate == current.Rate &&
                    previous.Frame != current.Frame)
                {
                    totals.Changed++;
                }
            }

            _lastWindow = after;
            _lastPoint = point;
        }
    }

    internal void SoftTimeout(StudioWindowSnapshot before, StudioWindowSnapshot atDeadline)
    {
        if (before.Known && before == atDeadline)
        {
            lock (_sync)
            {
                For(before).Timeouts++;
            }
        }
    }

    internal string Describe()
    {
        lock (_sync)
        {
            return $"{Describe("Windowed", _windowed)}\n{Describe("Maximized", _maximized)}";
        }
    }

    private Totals For(StudioWindowSnapshot state) => state.Mode == StudioWindowMode.Maximized ? _maximized : _windowed;

    private static string Describe(string label, Totals totals)
    {
        var latency = totals.Calls == 0 ? "—" :
            $"{totals.Milliseconds / totals.Calls:F1} ms avg / {totals.Longest:F1} ms max";
        return $"{label} · GetCurrentTimecode {latency} · {totals.Valid}/{totals.Calls} valid · " +
            $"{totals.Changed} changed · {totals.Timeouts} soft timeouts";
    }

    private sealed class Totals
    {
        internal long Calls;
        internal long Valid;
        internal long Changed;
        internal long Timeouts;
        internal double Milliseconds;
        internal double Longest;
    }
}
