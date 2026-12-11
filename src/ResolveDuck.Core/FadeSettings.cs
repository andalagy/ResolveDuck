namespace ResolveDuck.Core;

public enum FadeCurve { Linear, EaseIn, EaseOut, EaseInOut }

public sealed record FadeSettings(bool Enabled, int FadeOutMilliseconds, int FadeInMilliseconds, FadeCurve Curve)
{
    public static FadeSettings Default { get; } = new(true, 150, 350, FadeCurve.EaseInOut);

    public static double Evaluate(FadeCurve curve, double progress)
    {
        var t = Math.Clamp(progress, 0, 1);
        return curve switch
        {
            FadeCurve.EaseIn => t * t,
            FadeCurve.EaseOut => t * (2 - t),
            FadeCurve.EaseInOut => t * t * (3 - 2 * t),
            _ => t
        };
    }
}
