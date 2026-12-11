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
    float VolumeCeiling, FadeSettings? Transitions = null, bool RestoreImmediately = false,
    TimelineActivity? Transport = null)
{
    public static MediaPlan Inactive { get; } = new(0, MediaMode.PauseResume, FrozenSet<string>.Empty, 0);
    public bool AppliesTo(MediaMode mode, string key) =>
        Engagement != 0 && Mode == mode && SelectedApps.Contains(key);

    internal bool MayPause(string key) => !RestoreImmediately && AppliesTo(MediaMode.PauseResume, key) &&
        Transport is null or TimelineActivity.Playing;

    internal bool KeepPaused(string key) => !RestoreImmediately && Mode == MediaMode.PauseResume &&
        SelectedApps.Contains(key) && (Engagement != 0 || Transport == TimelineActivity.Playing);
}

/// <summary>Serializes ownership decisions and advances fades on the worker's monotonic ticks.</summary>
public sealed partial class MediaCoordinator(Func<TimeSpan> clock, Action<string> log, bool deferCommands = false)
{
    private static readonly TimeSpan PauseConfirmationWindow = TimeSpan.FromMilliseconds(1_200);

    private readonly Dictionary<string, PauseLease> _paused = [];
    private readonly Dictionary<string, long> _pauseAttempts = [];
    private readonly Dictionary<string, PendingCommand> _commands = [];

    public bool HasPausedSessions => _paused.Count != 0 || _commands.Count != 0;
    public bool HasDuckedSessions => _volumes.Count != 0;
    public bool HasEffects => HasPausedSessions || HasDuckedSessions;

    // A null snapshot denotes temporary enumeration failure. Keep ownership until membership is known.
    public async Task ReconcileAsync(IReadOnlyList<IPlaybackSession>? playback,
        IReadOnlyList<IVolumeSession>? audio, Func<MediaPlan> currentPlan, bool allowNewVolumeLeases = true)
    {
        if (playback is not null)
        {
            var ids = playback.Select(session => session.Id).ToHashSet();
            RemoveMissing(_paused, ids);
            RemoveMissing(_pauseAttempts, ids);

            foreach (var session in playback)
            {
                if (_commands.TryGetValue(session.Id, out var command) && command.Result.IsCompleted)
                {
                    _commands.Remove(session.Id);
                    await FinishCommandAsync(session, command).ConfigureAwait(false);
                }
            }

            foreach (var id in _commands.Keys.Where(id => !ids.Contains(id) && _commands[id].Result.IsCompleted).ToArray())
            {
                if (_commands.Remove(id, out var command) && command.Result.Exception is { } error)
                {
                    log($"Media command for retired session {id} failed ({error.GetBaseException().GetType().Name})");
                }
            }
        }

        if (audio is not null)
        {
            ObserveVolumeOwnership(audio, currentPlan());
        }

        var pairs = MatchAudioSessions(playback, audio);
        if (playback is not null)
        {
            foreach (var session in playback)
            {
                await CheckOrRestorePauseAsync(session, pairs, currentPlan).ConfigureAwait(false);
            }
        }

        if (audio is not null)
        {
            AdvanceVolumes(playback, audio, pairs, currentPlan, allowNewVolumeLeases);
        }

        if (playback is not null && !_volumes.Values.Any(volume => volume.PlaybackId is null))
        {
            foreach (var session in playback)
            {
                await TryPauseAsync(session, pairs, currentPlan, allowNewVolumeLeases).ConfigureAwait(false);
            }
        }
    }

    private async Task TryPauseAsync(IPlaybackSession session, Dictionary<string, IVolumeSession> pairs,
        Func<MediaPlan> currentPlan, bool allowNewVolumeLeases)
    {
        var plan = currentPlan();
        if (!CanAttemptPause(session.Id, session.AppKey, plan) ||
            Read(session) is not { Playback: MediaStatus.Playing, CanPause: true } state)
        {
            return;
        }

        if (plan.Transitions is { Enabled: true } && !ReadyForPauseFade(session, pairs, plan, allowNewVolumeLeases))
        {
            return;
        }

        // A newer stop, track, or app selection can arrive while audio is being inspected.
        if (Read(session) is not { Playback: MediaStatus.Playing, CanPause: true } latest ||
            latest.ContentRevision != state.ContentRevision || !ReferenceEquals(plan, currentPlan()))
        {
            return;
        }

        _pauseAttempts[session.Id] = plan.Engagement;
        await DispatchAsync(session, resume: false, state.ContentRevision, plan.Transitions is { Enabled: true })
            .ConfigureAwait(false);
        await CheckOrRestorePauseAsync(session, pairs, currentPlan).ConfigureAwait(false);
    }

    private bool CanAttemptPause(string id, string appKey, MediaPlan plan) =>
        plan.MayPause(appKey) && !_paused.ContainsKey(id) && !_commands.ContainsKey(id) &&
        _pauseAttempts.GetValueOrDefault(id) != plan.Engagement;

    private async Task CheckOrRestorePauseAsync(IPlaybackSession session, Dictionary<string, IVolumeSession> pairs,
        Func<MediaPlan> currentPlan)
    {
        if (!_paused.TryGetValue(session.Id, out var lease) || Read(session) is not { } state)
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

        var plan = currentPlan();
        if (plan.KeepPaused(session.AppKey) ||
            (!plan.RestoreImmediately && plan.SelectedApps.Contains(session.AppKey) &&
                pairs.TryGetValue(session.Id, out var audio) &&
                _volumes.TryGetValue(audio.Id, out var volume) && volume.PlaybackId == session.Id &&
                volume.Applied != 0))
        {
            // If a pairing returns during restoration, let it reach zero again
            // before resuming playback. A manual override removed the volume lease.
            return;
        }

        // Recheck both ownership and current transport before sending Play. Faded sessions remain
        // at zero until this command finishes. A user volume override is left untouched.
        var latest = Read(session);
        if (latest is null || currentPlan().KeepPaused(session.AppKey))
        {
            return;
        }

        _paused.Remove(session.Id);
        if (latest is { Playback: MediaStatus.Paused, CanPlay: true } current &&
            current.ContentRevision == lease.ContentRevision && current.NonPausedRevision == lease.NonPausedRevision)
        {
            if (lease.FadeRequested && !HasZeroVolume(session, pairs))
            {
                log($"Resume fade unavailable for {session.AppKey} · no owned zero-volume audio match");
            }

            if (!currentPlan().KeepPaused(session.AppKey))
            {
                await DispatchAsync(session, resume: true, lease.ContentRevision, fadeRequested: false).ConfigureAwait(false);
            }
            else
            {
                _paused[session.Id] = lease;
            }
        }
        else
        {
            log($"Resume skipped for {session.AppKey} · playback state or controls changed");
        }
    }

    private bool HasZeroVolume(IPlaybackSession session, Dictionary<string, IVolumeSession> pairs) =>
        pairs.TryGetValue(session.Id, out var audio) &&
        _volumes.TryGetValue(audio.Id, out var volume) && volume.PlaybackId == session.Id &&
        Read(audio) is { Level: <= VolumeTolerance };

    private async Task DispatchAsync(IPlaybackSession session, bool resume, long contentRevision, bool fadeRequested)
    {
        Task<bool> result;
        try
        {
            result = resume ? session.PlayAsync() : session.PauseAsync();
        }
        catch (Exception error)
        {
            LogCommandFailure(session, resume, error);
            return;
        }

        var command = new PendingCommand(resume, contentRevision, fadeRequested, result);
        if (deferCommands && !command.Result.IsCompleted)
        {
            _commands[session.Id] = command;
            return;
        }

        await FinishCommandAsync(session, command).ConfigureAwait(false);
    }

    private async Task FinishCommandAsync(IPlaybackSession session, PendingCommand command)
    {
        try
        {
            if (!await command.Result.ConfigureAwait(false))
            {
                log($"{(command.Resume ? "Resume" : "Pause")} was declined by {session.AppKey}");
                return;
            }
        }
        catch (Exception error)
        {
            LogCommandFailure(session, command.Resume, error);
            return;
        }

        if (command.Resume)
        {
            _pauseAttempts.Remove(session.Id);
            log($"Resumed {session.AppKey}");
            return;
        }

        _paused[session.Id] = new PauseLease(command.ContentRevision, null, clock() + PauseConfirmationWindow,
            command.FadeRequested);
    }

    private void LogCommandFailure(IPlaybackSession session, bool resume, Exception error) =>
        log($"{(resume ? "Resume" : "Pause")} request for {session.AppKey} failed ({error.GetType().Name})");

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

    private static void RemoveMissing<T>(Dictionary<string, T> entries, HashSet<string> available)
    {
        foreach (var key in entries.Keys.Where(key => !available.Contains(key)).ToArray())
        {
            entries.Remove(key);
        }
    }

    private readonly record struct PauseLease(long ContentRevision, long? NonPausedRevision, TimeSpan ConfirmBy, bool FadeRequested);
    private sealed record PendingCommand(bool Resume, long ContentRevision, bool FadeRequested, Task<bool> Result);
}
