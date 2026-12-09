namespace ResolveDuck.Core;

public readonly record struct MediaIdentity(string Key, string Name)
{
    public static MediaIdentity? FromSystemMedia(string? applicationId)
    {
        applicationId = applicationId?.Trim();
        if (string.IsNullOrEmpty(applicationId))
        {
            return null;
        }

        var tail = applicationId[(applicationId.LastIndexOf('\\') + 1)..];
        if (IsResolve(tail))
        {
            return null;
        }

        var known = Known(tail);
        if (known is not null)
        {
            return known;
        }

        return tail.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !applicationId.Contains('!')
            ? FromAudioProcess(tail[..^4])
            : new MediaIdentity("id:" + applicationId.ToLowerInvariant(), tail);
    }

    public static MediaIdentity? FromAudioProcess(string processName)
    {
        if (processName.Length == 0 || IsResolve(processName))
        {
            return null;
        }

        return Known(processName) ?? new MediaIdentity("exe:" + processName.ToLowerInvariant(), processName);
    }

    private static bool IsResolve(string value) => value.Equals("Resolve", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("Resolve.exe", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("DaVinci Resolve", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("DaVinci Resolve Studio", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("BlackmagicDesign.DaVinciResolve", StringComparison.OrdinalIgnoreCase);

    private static MediaIdentity? Known(string value)
    {
        var id = value.ToLowerInvariant();
        return id switch
        {
            "spotify" or "spotify.exe" => new MediaIdentity("spotify", "Spotify"),
            "chrome" or "chrome.exe" => new MediaIdentity("chrome", "Google Chrome"),
            "msedge" or "msedge.exe" or "microsoftedge" => new MediaIdentity("edge", "Microsoft Edge"),
            "firefox" or "firefox.exe" or "mozilla.firefox" => new MediaIdentity("firefox", "Mozilla Firefox"),
            _ when id.StartsWith("spotifyab.spotifymusic_", StringComparison.Ordinal) =>
                new MediaIdentity("spotify", "Spotify"),
            _ when id.StartsWith("chrome._crx_", StringComparison.Ordinal) =>
                new MediaIdentity("chrome", "Google Chrome"),
            _ when id.StartsWith("msedge._crx_", StringComparison.Ordinal) ||
                   id.StartsWith("microsoft.microsoftedge_", StringComparison.Ordinal) =>
                new MediaIdentity("edge", "Microsoft Edge"),
            _ when id.StartsWith("mozilla.firefox.", StringComparison.Ordinal) ||
                   id.StartsWith("mozilla.firefox_", StringComparison.Ordinal) =>
                new MediaIdentity("firefox", "Mozilla Firefox"),
            _ => null
        };
    }
}
