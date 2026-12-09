namespace ResolveDuck.Core;

// A first frame or a seek establishes position. Only sustained motion or a
// repeated stationary position establishes transport state.
public sealed class TimecodeEvidence
{
    private readonly PlaybackDetector _motion = new();
    private TimelinePoint? _last;
    private TimeSpan _stillSince;

    public TimelineActivity Observe(TimelinePoint? point, TimeSpan now)
    {
        if (point != _last)
        {
            _stillSince = now;
            _last = point;
        }

        var activity = _motion.Observe(point, now);
        if (activity == TimelineActivity.Playing)
        {
            return activity;
        }

        return point is not null && now - _stillSince >= TimeSpan.FromMilliseconds(105)
            ? TimelineActivity.Stopped
            : TimelineActivity.Unavailable;
    }
}
