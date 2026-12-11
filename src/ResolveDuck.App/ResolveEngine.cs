using System.Collections.Frozen;
using ResolveDuck.App.Media;
using ResolveDuck.App.Platform;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App;

internal sealed record EngineStatus(TimelineActivity Activity, string Connection, bool Suspended,
    string Active = "No confirmed transport", string Signals = "");

internal sealed class ResolveEngine
{
    private readonly LocalFiles _files;
    private readonly MediaWorker _media;
    private readonly ResolvePlaybackTrace _trace = new();
    private readonly ScriptBridge _menu;
    private readonly ScriptBridge _studio;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _tasks;
    private readonly string _menuPrefix;
    private Configuration _configuration;
    private EngineStatus _status = new(TimelineActivity.Unavailable, "Starting detector", false);
    private VisualSample? _visual;
    private bool _suspended;
    private bool _calibrating;
    private TransportHint? _hint;

    internal EngineStatus Status => Volatile.Read(ref _status);
    internal DetectedApp[] Apps => _media.Apps;
    internal string MediaStatus => _media.Status;
    internal string MediaDiagnostics => _media.Diagnostics;
    internal string DiagnosticTrace => _trace.DescribeRecent();

    internal bool Suspended
    {
        get => Volatile.Read(ref _suspended);
        set
        {
            Volatile.Write(ref _suspended, value);
            if (value)
            {
                _media.CancelTest();
            }
        }
    }

    internal bool Calibrating
    {
        set
        {
            Volatile.Write(ref _calibrating, value);
            if (value)
            {
                _media.CancelTest();
            }
        }
    }

    internal ResolveEngine(LocalFiles files, Settings settings)
    {
        _files = files;
        _configuration = Configuration.From(settings);
        _media = new MediaWorker(files.Log);
        _menuPrefix = $"ResolveDuck-{files.UserKey}-menu";
        var studioPrefix = $"ResolveDuck-{files.UserKey}-studio";
        _menu = new ScriptBridge("Workspace", _menuPrefix, "menu", files.Log, trace: _trace);
        var windowProbe = new StudioWindowStateProbe();
        _studio = new ScriptBridge("Studio", studioPrefix, "studio", files.Log,
            directDiagnostic: () => IsNativeDiagnostic(Config.Options.Detection), studioWindowState: windowProbe.Read, trace: _trace);
        var fuScript = new StudioScript(studioPrefix, UseStudioWorker,
            () => _studio.State.Phase == BridgePhase.Listening,
            () => _studio.State.Phase == BridgePhase.Ready, files.Log);
        EnableEndpoints(settings.Detection);

        _tasks =
        [
            Task.Run(() => _menu.RunAsync(_stop.Token)),
            Task.Run(() => _studio.RunAsync(_stop.Token)),
            Task.Run(() => fuScript.RunAsync(_stop.Token)),
            Task.Run(MonitorVisualAsync),
            Task.Run(DetectAsync),
            Task.Run(() => _media.RunAsync(() => Config.Options.Mode))
        ];
    }

    private Configuration Config => Volatile.Read(ref _configuration);

    internal void Apply(Settings settings)
    {
        var wasDiagnostic = IsNativeDiagnostic(Config.Options.Detection);
        var diagnostic = IsNativeDiagnostic(settings.Detection);
        Volatile.Write(ref _configuration, Configuration.From(settings));
        EnableEndpoints(settings.Detection);
        if (wasDiagnostic != diagnostic)
        {
            Volatile.Write(ref _hint, null);
            _studio.ResetTimingComparison();
            _studio.Restart();
        }

        if (!settings.Enabled || diagnostic)
        {
            _media.CancelTest();
        }
    }

    private void EnableEndpoints(DetectionMode mode)
    {
        _menu.Enable(mode is DetectionMode.MenuScript or DetectionMode.HybridAutomatic);
        _studio.Enable(mode is DetectionMode.StudioLocal or DetectionMode.StudioLocalDiagnostic or DetectionMode.HybridAutomatic);
    }

    private bool PreferWorkspace(ScriptBridge.Snapshot workspace) =>
        workspace.Phase == BridgePhase.Ready && workspace.Latest?.Raw != "NO_RESOLVE";

    private static bool IsNativeDiagnostic(DetectionMode mode) => mode == DetectionMode.StudioLocalDiagnostic;

    private bool UseStudioWorker() => Config.Options.Detection is DetectionMode.StudioLocal or DetectionMode.StudioLocalDiagnostic ||
        (Config.Options.Detection == DetectionMode.HybridAutomatic && !PreferWorkspace(_menu.State));

    internal void ObserveShortcut(TransportKey key, nint window)
    {
        var at = Clock.Now;
        _trace.RecordKeyboard(key, at);
        if (!IsNativeDiagnostic(Config.Options.Detection))
        {
            Volatile.Write(ref _hint, new TransportHint(key, window, at));
        }
    }

    internal void TestFadeOut()
    {
        var config = Config;
        if (!config.Options.Enabled || Suspended || Volatile.Read(ref _calibrating) ||
            IsNativeDiagnostic(config.Options.Detection))
        {
            _files.Log("Fade test · enable media control and finish diagnostics or calibration first");
            return;
        }

        _media.TestFadeOut(config.SelectedApps, config.Options.Transition);
    }

    internal void TestFadeIn() => _media.TestFadeIn();

    internal void ResetStudioTimingComparison()
    {
        if (!IsNativeDiagnostic(Config.Options.Detection))
        {
            return;
        }

        _studio.ResetTimingComparison();
        _studio.Restart();
        _files.Log("Native timing comparison reset · rebinding the Resolve timeline");
    }

    internal void InstallMenuScript()
    {
        Directory.CreateDirectory(LocalFiles.MenuDirectory);
        var destination = Path.Combine(LocalFiles.MenuDirectory, "ResolveDuck.lua");
        var temp = destination + ".tmp";
        File.WriteAllText(temp, ScriptBridge.ScriptWithPrefix(_menuPrefix, "menu"));
        File.Move(temp, destination, overwrite: true);
        _files.Log($"Installed Workspace script ({ScriptBridge.Protocol}) · {destination}");

        var global = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var support in new[] { "", "Support" })
        {
            var other = Path.Combine(global, "Blackmagic Design", "DaVinci Resolve", support,
                "Fusion", "Scripts", "Utility", "ResolveDuck.lua");
            if (File.Exists(other))
            {
                _files.Log($"Another Workspace script has the same name · {other}. Use the updated per-user copy.");
            }
        }
    }

    internal async Task TestBridgeAsync(bool workspace)
    {
        var bridge = workspace ? _menu : _studio;
        var mode = Config.Options.Detection;
        if (workspace ? mode is not (DetectionMode.MenuScript or DetectionMode.HybridAutomatic) :
            mode is not (DetectionMode.StudioLocal or DetectionMode.StudioLocalDiagnostic or DetectionMode.HybridAutomatic))
        {
            _files.Log($"{bridge.Name} test · select its detection mode and try again");
            return;
        }

        if (!workspace && mode == DetectionMode.HybridAutomatic && PreferWorkspace(_menu.State))
        {
            _files.Log("Studio test · Hybrid is using Workspace. Select Local scripting to test Studio directly.");
            return;
        }

        var started = Clock.Now;
        do
        {
            var current = bridge.State;
            if (current.Phase == BridgePhase.Ready && current.Latest is { } reading && reading.At >= started &&
                reading.CachedProbe == IsNativeDiagnostic(mode))
            {
                _files.Log($"{bridge.Name} test · {reading.Sample.Status} · {reading.Latency.TotalMilliseconds:F1} ms");
                return;
            }
            await Task.Delay(75).ConfigureAwait(false);
        } while (Clock.Now - started < TimeSpan.FromSeconds(2));

        _files.Log($"{bridge.Name} test · no fresh sample · {DescribeBridge(bridge.Name, bridge.State, Clock.Now)}");
    }

    internal void TestScreen()
    {
        if (IsNativeDiagnostic(Config.Options.Detection))
        {
            _files.Log("Screen test unavailable in native-only diagnostics");
            return;
        }

        _files.Log($"Screen test · {DescribeScreen(Volatile.Read(ref _visual)?.Reading ?? ScreenReading.Unknown("Waiting for capture"))}");
    }

    internal void TestMediaPause()
    {
        var configuration = Config;
        if (IsNativeDiagnostic(configuration.Options.Detection))
        {
            _files.Log("Media test unavailable in native-only diagnostics");
            return;
        }

        if (!configuration.Options.Enabled || Suspended || Volatile.Read(ref _calibrating))
        {
            _files.Log("Media test · enable control and finish calibration before testing");
            return;
        }

        _media.TestPause(configuration.SelectedApps);
    }
    internal void TestMediaResume()
    {
        if (!IsNativeDiagnostic(Config.Options.Detection))
        {
            _media.TestResume();
        }
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        _media.Stop();
        try
        {
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _files.Log($"Shutdown could not finish cleanly ({error.GetType().Name})");
        }

        _stop.Dispose();
    }

    private async Task MonitorVisualAsync()
    {
        var screen = new ScreenPlayback();
        var previous = new VisualCalibration(null, null);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(24));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var now = Clock.Now;
                var options = Config.Options;
                if (IsNativeDiagnostic(options.Detection))
                {
                    if (Volatile.Read(ref _visual) is not null)
                    {
                        Volatile.Write(ref _visual, null);
                        screen.Reset();
                        _trace.RecordVisual(TimelineActivity.Unavailable, now);
                    }

                    continue;
                }

                var calibration = new VisualCalibration(options.Calibration, options.ReverseCalibration);
                if (calibration != previous)
                {
                    screen.Reset();
                    previous = calibration;
                }

                var hint = Volatile.Read(ref _hint);
                if (hint is not null && now - hint.At > TimeSpan.FromMilliseconds(275))
                {
                    hint = null;
                }

                ScreenReading reading;
                try
                {
                    reading = screen.Read(calibration.Forward, calibration.Reverse, hint, now);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception
                    or System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException)
                {
                    screen.Reset();
                    reading = ScreenReading.Unknown($"Screen capture error · {error.GetType().Name}");
                    _files.Log($"{reading.Status} · {error.Message}");
                }

                var observedAt = Clock.Now;
                _trace.RecordVisual(reading.Activity, observedAt);
                Volatile.Write(ref _visual, new VisualSample(calibration, reading, observedAt));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private async Task DetectAsync()
    {
        var detector = new TimecodeEvidence();
        var gate = new TransportGate();
        ScriptBridge.Reading? lastReading = null;
        var timecode = TimelineActivity.Unavailable;
        var lastDecision = default(TransportDecision);
        var lastEvidence = TimeSpan.Zero;
        string? lastConnection = null;
        Configuration? previousConfig = null;
        DetectionMode? previousMode = null;
        long previousEngagement = 0;
        TimelineActivity? previousTransport = null;
        bool previousForcedRestore = false;
        var nextDiagnostics = TimeSpan.Zero;
        var signals = "";
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(12));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var config = Config;
                var options = config.Options;
                var now = Clock.Now;
                var diagnostic = IsNativeDiagnostic(options.Detection);
                if (previousMode != options.Detection)
                {
                    timecode = detector.Observe(null, now);
                    lastReading = null;
                    previousMode = options.Detection;
                    nextDiagnostics = TimeSpan.Zero;
                }

                var suspended = Suspended || Volatile.Read(ref _calibrating);
                var workspace = _menu.State;
                var studio = _studio.State;
                var source = options.Detection switch
                {
                    DetectionMode.MenuScript => _menu,
                    DetectionMode.StudioLocal or DetectionMode.StudioLocalDiagnostic => _studio,
                    DetectionMode.HybridAutomatic => PreferWorkspace(workspace) ? _menu : _studio,
                    _ => null
                };
                var api = source == _menu ? workspace : source == _studio ? studio : null;
                var reading = api?.Latest;
                var fresh = api?.Phase == BridgePhase.Ready && !api.Busy(now) &&
                    reading?.Sample.Point is not null && reading.CachedProbe == diagnostic &&
                    now - reading.At <= TimeSpan.FromMilliseconds(165);
                if (!fresh)
                {
                    if (lastReading is not null)
                    {
                        timecode = detector.Observe(null, now);
                        lastReading = null;
                    }
                }
                else if (!ReferenceEquals(reading, lastReading))
                {
                    timecode = detector.Observe(reading!.Sample.Point, reading.At);
                    lastReading = reading;
                }

                var capture = Volatile.Read(ref _visual);
                var screen = diagnostic ? ScreenReading.Unknown("Disabled in native-only diagnostics") :
                    capture is not null &&
                    capture.Calibration == new VisualCalibration(options.Calibration, options.ReverseCalibration) &&
                    now - capture.At <= TimeSpan.FromMilliseconds(120)
                    ? capture.Reading : ScreenReading.Unknown("Waiting for independent screen sample");
                var decision = HybridTransport.Decide(timecode, fresh, screen.Activity,
                    screen.ShortcutConfirmed, screen.DualCalibration, allowVisual: !diagnostic);
                var usingScreen = decision.Source is TransportSource.Visual or TransportSource.VisualWithShortcut;
                var fallback = usingScreen && source is not null;
                var visualLabel = fallback ? "Screen fallback" : "Screen transport";
                var connection = ConnectionText(source, api, screen, fresh, now);
                var active = decision.Source switch
                {
                    TransportSource.Visual => visualLabel,
                    TransportSource.VisualWithShortcut => $"{visualLabel} + shortcut",
                    TransportSource.Timecode => diagnostic ? "Native API · cached timecode" : $"{source?.Name} API · timecode",
                    _ => "No confirmed transport"
                };

                if (decision != lastDecision || connection != lastConnection)
                {
                    _files.Log($"Transport {lastDecision.Activity} → {decision.Activity} · {active} · {connection} · {DescribeScreen(screen)}");
                    lastDecision = decision;
                    lastConnection = connection;
                    nextDiagnostics = TimeSpan.Zero;
                }

                if (now >= nextDiagnostics)
                {
                    var input = diagnostic ? null : Volatile.Read(ref _hint);
                    var key = input is not null && now - input.At <= TimeSpan.FromMilliseconds(275) ? input.Key.ToString() : "—";
                    signals = $"Selected: {DetectionName(options.Detection)}   |   Active: {active}" +
                        $"\n{DescribeBridge("Studio", studio, now)}";
                    signals += diagnostic
                        ? $"\n{_studio.StudioTimingComparison}\nScreen inference, keyboard inference and media control disabled"
                        : $"\n{DescribeBridge("Workspace", workspace, now)}\n{DescribeScreen(screen)}   |   Key: {key}";
                    nextDiagnostics = now + TimeSpan.FromMilliseconds(200);
                }

                var enabled = options.Enabled && !suspended && !diagnostic;
                if (decision.Activity != TimelineActivity.Unavailable)
                {
                    lastEvidence = now;
                }

                // Keep an already-owned pause through a short evidence handoff. Missing evidence
                // cannot engage the gate, and the displayed transport remains Unavailable.
                if (!enabled || decision.Activity != TimelineActivity.Unavailable || !gate.Engaged ||
                    now - lastEvidence > TimeSpan.FromMilliseconds(135))
                {
                    gate.Observe(decision.Activity, enabled, now,
                        TimeSpan.FromMilliseconds(options.PauseDelay), TimeSpan.FromMilliseconds(options.ResumeDelay));
                }

                var engagement = gate.Engaged ? gate.Engagement : 0;
                // Loss of transport evidence releases through the normal fade. Explicit
                // disable/suspension and fatal errors use immediate restoration.
                var forceRestore = !enabled;
                if (previousEngagement != engagement || !ReferenceEquals(previousConfig, config) ||
                    previousTransport != decision.Activity || previousForcedRestore != forceRestore)
                {
                    _media.SetPlan(new MediaPlan(engagement, options.Mode, config.SelectedApps, options.DuckVolume / 100f,
                        options.Transition, forceRestore, decision.Activity));
                    previousEngagement = engagement;
                    previousConfig = config;
                    previousTransport = decision.Activity;
                    previousForcedRestore = forceRestore;
                }

                Volatile.Write(ref _status, new EngineStatus(decision.Activity, connection, suspended, active, signals));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _media.SetPlan(MediaPlan.Inactive with { RestoreImmediately = true });
            Volatile.Write(ref _status, new EngineStatus(TimelineActivity.Unavailable, "Detection error · see Diagnostics", false));
            _files.Log($"Resolve detector failed · {error.GetType().Name} · {error.Message}");
        }
    }

    private static string ConnectionText(ScriptBridge? source, ScriptBridge.Snapshot? api, ScreenReading screen,
        bool fresh, TimeSpan now)
    {
        if (source is null || api is null)
        {
            return screen.Activity != TimelineActivity.Unavailable ? "Screen controls recognized" : screen.Status;
        }

        return api.Phase switch
        {
            BridgePhase.Ready when api.Busy(now) => $"{source.Name} API busy",
            BridgePhase.Ready when fresh => $"{api.Latest!.Sample.Status} · {source.Name}",
            BridgePhase.Ready => api.Latest?.Sample.Point is null
                ? api.Latest?.Sample.Status ?? $"{source.Name} handshake accepted"
                : $"{source.Name} waiting for fresh timecode",
            BridgePhase.Handshake => $"{source.Name} handshake pending",
            BridgePhase.Fault => $"{source.Name} connection failed · see Diagnostics",
            _ => source.Name == "Workspace" ? "Waiting for Workspace script" : "Waiting for Studio Local scripting"
        };
    }

    private static string DescribeBridge(string name, ScriptBridge.Snapshot state, TimeSpan now)
    {
        var contact = state.LastContact?.ToString("HH:mm:ss.fff") ?? "—";
        var timecode = state.Latest is { Sample.Point: not null } reading
            ? reading.Raw[(reading.Raw.LastIndexOf('\t') + 1)..] : "—";
        var latency = state.Latest is not null ? $"{state.Latest.Latency.TotalMilliseconds:F1} ms" : "—";
        var pending = state.Pending is { } request && state.Busy(now)
            ? $" · {request.Method} pending {(now - request.MethodStarted).TotalMilliseconds:F0} ms" : "";
        var phase = state.Phase == BridgePhase.Ready ? $"{ScriptBridge.Protocol} handshake accepted" : state.Phase.ToString();
        var detail = string.IsNullOrEmpty(state.Detail) ? "" : $"\n{state.Detail}";
        var timings = string.IsNullOrEmpty(state.Timings) ? "" : $"\n{name} calls: {state.Timings}";
        return $"{name}: {phase} · last contact {contact} · TC {timecode} · API {latency} · {state.Timeouts} timeouts{pending}{detail}{timings}";
    }

    private static string DescribeScreen(ScreenReading screen)
    {
        var forward = DescribeMatch(screen.Forward);
        var reverse = screen.Reverse is { } match ? DescribeMatch(match) : "uncalibrated";
        return $"Screen: {screen.Activity} · forward {forward} · reverse {reverse} · {screen.Status}";
    }

    private static string DescribeMatch(IndicatorMatch match) => match.Activity == TimelineActivity.Unavailable
        ? "unknown" : $"{match.Activity} ({match.Confidence:P0} match)";

    private static string DetectionName(DetectionMode mode) => mode switch
    {
        DetectionMode.HybridAutomatic => "Hybrid — Automatic",
        DetectionMode.MenuScript => "Workspace script",
        DetectionMode.StudioLocal => "Local scripting + visual fallback",
        DetectionMode.StudioLocalDiagnostic => "Local scripting only · diagnostic",
        _ => "Screen transport"
    };

    private readonly record struct VisualCalibration(ScreenCalibration? Forward, ScreenCalibration? Reverse);
    private sealed record VisualSample(VisualCalibration Calibration, ScreenReading Reading, TimeSpan At);
    private sealed record Configuration(Settings Options, FrozenSet<string> SelectedApps)
    {
        internal static Configuration From(Settings options) =>
            new(options, options.SelectedApps.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }
}
