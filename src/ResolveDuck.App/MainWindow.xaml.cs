using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ResolveDuck.App.Media;
using ResolveDuck.App.Platform;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;
using Forms = System.Windows.Forms;

namespace ResolveDuck.App;

public partial class MainWindow : Window
{
    private const int SuspendHotkey = 1;
    private const int CalibrationHotkey = 2;
    private const int HotkeyMessage = 0x0312;
    private const uint CtrlAltNoRepeat = 0x4003;

    private readonly LocalFiles _files;
    private readonly ResolveEngine _engine;
    private readonly Forms.NotifyIcon _tray;
    private readonly ResolveKeyboard _keyboard;
    private readonly WindowIcons _icons = new();
    private readonly DispatcherTimer _update;
    private readonly DispatcherTimer _save;
    private readonly ScreenCapture _calibrationCapture = new();
    private readonly Dictionary<string, string> _appNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Forms.ToolStripMenuItem _traySuspend;

    private Settings _settings;
    private bool _initialized;
    private bool _exiting;
    private bool _canClose;
    private bool _suspendRegistered;
    private nint _hwnd;
    private string? _notice;
    private DateTimeOffset _noticeExpires;
    private AppRow[] _shownApps = [];
    private int _calibrationStep;
    private bool _calibratingReverse;
    private TimeSpan _calibrationExpires;
    private ScreenCapture.Location? _location;
    private byte[]? _stoppedSample;

    internal MainWindow(LocalFiles files)
    {
        _files = files;
        _settings = files.Load();
        InitializeComponent();

        Master.IsChecked = _settings.Enabled;
        PauseMode.IsChecked = _settings.Mode == MediaMode.PauseResume;
        DuckMode.IsChecked = _settings.Mode == MediaMode.VolumeDucking;
        DetectionPicker.SelectedIndex = _settings.Detection switch
        {
            DetectionMode.MenuScript => 1,
            DetectionMode.StudioLocal => 2,
            DetectionMode.ScreenIndicator => 3,
            DetectionMode.StudioLocalDiagnostic => 4,
            _ => 0
        };
        DuckVolume.Value = _settings.DuckVolume;
        PopulateAudioTiming(_settings);
        AtLogon.IsChecked = _settings.StartWithWindows;
        ToTray.IsChecked = _settings.MinimizeToTray;
        HotkeyEnabled.IsChecked = _settings.ShortcutEnabled;

        _engine = new ResolveEngine(files, _settings);
        _keyboard = new ResolveKeyboard(_engine.ObserveShortcut);
        _traySuspend = new Forms.ToolStripMenuItem("Suspend");
        _traySuspend.Click += (_, _) => Dispatch(() => ToggleSuspend(this, new RoutedEventArgs()));
        _tray = CreateTray();
        _update = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => RefreshUi(), Dispatcher);
        _save = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(260) };
        _save.Tick += (_, _) => SaveSettings();
        Closing += OnClosing;
        StateChanged += OnWindowStateChanged;
        _initialized = true;
        RefreshSettingsUi();
        RefreshUi();
        files.Log("ResolveDuck started");
    }

    internal void Start(bool trayOnly)
    {
        Width = Math.Min(Width, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(_hwnd)?.AddHook(HandleMessage);
        var dark = 1;
        if (DwmSetWindowAttribute(_hwnd, 20, ref dark, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(_hwnd, 19, ref dark, sizeof(int));
        }

        ConfigureSuspendShortcut();
        UpdateIcons();
        if (!_keyboard.Register(_hwnd))
        {
            _files.Log("Raw Input registration failed · visual confirmation remains active");
        }

        if (!trayOnly)
        {
            Show();
        }
    }

    private Forms.NotifyIcon CreateTray()
    {
        var items = new Forms.ContextMenuStrip();
        items.Items.Add("Open ResolveDuck", null, (_, _) => Dispatch(ShowFromTray));
        items.Items.Add(_traySuspend);
        items.Items.Add(new Forms.ToolStripSeparator());
        items.Items.Add("Exit", null, (_, _) => Dispatch(() => _ = ExitAsync()));

        var tray = new Forms.NotifyIcon
        {
            Icon = WindowIcons.TrayIcon(),
            ContextMenuStrip = items,
            Text = "ResolveDuck",
            Visible = true
        };
        tray.DoubleClick += (_, _) => Dispatch(ShowFromTray);
        return tray;
    }

    private void UpdateIcons()
    {
        var workArea = Forms.Screen.FromHandle(_hwnd).WorkingArea;
        var scale = WindowIcons.Dpi(_hwnd) / 96d;
        if (WindowState == WindowState.Normal)
        {
            Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width / scale));
            Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height / scale));
        }

        _icons.Apply(_hwnd);
        var previous = _tray.Icon;
        _tray.Icon = WindowIcons.TrayIcon();
        previous?.Dispose();
    }

    private void Dispatch(Action action) => Dispatcher.BeginInvoke(action);

    private void ShowFromTray()
    {
        if (_exiting)
        {
            return;
        }

        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnWindowStateChanged(object? sender, EventArgs args)
    {
        if (!_settings.MinimizeToTray || WindowState != WindowState.Minimized || _exiting)
        {
            return;
        }

        Hide();
        ShowInTaskbar = false;
    }

    private void SettingsChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized || _exiting)
        {
            return;
        }

        var detection = DetectionPicker.SelectedIndex switch
        {
            1 => DetectionMode.MenuScript,
            2 => DetectionMode.StudioLocal,
            3 => DetectionMode.ScreenIndicator,
            4 => DetectionMode.StudioLocalDiagnostic,
            _ => DetectionMode.HybridAutomatic
        };
        var start = AtLogon.IsChecked == true;
        if (start != _settings.StartWithWindows)
        {
            try
            {
                LocalFiles.ConfigureStartup(start);
            }
            catch (Exception error)
            {
                start = _settings.StartWithWindows;
                AtLogon.IsChecked = start;
                Notify($"Startup setting could not be changed ({error.GetType().Name})");
            }
        }

        var priorShortcut = _settings.ShortcutEnabled;
        var priorDetection = _settings.Detection;
        ChangeSettings(_settings with
        {
            Enabled = Master.IsChecked == true,
            Detection = detection,
            Mode = DuckMode.IsChecked == true ? MediaMode.VolumeDucking : MediaMode.PauseResume,
            DuckVolume = (int)DuckVolume.Value,
            PauseDelay = (int)PauseDelay.Value,
            ResumeDelay = (int)ResumeDelay.Value,
            Transition = new FadeSettings(SmoothTransitions.IsChecked == true,
                (int)FadeOutDuration.Value, (int)FadeInDuration.Value,
                FadeCurvePicker.SelectedValue is FadeCurve curve ? curve : FadeSettings.Default.Curve),
            StartWithWindows = start,
            MinimizeToTray = ToTray.IsChecked == true,
            ShortcutEnabled = HotkeyEnabled.IsChecked == true
        });
        if (priorShortcut != _settings.ShortcutEnabled)
        {
            ConfigureSuspendShortcut();
        }

        if (detection != priorDetection && _calibrationStep != 0)
        {
            FinishCalibration();
        }
    }

    private void PopulateAudioTiming(Settings settings)
    {
        PauseDelay.Value = settings.PauseDelay;
        ResumeDelay.Value = settings.ResumeDelay;
        SmoothTransitions.IsChecked = settings.Transition.Enabled;
        FadeOutDuration.Value = settings.Transition.FadeOutMilliseconds;
        FadeInDuration.Value = settings.Transition.FadeInMilliseconds;
        FadeCurvePicker.SelectedValue = settings.Transition.Curve;
    }

    private void ResetAudioTiming(object sender, RoutedEventArgs args)
    {
        var defaults = _settings with
        {
            PauseDelay = Settings.DefaultPauseDelay,
            ResumeDelay = Settings.DefaultResumeDelay,
            Transition = FadeSettings.Default
        };

        _initialized = false;
        try
        {
            PopulateAudioTiming(defaults);
        }
        finally
        {
            _initialized = true;
        }

        ChangeSettings(defaults);
        Notify("Audio transitions and delays reset to defaults");
    }

    private void AppSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not CheckBox { Tag: string key } box)
        {
            return;
        }

        var apps = _settings.SelectedApps.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (box.IsChecked == true)
        {
            apps.Add(key);
        }
        else
        {
            apps.Remove(key);
        }

        ChangeSettings(_settings with { SelectedApps = apps.Order(StringComparer.OrdinalIgnoreCase).ToArray() });
    }

    private void ChangeSettings(Settings settings)
    {
        _settings = settings;
        _engine.Apply(settings);
        _save.Stop();
        _save.Start();
        RefreshSettingsUi();
        RefreshUi();
    }

    private void SaveSettings()
    {
        _save.Stop();
        try
        {
            _files.Save(_settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify($"Settings could not be saved ({error.GetType().Name})");
        }
    }

    private void RefreshSettingsUi()
    {
        var nativeDiagnostic = _settings.Detection == DetectionMode.StudioLocalDiagnostic;
        var transitions = _settings.Transition;
        Master.Content = _settings.Enabled ? "Enabled" : "Disabled";
        DuckVolumeLabel.Text = $"{_settings.DuckVolume}%";
        PauseDelayLabel.Text = $"{_settings.PauseDelay} ms";
        ResumeDelayLabel.Text = $"{_settings.ResumeDelay} ms";
        FadeOutLabel.Text = $"{transitions.FadeOutMilliseconds} ms";
        FadeInLabel.Text = $"{transitions.FadeInMilliseconds} ms";
        FadeOutPreview.Points = BuildFadePreview(transitions.Curve, transitions.FadeOutMilliseconds, fadeIn: false);
        FadeInPreview.Points = BuildFadePreview(transitions.Curve, transitions.FadeInMilliseconds, fadeIn: true);
        FadePreview.Opacity = transitions.Enabled ? 1 : 0.6;
        TestFadeOutButton.IsEnabled = transitions.Enabled && !nativeDiagnostic;
        TestFadeInButton.IsEnabled = transitions.Enabled && !nativeDiagnostic;
        DuckingLevel.Visibility = _settings.Mode == MediaMode.VolumeDucking ? Visibility.Visible : Visibility.Collapsed;
        InstallScriptButton.Visibility = _settings.Detection is DetectionMode.MenuScript or DetectionMode.HybridAutomatic
            ? Visibility.Visible : Visibility.Collapsed;
        DetectionHelp.Text = _settings.Detection switch
        {
            DetectionMode.MenuScript => "Update the script, then run Workspace → Scripts → ResolveDuck in Resolve.",
            DetectionMode.StudioLocal => "Set external scripting to Local in Resolve Studio. Calibrated screen controls can confirm transport when the API stalls.",
            DetectionMode.StudioLocalDiagnostic => "Set external scripting to Local in Resolve Studio. This diagnostic reads GetCurrentTimecode() on a cached timeline with screen, keyboard, and media control disabled. Keep the same timeline and page open while you compare window modes in Diagnostics.",
            DetectionMode.ScreenIndicator => "Keep the calibrated timeline viewer controls visible on screen.",
            _ => "Uses Studio Local or Workspace scripting and the calibrated timeline controls."
        };
        CalibrationCard.Visibility = nativeDiagnostic ? Visibility.Collapsed : Visibility.Visible;
        ResetNativeTimingButton.Visibility = nativeDiagnostic ? Visibility.Visible : Visibility.Collapsed;
        var otherTests = nativeDiagnostic ? Visibility.Collapsed : Visibility.Visible;
        TestWorkspaceButton.Visibility = otherTests;
        TestScreenButton.Visibility = otherTests;
        ProbeButton.Visibility = otherTests;
        TestMediaPauseButton.Visibility = otherTests;
        TestMediaResumeButton.Visibility = otherTests;
        AppHint.Text = nativeDiagnostic ? "Media control is suspended during native diagnostics." :
            _settings.Mode == MediaMode.PauseResume
            ? "Select the Windows media apps ResolveDuck may pause."
            : "Select the Windows audio sessions ResolveDuck may turn down.";
        CalibrateReverseButton.IsEnabled = _settings.Calibration is not null && _calibrationStep == 0;
        ClearCalibrationButton.IsEnabled = (_settings.Calibration is not null || _settings.ReverseCalibration is not null) &&
            _calibrationStep == 0;
        if (_calibrationStep == 0)
        {
            var forward = _settings.Calibration is null ? "Forward needed" : "Forward saved";
            var reverse = _settings.ReverseCalibration is null ? "Reverse optional" : "Reverse saved";
            CalibrationHelp.Text = $"{forward} · {reverse}";
        }
    }

    private static PointCollection BuildFadePreview(FadeCurve curve, int duration, bool fadeIn)
    {
        const int steps = 32;
        const double left = 4, right = 124, top = 4, bottom = 44;
        var points = new PointCollection(steps + 1);
        if (duration == 0)
        {
            var startY = fadeIn ? bottom : top;
            var endY = fadeIn ? top : bottom;
            points.Add(new Point(left, startY));
            points.Add(new Point(left, endY));
            points.Add(new Point(right, endY));
        }
        else
        {
            for (var step = 0; step <= steps; step++)
            {
                var progress = (double)step / steps;
                var amount = FadeSettings.Evaluate(curve, progress);
                var volume = fadeIn ? amount : 1 - amount;
                points.Add(new Point(left + progress * (right - left), bottom - volume * (bottom - top)));
            }
        }

        points.Freeze();
        return points;
    }

    private void RefreshUi()
    {
        if (_calibrationStep != 0 && Clock.Now >= _calibrationExpires)
        {
            FinishCalibration();
            Notify("Calibration timed out. Start it again when Resolve is ready.");
        }

        var status = _engine.Status;
        var nativeDiagnostic = _settings.Detection == DetectionMode.StudioLocalDiagnostic;
        ConnectionLabel.Text = status.Connection;
        ActiveDetector.Text = $"Source · {status.Active}";
        ActivityLabel.Text = status.Activity switch
        {
            TimelineActivity.Playing => "Playing",
            TimelineActivity.Stopped when nativeDiagnostic => "Timecode stationary",
            TimelineActivity.Stopped => "Stopped",
            _ => "Unavailable"
        };
        ActivityDot.Fill = (Brush)FindResource(status.Activity switch
        {
            TimelineActivity.Playing => "Good",
            TimelineActivity.Stopped => "Accent",
            _ => "Muted"
        });
        Suspend.Content = _engine.Suspended ? "Resume control" : "Suspend";
        _traySuspend.Text = (string)Suspend.Content;
        var trayStatus = _engine.Suspended ? "Suspended" : _settings.Enabled ? ActivityLabel.Text : "Disabled";
        _tray.Text = $"ResolveDuck · {trayStatus}";

        if (!IsVisible)
        {
            return;
        }

        Footer.Text = DateTimeOffset.Now < _noticeExpires ? _notice :
            nativeDiagnostic ? "Read-only native diagnostic" :
            _engine.Suspended ? "Control temporarily suspended" :
            !_settings.Enabled ? "Media control disabled" :
            !string.IsNullOrEmpty(_engine.MediaStatus) ? _engine.MediaStatus :
            _settings.ShortcutEnabled && !_suspendRegistered ? "Ctrl+Alt+F9 is unavailable" :
            _suspendRegistered ? "Ctrl+Alt+F9 suspends control" : "";
        RefreshApps(_engine.Apps);
        if (LogText.IsVisible)
        {
            DiagnosticSignals.Text = status.Signals;
            DiagnosticMedia.Text = _engine.MediaDiagnostics;
            var text = _files.RecentLog();
            if (LogText.Text != text)
            {
                var scrollToBottom = LogText.VerticalOffset >= LogText.ExtentHeight - LogText.ViewportHeight - 5;
                LogText.Text = text;
                if (scrollToBottom)
                {
                    LogText.ScrollToEnd();
                }
            }
        }
    }

    private void RefreshApps(IEnumerable<DetectedApp> detected)
    {
        var selected = _settings.SelectedApps.ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<AppRow> rows = [];
        foreach (var app in detected)
        {
            _appNames[app.Identity.Key] = app.Identity.Name;
            var include = selected.Remove(app.Identity.Key);
            var status = _settings.Mode == MediaMode.VolumeDucking
                ? app.AudioSessions == 0 ? "No audio session" : $"{app.AudioSessions} audio"
                : app.Playing > 0 ? $"{app.Playing} playing" : $"{app.PlaybackSessions} available";
            rows.Add(new AppRow(app.Identity.Key, app.Identity.Name, status, include));
        }

        foreach (var key in selected)
        {
            var name = _appNames.GetValueOrDefault(key) ?? (key switch
            {
                "spotify" => "Spotify",
                "chrome" => "Google Chrome",
                "edge" => "Microsoft Edge",
                "firefox" => "Mozilla Firefox",
                _ => key[(key.IndexOf(':') + 1)..]
            });
            rows.Add(new AppRow(key, name, "Offline", true));
        }

        if (!rows.SequenceEqual(_shownApps))
        {
            _shownApps = rows.ToArray();
            AppsList.ItemsSource = _shownApps;
        }

        EmptyApps.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleSuspend(object sender, RoutedEventArgs args)
    {
        if (_exiting)
        {
            return;
        }

        _engine.Suspended = !_engine.Suspended;
        var message = _engine.Suspended ? "Media control suspended" : "Media control resumed";
        Notify(message, showInTray: true);
        RefreshUi();
    }

    private void ConfigureSuspendShortcut()
    {
        if (_hwnd == 0)
        {
            return;
        }

        if (_suspendRegistered)
        {
            UnregisterHotKey(_hwnd, SuspendHotkey);
            _suspendRegistered = false;
        }

        if (_settings.ShortcutEnabled)
        {
            _suspendRegistered = RegisterHotKey(_hwnd, SuspendHotkey, CtrlAltNoRepeat, 0x78);
            if (!_suspendRegistered)
            {
                Notify("Ctrl+Alt+F9 could not be registered. Use Suspend or the tray menu.");
            }
        }
    }

    private nint HandleMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (!_exiting && message == ResolveKeyboard.InputMessage)
        {
            _keyboard.Observe(lParam);
        }

        if (!_exiting && message is 0x02e0 or 0x007e)
        {
            Dispatch(() =>
            {
                if (!_exiting)
                {
                    UpdateIcons();
                }
            });
        }

        if (message == HotkeyMessage && !_exiting)
        {
            switch (wParam.ToInt32())
            {
                case SuspendHotkey:
                    handled = true;
                    ToggleSuspend(this, new RoutedEventArgs());
                    break;
                case CalibrationHotkey when _calibrationStep != 0:
                    handled = true;
                    CaptureCalibrationStep();
                    break;
            }
        }

        return 0;
    }

    private void InstallScript(object sender, RoutedEventArgs args)
    {
        try
        {
            _engine.InstallMenuScript();
            Notify("Script installed. Restart Resolve if Workspace → Scripts does not show ResolveDuck.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify($"Script installation failed ({error.GetType().Name})");
        }
    }

    private void BeginCalibration(object sender, RoutedEventArgs args)
    {
        if (!RegisterHotKey(_hwnd, CalibrationHotkey, CtrlAltNoRepeat, 0x79))
        {
            Notify("Ctrl+Alt+F10 could not be registered. Release it in the other app and try again.");
            return;
        }

        _calibratingReverse = ReferenceEquals(sender, CalibrateReverseButton);
        _engine.Calibrating = true;
        CalibrateButton.IsEnabled = false;
        CalibrateReverseButton.IsEnabled = false;
        ClearCalibrationButton.IsEnabled = false;
        CancelCalibrateButton.Visibility = Visibility.Visible;
        _calibrationStep = 1;
        _calibrationExpires = Clock.Now + TimeSpan.FromSeconds(90);
        var button = _calibratingReverse ? "Reverse Play" : "Play";
        CalibrationHelp.Text = $"1 of 3. Stop the timeline. Point at the timeline viewer’s {button} button and press Ctrl+Alt+F10.";
    }

    private void CaptureCalibrationStep()
    {
        switch (_calibrationStep)
        {
            case 1:
                _location = _calibrationCapture.LocateCursor();
                if (_location is null)
                {
                    CalibrationMessage("Focus Resolve and place the pointer over the timeline Play button before pressing Ctrl+Alt+F10.");
                    return;
                }

                _calibrationStep = 2;
                CalibrationMessage("2 of 3. Move the pointer away. Keep the timeline stopped and press Ctrl+Alt+F10 again.");
                break;
            case 2:
                _stoppedSample = _calibrationCapture.Capture(_location!.Value);
                if (_stoppedSample is null)
                {
                    CalibrationMessage("Keep the same Resolve window focused and the Play button visible, then try again.");
                    return;
                }

                _calibrationStep = 3;
                var playback = _calibratingReverse ? "Start reverse playback with J." : "Start forward playback with Space.";
                CalibrationMessage($"3 of 3. {playback} While it plays, press Ctrl+Alt+F10 to finish.");
                break;
            case 3:
                var location = _location!.Value;
                var playing = _calibrationCapture.Capture(location);
                if (playing is null || !ScreenIndicator.CanCalibrate(_stoppedSample, playing))
                {
                    CalibrationMessage("The samples were too similar or the button was obscured. Try again while the timeline is playing.");
                    return;
                }

                var calibration = new ScreenCalibration(location.X, location.Y, location.Width, location.Height,
                    location.Dpi, _stoppedSample!, playing);
                FinishCalibration();
                ChangeSettings(_calibratingReverse ? _settings with { ReverseCalibration = calibration }
                    : _settings with { Calibration = calibration });
                Notify("Screen calibration saved", showInTray: true);
                break;
        }
    }

    private void CalibrationMessage(string message)
    {
        CalibrationHelp.Text = message;
        _tray.ShowBalloonTip(3_500, "ResolveDuck calibration", message, Forms.ToolTipIcon.Info);
    }

    private void CancelCalibration(object sender, RoutedEventArgs args) => FinishCalibration();

    private void ClearCalibration(object sender, RoutedEventArgs args)
    {
        ChangeSettings(_settings with { Calibration = null, ReverseCalibration = null });
        Notify("Screen calibration cleared");
    }

    private void FinishCalibration()
    {
        UnregisterHotKey(_hwnd, CalibrationHotkey);
        _calibrationStep = 0;
        _location = null;
        _stoppedSample = null;
        CalibrateButton.IsEnabled = true;
        CancelCalibrateButton.Visibility = Visibility.Collapsed;
        _engine.Calibrating = false;
        RefreshSettingsUi();
    }

    private async void ProbeAccessibility(object sender, RoutedEventArgs args)
    {
        ProbeButton.IsEnabled = false;
        try
        {
            _files.Log(await AccessibilityProbe.RunAsync());
        }
        catch (Exception error)
        {
            _files.Log($"UI Automation probe · {error.GetType().Name}");
        }
        finally
        {
            ProbeButton.IsEnabled = true;
        }
    }

    private async void TestResolve(object sender, RoutedEventArgs args) =>
        await TestBridge(TestResolveButton, workspace: false);

    private async void TestWorkspace(object sender, RoutedEventArgs args) =>
        await TestBridge(TestWorkspaceButton, workspace: true);

    private async Task TestBridge(Button button, bool workspace)
    {
        button.IsEnabled = false;
        try
        {
            await _engine.TestBridgeAsync(workspace);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void TestScreen(object sender, RoutedEventArgs args) => _engine.TestScreen();

    private void TestFadeOut(object sender, RoutedEventArgs args) => _engine.TestFadeOut();

    private void TestFadeIn(object sender, RoutedEventArgs args) => _engine.TestFadeIn();

    private void ResetNativeTiming(object sender, RoutedEventArgs args)
    {
        _engine.ResetStudioTimingComparison();
        Notify("Native timing reset. Keep the same timeline open while comparing window modes.");
    }

    private void TestMediaPause(object sender, RoutedEventArgs args)
    {
        _engine.TestMediaPause();
    }

    private void TestMediaResume(object sender, RoutedEventArgs args) => _engine.TestMediaResume();

    private void CopyLog(object sender, RoutedEventArgs args)
    {
        var log = $"{_engine.Status.Signals}\n{_engine.MediaDiagnostics}\n\n{_engine.DiagnosticTrace}\n\n{_files.AllLogs()}";
        if (log.Length != 0)
        {
            try
            {
                Clipboard.SetText(log);
                Notify("Diagnostic logs copied");
            }
            catch (ExternalException)
            {
                Notify("The Windows clipboard is currently unavailable");
            }
        }
    }

    private void OpenLog(object sender, RoutedEventArgs args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(LocalFiles.DirectoryPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            Notify("The diagnostic folder could not be opened");
        }
    }

    private void Notify(string message, bool showInTray = false)
    {
        _notice = message;
        _noticeExpires = DateTimeOffset.Now + TimeSpan.FromSeconds(9);
        _files.Log(message);
        if (showInTray && !IsActive)
        {
            _tray.ShowBalloonTip(1_800, "ResolveDuck", message, Forms.ToolTipIcon.Info);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (!_canClose)
        {
            args.Cancel = true;
            Dispatch(() => _ = ExitAsync());
        }
    }

    private async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _update.Stop();
        _save.Stop();
        SaveSettings();
        Hide();

        await _engine.StopAsync();
        if (_hwnd != 0)
        {
            UnregisterHotKey(_hwnd, SuspendHotkey);
            UnregisterHotKey(_hwnd, CalibrationHotkey);
        }

        _keyboard.Unregister();
        _icons.Dispose();
        _tray.Visible = false;
        var icon = _tray.Icon;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        icon?.Dispose();
        _canClose = true;
        _files.Log("ResolveDuck exited");
        Application.Current.Shutdown();
    }

    private sealed record AppRow(string Key, string Name, string Status, bool Selected);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref int value, int size);
}
