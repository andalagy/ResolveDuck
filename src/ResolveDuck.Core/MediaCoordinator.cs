using System.Collections.Frozen;

namespace ResolveDuck.Core;

public enum MediaMode
{
    PauseResume,
    VolumeDucking
}

public enum MediaStatus
{
    Unknown,
    Playing,
    Paused,
    Stopped
}

public readonly record struct MediaState(MediaStatus Playback, bool CanPause, bool CanPlay,
    long ContentRevision, long NonPausedRevision);

public interface IPlaybackSession
{
    string Id { get; }
    string AppKey { get; }
    MediaState Read();
    Task<bool> PauseAsync();
    Task<bool> PlayAsync();
}

public readonly record struct AudioState(float Level, bool Active);

public interface IVolumeSession
{
    string Id { get; }
    string AppKey { get; }
    AudioState Read();
    void SetLevel(float level);
}

public sealed record MediaPlan(long Engagement, MediaMode Mode, IReadOnlySet<string> SelectedApps,
    float VolumeCeiling)
{
    public static MediaPlan Inactive { get; } = new(0, MediaMode.PauseResume, FrozenSet<string>.Empty, 0);
    public bool AppliesTo(MediaMode mode, string key) =>
        Engagement != 0 && Mode == mode && SelectedApps.Contains(key);
}

/// <summary>Serializes decisions and owns only the effects it can attribute to its own requests.</summary>
public sealed class MediaCoordinator(Func<TimeSpan> clock, Action<string> log)
{
    private static readonly TimeSpan PauseConfirmationWindow = TimeSpan.FromMilliseconds(1_200);
    private const float VolumeTolerance = 0.001f;

    private readonly Dictionary<string, PauseLease> _paused = [];
    private readonly Dictionary<string, VolumeLease> _ducked = [];
    private readonly Dictionary<string, long> _pauseAttempts = [];
    private readonly Dictionary<string, long> _volumeOverrides = [];

    public bool HasPausedSessions => _paused.Count != 0;
    public bool HasDuckedSessions => _ducked.Count != 0;
    public bool HasEffects => HasPausedSessions || HasDuckedSessions;

    // A null snapshot denotes temporary enumeration failure. Keep ownership until membership is known.
    public async Task ReconcileAsync(IReadOnlyList<IPlaybackSession>? playback,
        IReadOnlyList<IVolumeSession>? audio, Func<MediaPlan> currentPlan)
    {
        if (playback is not null)
        {
            var ids = playback.Select(session => session.Id).ToHashSet();
            RemoveMissing(_paused, ids);
            RemoveMissing(_pauseAttempts, ids);
            foreach (var session in playback)
            {
                await CheckOrRestorePauseAsync(session, currentPlan).ConfigureAwait(false);
            }
        }

        if (audio is not null)
        {
            var ids = audio.Select(session => session.Id).ToHashSet();
            RemoveMissing(_ducked, ids);
            RemoveMissing(_volumeOverrides, ids);
            foreach (var session in audio)
            {
                CheckOrRestoreVolume(session, currentPlan);
            }
        }

        if (playback is not null && _ducked.Count == 0)
        {
            foreach (var session in playback)
            {
                await TryPauseAsync(session, currentPlan).ConfigureAwait(false);
            }
        }

        if (audio is not null && _paused.Count == 0)
        {
            foreach (var session in audio)
            {
                TryDuck(session, currentPlan);
            }
        }
    }

    private async Task TryPauseAsync(IPlaybackSession session, Func<MediaPlan> currentPlan)
    {
        var plan = currentPlan();
        if (!plan.AppliesTo(MediaMode.PauseResume, session.AppKey) || _paused.ContainsKey(session.Id) ||
            _pauseAttempts.GetValueOrDefault(session.Id) == plan.Engagement)
        {
            return;
        }

        if (Read(session) is not { Playback: MediaStatus.Playing, CanPause: true } state ||
            !ReferenceEquals(plan, currentPlan()))
        {
            return;
        }

        _pauseAttempts[session.Id] = plan.Engagement;
        var accepted = await RequestAsync(session.PauseAsync, session.AppKey, "Pause").ConfigureAwait(false);
        if (accepted)
        {
            _paused[session.Id] = new PauseLease(state.ContentRevision, null, clock() + PauseConfirmationWindow);
            await CheckOrRestorePauseAsync(session, currentPlan).ConfigureAwait(false);
        }
    }

    private async Task CheckOrRestorePauseAsync(IPlaybackSession session, Func<MediaPlan> currentPlan)
    {
        if (!_paused.TryGetValue(session.Id, out var lease))
        {
            return;
        }

        if (Read(session) is not { } state)
        {
            return;
        }

        if (state.ContentRevision != lease.ContentRevision ||
            state.Playback is MediaStatus.Stopped or MediaStatus.Unknown ||
            (lease.NonPausedRevision is { } revision &&
                (state.Playback != MediaStatus.Paused || state.NonPausedRevision != revision)))
        {
            log($"Pause ownership released for {session.AppKey} after a session change");
            _paused.Remove(session.Id);
            return;
        }

        if (lease.NonPausedRevision is null)
        {
            if (clock() > lease.ConfirmBy)
            {
                log($"Pause was not confirmed by {session.AppKey}");
                _paused.Remove(session.Id);
                return;
            }

            if (state.Playback != MediaStatus.Paused)
            {
                return;
            }

            lease = lease with { NonPausedRevision = state.NonPausedRevision };
            _paused[session.Id] = lease;
            log($"Paused {session.AppKey}");
        }

        if (currentPlan().AppliesTo(MediaMode.PauseResume, session.AppKey))
        {
            return;
        }

        // Check the live state again just before sending Play. A same-app replacement never inherits a lease.
        var latest = Read(session);
        if (currentPlan().AppliesTo(MediaMode.PauseResume, session.AppKey))
        {
            return;
        }

        if (latest is null)
        {
            return;
        }

        _paused.Remove(session.Id);
        if (latest is { Playback: MediaStatus.Paused, CanPlay: true } current &&
            current.ContentRevision == lease.ContentRevision && current.NonPausedRevision == lease.NonPausedRevision &&
            await RequestAsync(session.PlayAsync, session.AppKey, "Resume").ConfigureAwait(false))
        {
            _pauseAttempts.Remove(session.Id);
            log($"Resumed {session.AppKey}");
        }
    }

    private void TryDuck(IVolumeSession session, Func<MediaPlan> currentPlan)
    {
        var plan = currentPlan();
        if (!plan.AppliesTo(MediaMode.VolumeDucking, session.AppKey) ||
            _ducked.ContainsKey(session.Id) || _volumeOverrides.GetValueOrDefault(session.Id) == plan.Engagement ||
            Read(session) is not { Active: true } state || !ReferenceEquals(plan, currentPlan()))
        {
            return;
        }

        var target = Math.Min(state.Level, plan.VolumeCeiling);
        if (state.Level - target > VolumeTolerance && SetVolume(session, target))
        {
            _ducked[session.Id] = new VolumeLease(state.Level, target, plan.Engagement);
            log($"Ducked {session.AppKey}");
        }
    }

    private void CheckOrRestoreVolume(IVolumeSession session, Func<MediaPlan> currentPlan)
    {
        if (!_ducked.TryGetValue(session.Id, out var lease) || Read(session) is not { } state)
        {
            return;
        }

        var plan = currentPlan();
        if (Math.Abs(state.Level - lease.Applied) > VolumeTolerance)
        {
            _ducked.Remove(session.Id);
            _volumeOverrides[session.Id] = plan.Engagement == 0 ? lease.Engagement : plan.Engagement;
            log($"Volume ownership released for {session.AppKey} after a volume change");
            return;
        }

        if (!plan.AppliesTo(MediaMode.VolumeDucking, session.AppKey))
        {
            if (SetVolume(session, lease.Original))
            {
                _ducked.Remove(session.Id);
                log($"Restored volume for {session.AppKey}");
            }

            return;
        }

        var target = Math.Min(lease.Original, plan.VolumeCeiling);
        if (Math.Abs(target - lease.Applied) > VolumeTolerance &&
            ReferenceEquals(plan, currentPlan()) && SetVolume(session, target))
        {
            if (Math.Abs(target - lease.Original) <= VolumeTolerance)
            {
                _ducked.Remove(session.Id);
            }
            else
            {
                _ducked[session.Id] = lease with { Applied = target };
            }
        }
    }

    private MediaState? Read(IPlaybackSession session)
    {
        try
        {
            return session.Read();
        }
        catch (Exception error)
        {
            log($"Could not read {session.AppKey} playback ({error.GetType().Name})");
            return null;
        }
    }

    private AudioState? Read(IVolumeSession session)
    {
        try
        {
            return session.Read();
        }
        catch (Exception error)
        {
            log($"Could not read {session.AppKey} volume ({error.GetType().Name})");
            return null;
        }
    }

    private bool SetVolume(IVolumeSession session, float level)
    {
        try
        {
            session.SetLevel(level);
            return true;
        }
        catch (Exception error)
        {
            log($"Could not set {session.AppKey} volume ({error.GetType().Name})");
            return false;
        }
    }

    private async Task<bool> RequestAsync(Func<Task<bool>> request, string app, string action)
    {
        try
        {
            if (await request().ConfigureAwait(false))
            {
                return true;
            }

            log($"{action} was declined by {app}");
        }
        catch (Exception error)
        {
            log($"{action} request for {app} failed ({error.GetType().Name})");
        }

        return false;
    }

    private static void RemoveMissing<T>(Dictionary<string, T> entries, HashSet<string> available)
    {
        foreach (var key in entries.Keys.Where(key => !available.Contains(key)).ToArray())
        {
            entries.Remove(key);
        }
    }

    private readonly record struct PauseLease(long ContentRevision, long? NonPausedRevision, TimeSpan ConfirmBy);
    private readonly record struct VolumeLease(float Original, float Applied, long Engagement);
}
