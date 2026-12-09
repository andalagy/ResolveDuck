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
        ReadOnlySpan<byte> playing) => Measure(patch, stopped, playing).Activity;

    public static IndicatorMatch Measure(ReadOnlySpan<byte> patch, ReadOnlySpan<byte> stopped,
        ReadOnlySpan<byte> playing)
    {
        if (patch.Length != ByteCount || stopped.Length != ByteCount || playing.Length != ByteCount)
        {
            return new(TimelineActivity.Unavailable, 0);
        }

        var background = 0;
        var delta = 0;
        for (var i = 0; i < ByteCount; i += 3)
        {
            if (PixelDistance(stopped, playing, i) < 20)
            {
                background++;
                delta += patch[i] + patch[i + 1] + patch[i + 2] - stopped[i] - stopped[i + 1] - stopped[i + 2];
            }
        }

        // Correct a small uniform brightness shift, such as hover highlighting.
        // Independent foreground-vs-background checks still reject occlusion.
        var offset = background > 0 ? Math.Clamp(delta / (background * 3), -12, 12) : 0;
        var toStopped = 0;
        var toPlaying = 0;
        var separation = 0;
        var surroundingNoise = 0;
        for (var i = 0; i < ByteCount; i += 3)
        {
            var difference = PixelDistance(stopped, playing, i);
            var stoppedDistance = PixelDistance(patch, stopped, i, offset);
            var playingDistance = PixelDistance(patch, playing, i, offset);
            if (difference >= 45)
            {
                separation += difference;
                toStopped += stoppedDistance;
                toPlaying += playingDistance;
            }
            else
            {
                surroundingNoise += Math.Min(stoppedDistance, playingDistance);
            }
        }

        if (separation == 0 || surroundingNoise > Size * Size * 19)
        {
            return new(TimelineActivity.Unavailable, 0);
        }

        if (toPlaying <= separation * 0.28 && toStopped >= separation * 0.65)
        {
            return new(TimelineActivity.Playing, 1 - (double)toPlaying / separation);
        }

        return toStopped <= separation * 0.28 && toPlaying >= separation * 0.65
            ? new(TimelineActivity.Stopped, 1 - (double)toStopped / separation)
            : new(TimelineActivity.Unavailable, 0);
    }

    private static int PixelDistance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int i, int offset = 0) =>
        Math.Abs(a[i] - b[i] - offset) + Math.Abs(a[i + 1] - b[i + 1] - offset) +
        Math.Abs(a[i + 2] - b[i + 2] - offset);
}

public readonly record struct IndicatorMatch(TimelineActivity Activity, double Confidence);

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
