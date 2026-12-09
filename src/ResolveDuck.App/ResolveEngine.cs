using System.Collections.Frozen;
using ResolveDuck.App.Media;
using ResolveDuck.App.Platform;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App;

internal sealed record EngineStatus(TimelineActivity Activity, string Connection, bool Suspended);

internal sealed class ResolveEngine
{
    private readonly LocalFiles _files;
    private readonly MediaWorker _media;
    private readonly ScriptBridge _menu;
    private readonly ScriptBridge _studio;
    private readonly StudioScript _fuScript;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _detectionTasks;
    private readonly Task _mediaTask;
    private readonly string _menuPrefix;
    private Configuration _configuration;
    private EngineStatus _status = new(TimelineActivity.Unavailable, "Connecting", false);
    private bool _suspended;
    private bool _calibrating;

    internal EngineStatus Status => Volatile.Read(ref _status);
    internal DetectedApp[] Apps => _media.Apps;
    internal string MediaStatus => _media.Status;

    internal bool Suspended
    {
        get => Volatile.Read(ref _suspended);
        set => Volatile.Write(ref _suspended, value);
    }

    internal bool Calibrating
    {
        set => Volatile.Write(ref _calibrating, value);
    }

    internal ResolveEngine(LocalFiles files, Settings settings)
    {
        _files = files;
        _configuration = Configuration.From(settings);
        _media = new MediaWorker(files.Log);
        _menuPrefix = $"ResolveDuck-{files.UserKey}-menu";
        var studioPrefix = $"ResolveDuck-{files.UserKey}-studio";
        _menu = new ScriptBridge(_menuPrefix, () => Config.Options.Detection == DetectionMode.MenuScript, files.Log);
        _studio = new ScriptBridge(studioPrefix, () => Config.Options.Detection == DetectionMode.StudioLocal, files.Log);
        _fuScript = new StudioScript(studioPrefix, () => Config.Options.Detection == DetectionMode.StudioLocal,
            () => _studio.Latest is not null, files.Log);

        _detectionTasks =
        [
            Task.Run(() => _menu.RunAsync(_stop.Token)),
            Task.Run(() => _studio.RunAsync(_stop.Token)),
            Task.Run(() => _fuScript.RunAsync(_stop.Token)),
            Task.Run(DetectAsync)
        ];
        _mediaTask = Task.Run(() => _media.RunAsync(() => Config.Options.Mode));
    }

    private Configuration Config => Volatile.Read(ref _configuration);

    internal void Apply(Settings settings) => Volatile.Write(ref _configuration, Configuration.From(settings));

    internal void InstallMenuScript()
    {
        Directory.CreateDirectory(LocalFiles.MenuDirectory);
        var destination = Path.Combine(LocalFiles.MenuDirectory, "ResolveDuck.lua");
        var temp = destination + ".tmp";
        File.WriteAllText(temp, ScriptBridge.ScriptWithPrefix(_menuPrefix));
        File.Move(temp, destination, overwrite: true);
        _files.Log("Installed the per-user Resolve Workspace script");
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        _media.Stop();
        try
        {
            await Task.WhenAll(_detectionTasks.Append(_mediaTask)).WaitAsync(TimeSpan.FromSeconds(6))
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _files.Log($"Shutdown could not finish cleanly ({error.GetType().Name})");
        }

        _stop.Dispose();
    }

    private async Task DetectAsync()
    {
        var detector = new PlaybackDetector();
        var screen = new ScreenPlayback();
        var gate = new TransportGate();
        var previousDetection = Config.Options.Detection;
        ScreenCalibration? previousCalibration = null;
        ScriptBridge.Reading? lastReading = null;
        var previousActivity = TimelineActivity.Unavailable;
        string? lastConnection = null;
        Configuration? previousConfig = null;
        long previousEngagement = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(12));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var config = Config;
                var options = config.Options;
                var now = Clock.Now;
                var suspended = Suspended || Volatile.Read(ref _calibrating);
                if (previousDetection != options.Detection || previousCalibration != options.Calibration)
                {
                    detector.Observe(null, now);
                    screen.Reset();
                    lastReading = null;
                    previousActivity = TimelineActivity.Unavailable;
                    gate.Observe(TimelineActivity.Unavailable, false, now, TimeSpan.Zero, TimeSpan.Zero);
                    previousDetection = options.Detection;
                    previousCalibration = options.Calibration;
                }

                string connection;
                TimelineActivity activity;
                if (options.Detection == DetectionMode.ScreenIndicator)
                {
                    (activity, connection) = screen.Read(options.Calibration, now);
                }
                else
                {
                    var reading = options.Detection == DetectionMode.StudioLocal ? _studio.Latest : _menu.Latest;
                    if (reading is null || now - reading.At > TimeSpan.FromMilliseconds(240))
                    {
                        connection = options.Detection == DetectionMode.StudioLocal
                            ? "Waiting for Resolve Studio local scripting"
                            : "Waiting for Resolve Workspace script";
                        previousActivity = detector.Observe(null, now);
                        lastReading = null;
                    }
                    else
                    {
                        connection = reading.Sample.Status;
                        if (!ReferenceEquals(reading, lastReading))
                        {
                            previousActivity = detector.Observe(reading.Sample.Point, reading.At);
                            lastReading = reading;
                        }
                    }

                    activity = previousActivity;
                    if (options.Calibration is not null)
                    {
                        var visual = screen.Read(options.Calibration, now);
                        if (visual.Activity != TimelineActivity.Unavailable)
                        {
                            activity = visual.Activity;
                            connection = reading?.Sample.Point is not null && now - reading.At <= TimeSpan.FromMilliseconds(240)
                                ? connection + " · screen transport"
                                : "Connected · screen fallback";
                        }
                    }
                }

                gate.Observe(activity, options.Enabled && !suspended, now,
                    TimeSpan.FromMilliseconds(options.PauseDelay), TimeSpan.FromMilliseconds(options.ResumeDelay));

                var engagement = gate.Engaged ? gate.Engagement : 0;
                if (previousEngagement != engagement || !ReferenceEquals(previousConfig, config))
                {
                    _media.SetPlan(new MediaPlan(engagement, options.Mode, config.SelectedApps,
                        options.DuckVolume / 100f));
                    previousEngagement = engagement;
                    previousConfig = config;
                }

                var status = new EngineStatus(activity, connection, suspended);
                if (Status != status)
                {
                    Volatile.Write(ref _status, status);
                }

                if (connection != lastConnection)
                {
                    lastConnection = connection;
                    _files.Log($"Resolve detector · {connection}");
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _media.SetPlan(MediaPlan.Inactive);
            Volatile.Write(ref _status, new EngineStatus(TimelineActivity.Unavailable, "Detection error · see Diagnostics", false));
            _files.Log($"Resolve detector failed ({error.GetType().Name})");
        }
    }

    private sealed record Configuration(Settings Options, FrozenSet<string> SelectedApps)
    {
        internal static Configuration From(Settings options) =>
            new(options, options.SelectedApps.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }
}
