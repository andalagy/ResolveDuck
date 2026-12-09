using System.Globalization;

namespace ResolveDuck.Core;

public readonly record struct FrameRate(double FramesPerSecond, int Nominal, bool DropFrame)
{
    public int DroppedPerMinute => DropFrame ? Nominal / 15 : 0;
    public long FramesPerDay => Nominal * 86_400L - DroppedPerMinute * 1_296L;

    public static bool TryParse(string setting, bool dropSeparator, out FrameRate rate)
    {
        rate = default;
        var parts = setting.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 2 ||
            (parts.Length == 2 && !parts[1].Equals("DF", StringComparison.OrdinalIgnoreCase)) ||
            !double.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fps) ||
            !double.IsFinite(fps) || fps is < 1 or > 240)
        {
            return false;
        }

        var nominal = (int)Math.Round(fps);
        var fractional = nominal * (1_000d / 1_001d);
        if (nominal >= 24 && Math.Abs(fps - fractional) < 0.006)
        {
            fps = fractional;
        }

        var drop = dropSeparator || parts.Length == 2;
        if (drop && (nominal % 30 != 0 || Math.Abs(fps - fractional) >= 0.006))
        {
            return false;
        }

        rate = new FrameRate(fps, nominal, drop);
        return true;
    }

    public long Distance(long from, long to)
    {
        var delta = to - from;
        if (delta > FramesPerDay / 2)
        {
            return delta - FramesPerDay;
        }

        return delta < -FramesPerDay / 2 ? delta + FramesPerDay : delta;
    }
}

public readonly record struct TimelinePoint(string Context, long Frame, FrameRate Rate)
{
    public static bool TryRead(string context, string timecode, string rateSetting, out TimelinePoint point)
    {
        point = default;
        if (timecode.Length is not (11 or 12) || timecode[2] != ':' || timecode[5] != ':' ||
            timecode[8] is not (':' or ';') ||
            !FrameRate.TryParse(rateSetting, timecode[8] == ';', out var rate) ||
            !ReadNumber(timecode.AsSpan(0, 2), out var hours) || hours >= 24 ||
            !ReadNumber(timecode.AsSpan(3, 2), out var minutes) || minutes >= 60 ||
            !ReadNumber(timecode.AsSpan(6, 2), out var seconds) || seconds >= 60 ||
            !ReadNumber(timecode.AsSpan(9), out var frames) || frames >= rate.Nominal)
        {
            return false;
        }

        var totalMinutes = hours * 60 + minutes;
        var drop = rate.DroppedPerMinute;
        if (seconds == 0 && totalMinutes % 10 != 0 && frames < drop)
        {
            return false;
        }

        var frame = (totalMinutes * 60L + seconds) * rate.Nominal + frames
            - drop * (totalMinutes - totalMinutes / 10);
        point = new TimelinePoint(context, frame, rate);
        return true;
    }

    private static bool ReadNumber(ReadOnlySpan<char> field, out int value) =>
        int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
