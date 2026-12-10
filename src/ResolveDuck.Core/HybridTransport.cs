namespace ResolveDuck.Core;

public enum TransportSource
{
    None,
    Timecode,
    Visual,
    VisualWithShortcut
}

public enum TransportKey
{
    Space,
    J,
    K,
    L
}

public readonly record struct TransportDecision(TimelineActivity Activity, TransportSource Source);

public static class HybridTransport
{
    public static TimelineActivity CombineIndicators(TimelineActivity forward, TimelineActivity? reverse)
    {
        if (forward == TimelineActivity.Playing || reverse == TimelineActivity.Playing)
        {
            return TimelineActivity.Playing;
        }

        return forward == TimelineActivity.Stopped &&
            reverse is null or TimelineActivity.Stopped
            ? TimelineActivity.Stopped
            : TimelineActivity.Unavailable;
    }

    public static TransportDecision Decide(TimelineActivity timecode, bool timecodeFresh,
        TimelineActivity visual, bool shortcutCorroborated, bool reverseCalibrated, bool allowVisual = true)
    {
        // An inactive forward button alone cannot contradict fresh reverse timecode.
        if (allowVisual && visual != TimelineActivity.Unavailable &&
            (visual == TimelineActivity.Playing || reverseCalibrated || !timecodeFresh ||
             timecode != TimelineActivity.Playing))
        {
            return new TransportDecision(visual,
                shortcutCorroborated ? TransportSource.VisualWithShortcut : TransportSource.Visual);
        }

        return timecodeFresh && timecode != TimelineActivity.Unavailable
            ? new TransportDecision(timecode, TransportSource.Timecode)
            : new TransportDecision(TimelineActivity.Unavailable, TransportSource.None);
    }

    public static bool Supports(TransportKey key, TimelineActivity candidate) => key switch
    {
        TransportKey.Space => candidate is TimelineActivity.Playing or TimelineActivity.Stopped,
        TransportKey.K => candidate == TimelineActivity.Stopped,
        TransportKey.J or TransportKey.L => candidate == TimelineActivity.Playing,
        _ => false
    };
}
