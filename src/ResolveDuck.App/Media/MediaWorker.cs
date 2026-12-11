using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App.Media;

internal sealed record DetectedApp(MediaIdentity Identity, int PlaybackSessions, int Playing, int AudioSessions);

internal sealed class MediaWorker(Action<string> log)
{
    private static readonly MediaPlan ShutdownPlan = MediaPlan.Inactive with { RestoreImmediately = true };
    private readonly SemaphoreSlim _wake = new(0, 1);
    private MediaPlan _plan = MediaPlan.Inactive;
    private DetectedApp[] _apps = [];
    private bool _exiting;
    private MediaTest? _test;
    private long _testNumber;
    private string _sessions = "No media sessions observed yet";
    private string _lastResult = "No media commands yet";
    private string _fade = "Fades: idle";
    private string _status = "Looking for Windows media sessions";

    internal DetectedApp[] Apps => Volatile.Read(ref _apps);
    internal string Status => Volatile.Read(ref _status);
    internal string Diagnostics => $"Media sessions: {Volatile.Read(ref _sessions)}\n" +
        $"Last result: {Volatile.Read(ref _lastResult)}\n{Volatile.Read(ref _fade)}";

    internal void TestPause(IReadOnlySet<string> selected) => StartTest(selected, MediaMode.PauseResume, null);

    internal void TestResume() => FinishTest(MediaMode.PauseResume);

    internal void TestFadeOut(IReadOnlySet<string> selected, FadeSettings transitions) =>
        StartTest(selected, MediaMode.VolumeDucking, transitions with { Enabled = true });

    internal void TestFadeIn() => FinishTest(MediaMode.VolumeDucking);

    private void StartTest(IReadOnlySet<string> selected, MediaMode mode, FadeSettings? transitions)
    {
        var automatic = Volatile.Read(ref _plan);
        if (selected.Count == 0 || automatic.Engagement != 0 || automatic.RestoreImmediately ||
            Volatile.Read(ref _exiting))
        {
            Report("Media test · select an external app and stop the timeline first");
            return;
        }

        var now = Clock.Now;
        var prior = Volatile.Read(ref _test);
        if (prior is not null && now < prior.Until)
        {
            Report("Media test · another test is already active");
            return;
        }

        var plan = new MediaPlan(-Interlocked.Increment(ref _testNumber), mode, selected, 0, transitions);
        var test = new MediaTest(plan, now + TimeSpan.FromSeconds(10));
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _test, test, prior), prior))
        {
            return;
        }

        Report(mode == MediaMode.VolumeDucking
            ? "Fade test · fade-out requested for selected audio sessions · automatic restore after 10 s"
            : "Media test · pause requested for selected playing sessions · automatic restore after 10 s");
        Signal();
    }

    private void FinishTest(MediaMode mode)
    {
        var test = Volatile.Read(ref _test);
        if (test is null || test.Plan.Mode != mode || test.Releasing || !ReleaseTest(test, Clock.Now))
        {
            Report(mode == MediaMode.VolumeDucking ? "Fade test · no test fade is active" : "Media test · no test pause is active");
            return;
        }

        Report(mode == MediaMode.VolumeDucking
            ? "Fade test · requested restoration of test volumes"
            : "Media test · requested restoration of confirmed pauses");
        Signal();
    }

    private bool ReleaseTest(MediaTest test, TimeSpan now)
    {
        // Retain the preview curve and duration until its restoration finishes, even
        // when smooth transitions are disabled for automatic timeline control.
        var release = test.Plan.Transitions is { } transitions
            ? new MediaTest(test.Plan with { Engagement = 0 },
                now + TimeSpan.FromMilliseconds(transitions.FadeInMilliseconds + 2_000), Releasing: true)
            : null;
        return ReferenceEquals(Interlocked.CompareExchange(ref _test, release, test), test);
    }

    internal void CancelTest()
    {
        if (Interlocked.Exchange(ref _test, null) is not null)
        {
            Report("Media test cancelled");
            Signal();
        }
    }

    private void Report(string message)
    {
        Volatile.Write(ref _lastResult, message);
        log(message);
    }

    internal void SetPlan(MediaPlan plan)
    {
        Volatile.Write(ref _plan, plan);
        var test = Volatile.Read(ref _test);
        if (test is not null && (plan.Engagement != 0 || plan.RestoreImmediately ||
            !test.Plan.SelectedApps.IsSubsetOf(plan.SelectedApps)) &&
            ReferenceEquals(Interlocked.CompareExchange(ref _test, null, test), test))
        {
            Report("Media test cancelled by timeline control or settings change");
        }

        Signal();
    }

    internal void Stop()
    {
        Volatile.Write(ref _exiting, true);
        SetPlan(ShutdownPlan);
    }

    private MediaPlan CurrentPlan()
    {
        if (Volatile.Read(ref _exiting))
        {
            return ShutdownPlan;
        }

        var automatic = Volatile.Read(ref _plan);
        if (automatic.Engagement != 0 || automatic.RestoreImmediately)
        {
            return automatic;
        }

        return Volatile.Read(ref _test) is { } test && Clock.Now < test.Until &&
            test.Plan.SelectedApps.IsSubsetOf(automatic.SelectedApps) ? test.Plan : automatic;
    }

    internal async Task RunAsync(Func<MediaMode> selectedMode)
    {
        using var media = new SystemMedia(Signal, log);
        using var mixer = new AudioMixer(log);

        var coordinator = new MediaCoordinator(() => Clock.Now, Report, deferCommands: true);
        MixerSession[]? audio = null;
        PlaybackSession[]? playback = null;
        PlaybackSession[]? lastPlayback = null;
        Task<PlaybackSession[]?>? playbackRead = null;
        var audioCurrent = false;
        var nextMixerRead = TimeSpan.Zero;
        var nextGsmRefresh = TimeSpan.Zero;
        var nextManagerAttempt = TimeSpan.Zero;
        var nextDiagnostics = TimeSpan.Zero;
        var previousPlan = MediaPlan.Inactive;
        TimeSpan? untilExit = null;

        try
        {
            while (true)
            {
                var now = Clock.Now;
                if (Volatile.Read(ref _test) is { } test)
                {
                    if (test.Releasing && (!coordinator.HasDuckedSessions || now >= test.Until))
                    {
                        Interlocked.CompareExchange(ref _test, null, test);
                    }
                    else if (!test.Releasing && now >= test.Until && ReleaseTest(test, now))
                    {
                        Report("Media test · 10-second test ended · releasing owned effects");
                    }
                }

                var exiting = Volatile.Read(ref _exiting);
                if (exiting)
                {
                    untilExit ??= now + TimeSpan.FromSeconds(3.5);
                }

                if (now >= nextGsmRefresh && !exiting)
                {
                    media.Refresh();
                    nextGsmRefresh = now + TimeSpan.FromSeconds(6);
                }

                var plan = CurrentPlan();
                var planChanged = !ReferenceEquals(plan, previousPlan);

                // Initializing GSMTC can wait on Windows. Once connected, adopt session
                // changes here so discovery cannot retire a session while it is being used.
                if (playbackRead is { IsCompleted: true })
                {
                    playback = await playbackRead.ConfigureAwait(false);
                    lastPlayback = playback ?? lastPlayback;
                    playbackRead = null;
                }

                if (playbackRead is null && !exiting)
                {
                    if (media.HasManager)
                    {
                        playback = await media.ReadAsync().ConfigureAwait(false);
                        lastPlayback = playback ?? lastPlayback;
                    }
                    else if (planChanged || now >= nextManagerAttempt)
                    {
                        playbackRead = Task.Run(media.ReadAsync);
                        _ = playbackRead.ContinueWith(_ => Signal(), CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        nextManagerAttempt = now + TimeSpan.FromMilliseconds(350);
                    }
                }

                var mode = selectedMode();
                var needAudio = coordinator.HasDuckedSessions ||
                    (!plan.RestoreImmediately && (mode == MediaMode.VolumeDucking ||
                        plan.Mode == MediaMode.VolumeDucking || plan.Transitions is { Enabled: true }));
                var newEngagement = plan.Engagement != 0 && plan.Engagement != previousPlan.Engagement;
                if (needAudio && (now >= nextMixerRead || newEngagement && !coordinator.HasEffects))
                {
                    var discovered = mixer.Refresh(coordinator.RetireVolumeSessions);
                    audioCurrent = discovered is not null;
                    // The old controls remain usable on a failed discovery. Keep them for
                    // restoration, but don't establish new matches from that snapshot.
                    audio = discovered ?? audio;
                    nextMixerRead = now + TimeSpan.FromMilliseconds(850);
                }

                if (!needAudio)
                {
                    if (audio is not null)
                    {
                        mixer.Dispose();
                        audio = null;
                    }

                    audioCurrent = false;
                    nextMixerRead = TimeSpan.Zero;
                }

                // The cached handles can also release an owned pause if discovery fails
                // during exit. ShutdownPlan cannot introduce new playback requests.
                var playbackForControl = playback ?? (exiting && playbackRead is null ? lastPlayback : null);
                await coordinator.ReconcileAsync(playbackForControl, audio, CurrentPlan, allowNewVolumeLeases: audioCurrent)
                    .ConfigureAwait(false);
                if (planChanged || now >= nextDiagnostics)
                {
                    Volatile.Write(ref _fade, coordinator.FadeDiagnostics);
                    PublishApps(playback, audioCurrent ? audio : null, mode);
                    nextDiagnostics = now + TimeSpan.FromMilliseconds(150);
                }

                previousPlan = plan;
                if (untilExit.HasValue && (!coordinator.HasEffects || Clock.Now >= untilExit))
                {
                    if (coordinator.HasEffects)
                    {
                        log("Windows did not confirm restoration for every owned audio or playback session");
                    }

                    break;
                }

                var wakeAfter = coordinator.HasVolumeTransitions ? 15
                    : coordinator.HasEffects || plan.Engagement != 0 ? 130 : 700;
                await _wake.WaitAsync(wakeAfter).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            log($"Media worker failed ({error.GetType().Name}) · attempting to restore owned sessions");
            Volatile.Write(ref _status, "Windows media control stopped · see Diagnostics");
            try
            {
                var restoreUntil = Clock.Now + TimeSpan.FromSeconds(3.5);
                while (coordinator.HasEffects && Clock.Now < restoreUntil)
                {
                    if (playbackRead is { IsCompleted: true })
                    {
                        playback = await playbackRead.ConfigureAwait(false);
                        playbackRead = null;
                    }

                    var playbackForRestore = playbackRead is null ? playback ?? lastPlayback : null;
                    await coordinator.ReconcileAsync(playbackForRestore, audio, () => ShutdownPlan, allowNewVolumeLeases: false)
                        .ConfigureAwait(false);
                    if (coordinator.HasEffects)
                    {
                        await _wake.WaitAsync(30).ConfigureAwait(false);
                    }
                }

                if (coordinator.HasEffects)
                {
                    log("Windows did not confirm restoration for every owned audio or playback session");
                }
            }
            catch (Exception restoreError)
            {
                log($"Could not complete media restoration ({restoreError.GetType().Name})");
            }

            throw;
        }
        finally
        {
            if (playbackRead is not null)
            {
                await playbackRead.ConfigureAwait(false);
            }
        }
    }

    private void PublishApps(PlaybackSession[]? playback, MixerSession[]? audio, MediaMode mode)
    {
        Dictionary<string, (MediaIdentity Identity, int Sessions, int Playing, int Audio)> ids = [];
        List<string> states = [];
        if (playback is not null)
        {
            foreach (var session in playback)
            {
                var count = ids.GetValueOrDefault(session.AppKey, (Identity: session.App, Sessions: 0, Playing: 0, Audio: 0));
                count.Sessions++;
                try
                {
                    var state = session.Read();
                    if (state.Playback == MediaStatus.Playing)
                    {
                        count.Playing++;
                    }
                    var selected = Volatile.Read(ref _plan).SelectedApps.Contains(session.AppKey);
                    states.Add($"{session.App.Name} {session.Id} · {state.Playback} · " +
                        $"pause {(state.CanPause ? "available" : "unavailable")} · " +
                        $"play {(state.CanPlay ? "available" : "unavailable")} · {(selected ? "selected" : "not selected")}");
                }
                catch (Exception error)
                {
                    log($"Playback status unavailable for {session.AppKey} ({error.GetType().Name})");
                }

                ids[session.AppKey] = count;
            }
        }

        if (audio is not null && mode == MediaMode.VolumeDucking)
        {
            foreach (var session in audio)
            {
                var count = ids.GetValueOrDefault(session.AppKey, (Identity: session.App, Sessions: 0, Playing: 0, Audio: 0));
                count.Audio++;
                ids[session.AppKey] = count;
            }
        }

        Volatile.Write(ref _sessions, playback is null ? "Windows media control unavailable" :
            states.Count == 0 ? "None" : "\n" + string.Join('\n', states));
        Volatile.Write(ref _apps, ids.Values.Select(item =>
                new DetectedApp(item.Identity, item.Sessions, item.Playing, item.Audio))
            .OrderBy(item => item.Identity.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray());

        Volatile.Write(ref _status, (mode, playback, audio) switch
        {
            (MediaMode.PauseResume, null, _) => "Windows media control unavailable",
            (MediaMode.VolumeDucking, _, null) => "Looking for Windows audio sessions",
            _ => ""
        });
    }

    private sealed record MediaTest(MediaPlan Plan, TimeSpan Until, bool Releasing = false);

    private void Signal()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Another notification already woke the worker.
            }
        }
    }
}
