namespace ResolveDuck.Core;

public sealed class TransportGate
{
    private bool _intent;
    private TimeSpan _intentSince;

    public bool Engaged { get; private set; }
    public long Engagement { get; private set; }

    public void Observe(TimelineActivity activity, bool enabled, TimeSpan now,
        TimeSpan pauseDelay, TimeSpan resumeDelay)
    {
        if (!enabled || activity == TimelineActivity.Unavailable)
        {
            _intent = Engaged = false;
            return;
        }

        var intent = activity == TimelineActivity.Playing;
        if (intent != _intent)
        {
            _intent = intent;
            _intentSince = now;
        }

        if (_intent != Engaged && now - _intentSince >= (_intent ? pauseDelay : resumeDelay))
        {
            Engaged = _intent;
            if (Engaged)
            {
                Engagement++;
            }
        }
    }
}
