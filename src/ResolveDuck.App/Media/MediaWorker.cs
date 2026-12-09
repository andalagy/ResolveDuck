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
    private string _status = "Looking for Windows media sessions";

    internal DetectedApp[] Apps => Volatile.Read(ref _apps);
    internal string Status => Volatile.Read(ref _status);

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

    private MediaPlan CurrentPlan() => Volatile.Read(ref _exiting)
        ? MediaPlan.Inactive
        : Volatile.Read(ref _plan);

    internal async Task RunAsync(Func<MediaMode> selectedMode)
    {
        using var media = new SystemMedia(Signal, log);
        using var mixer = new AudioMixer(log);

        var coordinator = new MediaCoordinator(() => Clock.Now, log);
        MixerSession[]? audio = null;
        var nextMixerRead = TimeSpan.Zero;
        var nextGsmRefresh = TimeSpan.Zero;
        TimeSpan? untilExit = null;
        while (true)
        {
            var now = Clock.Now;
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
        if (playback is not null)
        {
            foreach (var session in playback)
            {
                var count = ids.GetValueOrDefault(session.AppKey, (Identity: session.App, Sessions: 0, Playing: 0, Audio: 0));
                count.Sessions++;
                try
                {
                    if (session.Read().Playback == MediaStatus.Playing)
                    {
                        count.Playing++;
                    }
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
