namespace ResolveDuck.Core;

public enum TimelineActivity
{
    Unavailable,
    Stopped,
    Playing
}

/// <summary>Infers standard-speed transport from distinct, paced frame advances.</summary>
public sealed class PlaybackDetector
{
    private static readonly TimeSpan MinimumEvidence = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan MaximumEvidence = TimeSpan.FromMilliseconds(180);

    private TimelinePoint? _previous;
    private TimeSpan _previousAt;
    private TimeSpan _lastAdvance;
    private TimeSpan _runAt;
    private long _runFrame;
    private int _direction;
    private int _advances;
    private bool _playing;

    public TimelineActivity Observe(TimelinePoint? point, TimeSpan now)
    {
        if (point is not { } current)
        {
            _previous = null;
            ResetRun();
            return TimelineActivity.Unavailable;
        }

        var previous = _previous;
        var sampleInterval = now - _previousAt;
        _previous = current;
        _previousAt = now;

        var fps = current.Rate.FramesPerSecond;
        var maxGap = TimeSpan.FromSeconds(Math.Max(0.105, 2.55 / fps));
        if (previous is not { } last || last.Context != current.Context || last.Rate != current.Rate ||
            sampleInterval <= TimeSpan.Zero || sampleInterval > maxGap)
        {
            ResetRun();
            return TimelineActivity.Stopped;
        }

        if (_direction != 0 && now - _lastAdvance > maxGap)
        {
            ResetRun();
        }

        var delta = current.Rate.Distance(last.Frame, current.Frame);
        if (delta == 0)
        {
            return Activity;
        }

        // Rounding permits skipped observations when sampling below the display refresh rate.
        if (Math.Abs(delta) > 1 + Math.Ceiling(sampleInterval.TotalSeconds * fps * 1.24))
        {
            ResetRun();
            return TimelineActivity.Stopped;
        }

        var direction = Math.Sign(delta);
        if (_direction != direction)
        {
            BeginRun(current.Frame, now, direction);
            return TimelineActivity.Stopped;
        }

        _lastAdvance = now;
        _advances++;
        var span = now - _runAt;
        if (span < MinimumEvidence)
        {
            return Activity;
        }

        var expected = span.TotalSeconds * fps;
        var actual = current.Rate.Distance(_runFrame, current.Frame) * direction;
        if (actual >= expected * 0.72 - 0.45 && actual <= expected * 1.24 + 0.65)
        {
            if (_advances >= 3)
            {
                _playing = true;
            }

            // Rebase long runs so a later crawl or seek is evaluated against recent motion.
            if (_playing && span >= MaximumEvidence)
            {
                _runAt = now;
                _runFrame = current.Frame;
                _advances = 1;
            }
        }
        else if (actual > expected * 1.24 + 0.65 || span >= MaximumEvidence)
        {
            BeginRun(current.Frame, now, direction);
        }

        return Activity;
    }

    private TimelineActivity Activity => _playing ? TimelineActivity.Playing : TimelineActivity.Stopped;

    private void BeginRun(long frame, TimeSpan now, int direction)
    {
        _direction = direction;
        _runAt = _lastAdvance = now;
        _runFrame = frame;
        _advances = 1;
        _playing = false;
    }

    private void ResetRun()
    {
        _direction = 0;
        _playing = false;
    }
}
