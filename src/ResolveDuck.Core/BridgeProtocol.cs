namespace ResolveDuck.Core;

public readonly record struct BridgeSample(TimelinePoint? Point, string Status);

public static class BridgeProtocol
{
    public static BridgeSample Read(string line, string source)
    {
        if (line.Length > 320)
        {
            return new BridgeSample(null, "Invalid script response");
        }

        var fields = line.Split('\t');
        if (fields is ["TC", var project, var timeline, var page, var frameRate, var timecode] &&
            ValidId(project) && ValidId(timeline) &&
            page is "cut" or "edit" or "color" or "fairlight" or "deliver" &&
            TimelinePoint.TryRead($"{source}/{project}/{timeline}/{page}", timecode, frameRate, out var point))
        {
            return new BridgeSample(point, $"Connected · {char.ToUpperInvariant(page[0])}{page[1..]}");
        }

        return new BridgeSample(null, line switch
        {
            "NO_RESOLVE" => "Resolve scripting unavailable",
            "NO_TIMELINE" => "Open a timeline in Resolve",
            "PAGE" => "This Resolve page has no timeline timecode",
            "READ_ERROR" => "Resolve could not read the timeline",
            _ => "Invalid or unsupported script timecode"
        });
    }

    private static bool ValidId(string value) =>
        value.Length is > 0 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '{' or '}');
}
