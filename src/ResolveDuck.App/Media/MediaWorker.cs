using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App.Media;

internal sealed record DetectedApp(MediaIdentity Identity, int PlaybackSessions, int Playing, int AudioSessions);

internal sealed class MediaWorker(Action<string> log)
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private MediaPlan _plan = MediaPlan.Inactive;
    private DetectedApp[] _apps = [];
    private bool _exiting;
    private MediaTest? _test;
    private long _testNumber;
    private string _sessions = "No media sessions observed yet";
    private string _lastResult = "No media commands yet";
    private string _status = "Looking for Windows media sessions";

    internal DetectedApp[] Apps => Volatile.Read(ref _apps);
    internal string Status => Volatile.Read(ref _status);
    internal string Diagnostics => $"Media sessions: {Volatile.Read(ref _sessions)}\nLast result: {Volatile.Read(ref _lastResult)}";

    internal void TestPause(IReadOnlySet<string> selected)
    {
        if (selected.Count == 0 || Volatile.Read(ref _plan).Engagement != 0 || Volatile.Read(ref _exiting))
        {
            Report("Media test · select an external app and stop the timeline first");
            return;
        }

        if (Volatile.Read(ref _test) is { } prior && Clock.Now < prior.Until)
        {
            Report("Media test · test pause already pending");
            return;
        }

        var plan = new MediaPlan(-Interlocked.Increment(ref _testNumber), MediaMode.PauseResume, selected, 0);
        Volatile.Write(ref _test, new MediaTest(plan, Clock.Now + TimeSpan.FromSeconds(10)));
        Report("Media test · pause requested for selected playing sessions · automatic restore after 10 s");
        Signal();
    }

    internal void TestResume()
    {
        if (Interlocked.Exchange(ref _test, null) is null)
        {
            Report("Media test · no test pause is active");
            return;
        }

        Report(Volatile.Read(ref _plan).Engagement != 0
            ? "Media test ended · the timeline still owns media control"
            : "Media test · requested restoration of confirmed pauses");
        Signal();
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
        Signal();
    }

    internal void Stop()
    {
        Volatile.Write(ref _exiting, true);
        SetPlan(MediaPlan.Inactive);
    }

    private MediaPlan CurrentPlan()
    {
        if (Volatile.Read(ref _exiting))
        {
            return MediaPlan.Inactive;
        }

        var automatic = Volatile.Read(ref _plan);
        if (automatic.Engagement != 0)
        {
            return automatic;
        }

        return Volatile.Read(ref _test) is { } test && Clock.Now < test.Until ? test.Plan : automatic;
    }

    internal async Task RunAsync(Func<MediaMode> selectedMode)
    {
        using var media = new SystemMedia(Signal, log);
        using var mixer = new AudioMixer(log);

        var coordinator = new MediaCoordinator(() => Clock.Now, Report);
        MixerSession[]? audio = null;
        var nextMixerRead = TimeSpan.Zero;
        var nextGsmRefresh = TimeSpan.Zero;
        TimeSpan? untilExit = null;
        while (true)
        {
            var now = Clock.Now;
            if (Volatile.Read(ref _test) is { } test && now >= test.Until &&
                ReferenceEquals(Interlocked.CompareExchange(ref _test, null, test), test))
            {
                Report("Media test · 10-second test ended · restoring owned pauses");
            }

            if (Volatile.Read(ref _exiting))
            {
                untilExit ??= now + TimeSpan.FromSeconds(2);
            }

            if (now >= nextGsmRefresh && !coordinator.HasPausedSessions)
            {
                media.Refresh();
                nextGsmRefresh = now + TimeSpan.FromSeconds(6);
            }

            var playback = await media.ReadAsync().ConfigureAwait(false);
            var needAudio = selectedMode() == MediaMode.VolumeDucking || coordinator.HasDuckedSessions ||
                CurrentPlan().Mode == MediaMode.VolumeDucking;
            if (needAudio && now >= nextMixerRead)
            {
                audio = mixer.Refresh();
                nextMixerRead = now + TimeSpan.FromMilliseconds(850);
            }

            if (!needAudio)
            {
                if (audio is not null)
                {
                    mixer.Dispose();
                    audio = null;
                }

                nextMixerRead = TimeSpan.Zero;
            }

            await coordinator.ReconcileAsync(playback, audio, CurrentPlan).ConfigureAwait(false);
            PublishApps(playback, audio, selectedMode());

            if (untilExit.HasValue && (!coordinator.HasEffects || Clock.Now >= untilExit))
            {
                if (coordinator.HasEffects)
                {
                    log("Some media stayed paused or ducked because Windows did not confirm restoration");
                }

                break;
            }

            await _wake.WaitAsync(coordinator.HasEffects || CurrentPlan().Engagement != 0 ? 130 : 700)
                .ConfigureAwait(false);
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

    private sealed record MediaTest(MediaPlan Plan, TimeSpan Until);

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
