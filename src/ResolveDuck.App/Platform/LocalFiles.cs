using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using ResolveDuck.Core;

namespace ResolveDuck.App.Platform;

internal enum DetectionMode
{
    MenuScript,
    StudioLocal,
    ScreenIndicator,
    HybridAutomatic,
    StudioLocalDiagnostic
}

internal sealed record ScreenCalibration(int X, int Y, int Width, int Height, uint Dpi,
    byte[] Stopped, byte[] Playing);

internal sealed record Settings
{
    internal const int DefaultPauseDelay = 0;
    internal const int DefaultResumeDelay = 160;

    public bool Enabled { get; init; } = true;
    public bool StartWithWindows { get; init; }
    public bool MinimizeToTray { get; init; } = true;
    public bool ShortcutEnabled { get; init; } = true;
    public DetectionMode Detection { get; init; } = DetectionMode.HybridAutomatic;
    public MediaMode Mode { get; init; }
    public int DuckVolume { get; init; } = 18;
    public int PauseDelay { get; init; } = DefaultPauseDelay;
    public int ResumeDelay { get; init; } = DefaultResumeDelay;
    public FadeSettings Transition { get; init; } = FadeSettings.Default;
    public string[] SelectedApps { get; init; } = [];
    public ScreenCalibration? Calibration { get; init; }
    public ScreenCalibration? ReverseCalibration { get; init; }
}

internal sealed class LocalFiles
{
    internal static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResolveDuck");

    internal static readonly string MenuDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Blackmagic Design", "DaVinci Resolve", "Support", "Fusion", "Scripts", "Utility");

    internal string LogPath { get; } = Path.Combine(DirectoryPath, "ResolveDuck.log");
    internal string SettingsPath { get; } = Path.Combine(DirectoryPath, "settings.json");
    internal string UserKey { get; } = CreateUserKey();

    private readonly object _logLock = new();
    private readonly Queue<string> _recent = new();
    private readonly Dictionary<string, DateTimeOffset> _lastLogged = new();

    internal LocalFiles() => Directory.CreateDirectory(DirectoryPath);

    internal Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath) &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { } stored)
            {
                var transition = stored.Transition ?? FadeSettings.Default;
                return stored with
                {
                    Mode = Enum.IsDefined(stored.Mode) ? stored.Mode : MediaMode.PauseResume,
                    Detection = Enum.IsDefined(stored.Detection) ? stored.Detection : DetectionMode.HybridAutomatic,
                    DuckVolume = Math.Clamp(stored.DuckVolume, 0, 100),
                    PauseDelay = Math.Clamp(stored.PauseDelay, 0, 2_000),
                    ResumeDelay = Math.Clamp(stored.ResumeDelay, 0, 2_000),
                    Transition = transition with
                    {
                        FadeOutMilliseconds = Math.Clamp(transition.FadeOutMilliseconds, 0, 2_000),
                        FadeInMilliseconds = Math.Clamp(transition.FadeInMilliseconds, 0, 2_000),
                        Curve = Enum.IsDefined(transition.Curve) ? transition.Curve : FadeSettings.Default.Curve
                    },
                    SelectedApps = stored.SelectedApps?.Where(key => !string.IsNullOrWhiteSpace(key))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [],
                    Calibration = ValidateCalibration("Forward", stored.Calibration),
                    ReverseCalibration = ValidateCalibration("Reverse", stored.ReverseCalibration)
                };
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log($"Settings could not be loaded ({error.GetType().Name})");
        }

        return new Settings();
    }

    private ScreenCalibration? ValidateCalibration(string direction, ScreenCalibration? calibration)
    {
        if (calibration is null)
        {
            return null;
        }

        var half = ScreenIndicator.Size / 2;
        if (calibration.Dpi == 0 || calibration.X < half || calibration.Y < half ||
            calibration.X >= calibration.Width - half || calibration.Y >= calibration.Height - half ||
            !ScreenIndicator.CanCalibrate(calibration.Stopped, calibration.Playing))
        {
            Log($"{direction} calibration could not be loaded · invalid bounds or pixel samples");
            return null;
        }

        Log($"{direction} calibration loaded · {calibration.Width}×{calibration.Height} · {calibration.Dpi} DPI");
        return calibration;
    }

    internal void Save(Settings settings)
    {
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, SettingsPath, overwrite: true);
    }

    internal static void ConfigureStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
            key.SetValue("ResolveDuck", $"\"{executable}\" --tray");
        }
        else
        {
            key.DeleteValue("ResolveDuck", throwOnMissingValue: false);
        }
    }

    internal void Log(string message)
    {
        lock (_logLock)
        {
            var now = DateTimeOffset.Now;
            if (_lastLogged.TryGetValue(message, out var last) && now - last < TimeSpan.FromSeconds(3))
            {
                return;
            }

            if (_lastLogged.Count >= 240)
            {
                _lastLogged.Clear();
            }

            _lastLogged[message] = now;
            var line = $"[{now:HH:mm:ss.fff}] {message}";
            _recent.Enqueue(line);
            if (_recent.Count > 180)
            {
                _recent.Dequeue();
            }

            try
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 512 * 1024)
                {
                    File.Move(LogPath, LogPath + ".old", overwrite: true);
                }

                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The in-memory log stays available when the log folder is unwritable.
            }
        }
    }

    internal string RecentLog()
    {
        lock (_logLock)
        {
            return string.Join(Environment.NewLine, _recent);
        }
    }

    internal string AllLogs()
    {
        lock (_logLock)
        {
            try
            {
                var old = File.Exists(LogPath + ".old") ? File.ReadAllText(LogPath + ".old") : "";
                var current = File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";
                return old.Length + current.Length > 0 ? old + current : string.Join(Environment.NewLine, _recent);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return string.Join(Environment.NewLine, _recent);
            }
        }
    }

    private static string CreateUserKey()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("Windows user SID unavailable.");
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(sid)))[..24];
    }
}
