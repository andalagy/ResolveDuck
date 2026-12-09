namespace ResolveDuck.Core;

/// <summary>Classifies a small, calibrated RGB patch around Resolve's timeline Play button.</summary>
public static class ScreenIndicator
{
    public const int Size = 23;
    public const int ByteCount = Size * Size * 3;

    public static bool CanCalibrate(ReadOnlySpan<byte> stopped, ReadOnlySpan<byte> playing)
    {
        if (stopped.Length != ByteCount || playing.Length != ByteCount)
        {
            return false;
        }

        var changed = 0;
        for (var i = 0; i < ByteCount; i += 3)
        {
            if (PixelDistance(stopped, playing, i) >= 45)
            {
                changed++;
            }
        }

        return changed >= 12 && changed <= Size * Size * 0.65;
    }

    public static TimelineActivity Classify(ReadOnlySpan<byte> patch, ReadOnlySpan<byte> stopped,
        ReadOnlySpan<byte> playing)
    {
        if (patch.Length != ByteCount || stopped.Length != ByteCount || playing.Length != ByteCount)
        {
            return TimelineActivity.Unavailable;
        }

        var toStopped = 0;
        var toPlaying = 0;
        var separation = 0;
        var surroundingNoise = 0;
        for (var i = 0; i < ByteCount; i += 3)
        {
            var difference = PixelDistance(stopped, playing, i);
            if (difference >= 45)
            {
                separation += difference;
                toStopped += PixelDistance(patch, stopped, i);
                toPlaying += PixelDistance(patch, playing, i);
            }
            else
            {
                surroundingNoise += Math.Min(PixelDistance(patch, stopped, i),
                    PixelDistance(patch, playing, i));
            }
        }

        if (separation == 0 || surroundingNoise > Size * Size * 19)
        {
            return TimelineActivity.Unavailable;
        }

        if (toPlaying <= separation * 0.28 && toStopped >= separation * 0.65)
        {
            return TimelineActivity.Playing;
        }

        return toStopped <= separation * 0.28 && toPlaying >= separation * 0.65
            ? TimelineActivity.Stopped
            : TimelineActivity.Unavailable;
    }

    private static int PixelDistance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int i) =>
        Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
}

public sealed class IndicatorDebouncer
{
    private TimelineActivity _candidate;
    private TimelineActivity _current;
    private TimeSpan _candidateSince;
    private int _observations;

    public bool ShortcutConfirmed { get; private set; }

    public TimelineActivity Observe(TimelineActivity sample, TimeSpan now, bool shortcutSupports = false)
    {
        if (sample != _candidate)
        {
            _candidate = sample;
            _candidateSince = now;
            _observations = 0;
        }

        _observations++;
        var fast = shortcutSupports && sample != TimelineActivity.Unavailable && _observations >= 2;
        var wait = sample == TimelineActivity.Unavailable ? 95 : fast ? 20 : 48;
        if (now - _candidateSince >= TimeSpan.FromMilliseconds(wait))
        {
            if (_current != sample)
            {
                ShortcutConfirmed = fast;
                _current = sample;
            }
        }

        return _current;
    }

    public void Reset()
    {
        _candidate = _current = TimelineActivity.Unavailable;
        _observations = 0;
        ShortcutConfirmed = false;
    }
}
