using System.Collections.Frozen;
using ResolveDuck.App.Media;
using ResolveDuck.App.Platform;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App;

internal sealed record EngineStatus(TimelineActivity Activity, string Connection, bool Suspended, string Signals = "");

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
    private TransportHint? _hint;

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
        _menu = new ScriptBridge("Workspace", _menuPrefix,
            () => Config.Options.Detection is DetectionMode.MenuScript or DetectionMode.HybridAutomatic, files.Log);
        _studio = new ScriptBridge("Studio", studioPrefix, UseStudioWorker, files.Log);
        _fuScript = new StudioScript(studioPrefix, UseStudioWorker, () => _studio.Connected, files.Log);

        _detectionTasks =
        [
            Task.Run(() => _menu.RunAsync(_stop.Token)),
            Task.Run(() => _studio.RunAsync(_stop.Token)),
            Task.Run(() => _fuScript.RunAsync(_stop.Token)),
            Task.Run(DetectAsync)
        ];
        _mediaTask = Task.Run(() => _media.RunAsync(() => Config.Options.Mode));
    }

    private bool UseStudioWorker() => Config.Options.Detection == DetectionMode.StudioLocal ||
        (Config.Options.Detection == DetectionMode.HybridAutomatic && !_menu.Connected);

    internal void ObserveShortcut(TransportKey key, nint window)
    {
        if (Config.Options.Detection == DetectionMode.HybridAutomatic)
        {
            Volatile.Write(ref _hint, new TransportHint(key, window, Clock.Now));
        }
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
        ScreenCalibration? previousReverse = null;
        ScriptBridge.Reading? lastReading = null;
        var previousActivity = TimelineActivity.Unavailable;
        string? lastConnection = null;
        var lastDecision = default(TransportDecision);
        var nextDiagnostics = TimeSpan.Zero;
        string signals = "";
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
                if (previousDetection != options.Detection || previousCalibration != options.Calibration ||
                    previousReverse != options.ReverseCalibration)
                {
                    detector.Observe(null, now);
                    screen.Reset();
                    lastReading = null;
                    previousActivity = TimelineActivity.Unavailable;
                    gate.Observe(TimelineActivity.Unavailable, false, now, TimeSpan.Zero, TimeSpan.Zero);
                    previousDetection = options.Detection;
                    previousCalibration = options.Calibration;
                    previousReverse = options.ReverseCalibration;
                }

                var bridge = options.Detection switch
                {
                    DetectionMode.MenuScript => _menu,
                    DetectionMode.StudioLocal => _studio,
                    DetectionMode.HybridAutomatic => _menu.Connected ? _menu : _studio,
                    _ => null
                };
                var reading = bridge?.Latest;
                var pending = bridge?.Pending;
                var busy = pending is not null && now - pending.Started >= ScriptBridge.ResponseBudget;
                var fresh = !busy && reading?.Sample.Point is not null &&
                    now - reading.At <= TimeSpan.FromMilliseconds(165);

                if (!fresh)
                {
                    if (lastReading is not null)
                    {
                        previousActivity = detector.Observe(null, now);
                        lastReading = null;
                    }
                }
                else if (!ReferenceEquals(reading, lastReading))
                {
                    previousActivity = detector.Observe(reading!.Sample.Point, reading.At);
                    lastReading = reading;
                }

                var hint = options.Detection == DetectionMode.HybridAutomatic ? Volatile.Read(ref _hint) : null;
                if (hint is not null && now - hint.At > TimeSpan.FromMilliseconds(275))
                {
                    hint = null;
                }

                var visual = screen.Read(options.Calibration, options.ReverseCalibration, hint, now);
                var decision = HybridTransport.Decide(previousActivity, fresh, visual.Activity,
                    visual.ShortcutConfirmed, visual.DualCalibration);
                var connection = bridge is null ? visual.Status :
                    ConnectionText(options, bridge, reading, busy, decision);

                if (decision != lastDecision || connection != lastConnection || now >= nextDiagnostics)
                {
                    signals = Describe(bridge, reading, pending, busy, fresh, previousActivity, visual, hint, decision, now);
                    nextDiagnostics = now + TimeSpan.FromMilliseconds(250);
                }

                if (decision != lastDecision || connection != lastConnection)
                {
                    _files.Log($"Transport {lastDecision.Activity} → {decision.Activity} · {connection} · {signals}");
                    lastDecision = decision;
                    lastConnection = connection;
                }

                gate.Observe(decision.Activity, options.Enabled && !suspended, now,
                    TimeSpan.FromMilliseconds(options.PauseDelay), TimeSpan.FromMilliseconds(options.ResumeDelay));

                var engagement = gate.Engaged ? gate.Engagement : 0;
                if (previousEngagement != engagement || !ReferenceEquals(previousConfig, config))
                {
                    _media.SetPlan(new MediaPlan(engagement, options.Mode, config.SelectedApps,
                        options.DuckVolume / 100f));
                    previousEngagement = engagement;
                    previousConfig = config;
                }

                var status = new EngineStatus(decision.Activity, connection, suspended, signals);
                if (Status != status)
                {
                    Volatile.Write(ref _status, status);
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

    private static string ConnectionText(Settings options, ScriptBridge bridge, ScriptBridge.Reading? reading,
        bool busy, TransportDecision decision)
    {
        if (busy)
        {
            return reading?.Sample.Point is not null ? $"{reading.Sample.Status} · API busy" : "Resolve scripting busy";
        }

        if (reading is not null)
        {
            return reading.Sample.Status;
        }

        if (decision.Source is TransportSource.Visual or TransportSource.VisualWithShortcut)
        {
            return "Connected · screen transport";
        }

        return options.Detection switch
        {
            DetectionMode.HybridAutomatic => "Waiting for Resolve • calibrate screen fallback",
            DetectionMode.StudioLocal => "Waiting for Resolve Studio local scripting",
            _ => $"Waiting for Resolve {bridge.Name} script"
        };
    }

    private static string Describe(ScriptBridge? bridge, ScriptBridge.Reading? reading, ScriptBridge.Request? pending,
        bool busy, bool fresh, TimelineActivity timecode, ScreenReading visual, TransportHint? hint,
        TransportDecision decision, TimeSpan now)
    {
        var method = decision.Source switch
        {
            TransportSource.Visual => "Screen · high confidence",
            TransportSource.VisualWithShortcut => "Screen + shortcut · high confidence",
            TransportSource.Timecode => "Timecode cadence · inferred",
            _ => "No confirmed transport"
        };
        var api = reading is null ? "no sample" :
            $"{(fresh ? timecode : TimelineActivity.Unavailable)} · {reading.Latency.TotalMilliseconds:F1} ms round trip";
        if (busy && pending is not null)
        {
            api += $" · {pending.Method} pending {(now - pending.MethodStarted).TotalMilliseconds:F0} ms";
        }

        var timecodeText = reading?.Sample.Point is not null
            ? $" · TC {reading.Raw[(reading.Raw.LastIndexOf('\t') + 1)..]}"
            : "";
        var reverse = visual.Reverse?.ToString() ?? "uncalibrated";
        return $"{method} | {bridge?.Name ?? "API off"}: {api}{timecodeText}" +
            $" | Screen: {visual.Forward}/{reverse} ({visual.Status}) | Key: {hint?.Key.ToString() ?? "—"}" +
            (string.IsNullOrEmpty(bridge?.Timings) ? "" : $"{Environment.NewLine}Last API calls: {bridge.Timings}");
    }

    private sealed record Configuration(Settings Options, FrozenSet<string> SelectedApps)
    {
        internal static Configuration From(Settings options) =>
            new(options, options.SelectedApps.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }
}
