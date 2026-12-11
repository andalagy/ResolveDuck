namespace ResolveDuck.Core;

public sealed partial class MediaCoordinator
{
    private const float VolumeTolerance = 0.001f;
    private readonly Dictionary<string, VolumeLease> _volumes = [];
    private readonly Dictionary<string, long> _volumeOverrides = [];

    public bool HasVolumeTransitions => _volumes.Values.Any(lease => lease.Applied != lease.Target);

    public string FadeDiagnostics => _volumes.Count == 0 ? "Fades: idle" :
        "Fades:\n" + string.Join('\n', _volumes.Values.Select(lease =>
            $"{lease.AppKey} · {lease.Phase} · original {lease.Original:P0} · current {lease.Applied:P0} · " +
            $"target {lease.Target:P0} · progress {lease.Progress(clock()):P0}"));

    private static Dictionary<string, IVolumeSession> MatchAudioSessions(
        IReadOnlyList<IPlaybackSession>? playback, IReadOnlyList<IVolumeSession>? audio)
    {
        Dictionary<string, IVolumeSession> pairs = [];
        if (playback is null || audio is null)
        {
            return pairs;
        }

        var uniqueVolume = audio.GroupBy(item => item.AppKey).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        foreach (var group in playback.GroupBy(item => item.AppKey).Where(group => group.Count() == 1))
        {
            if (uniqueVolume.TryGetValue(group.Key, out var volume))
            {
                pairs.Add(group.Single().Id, volume);
            }
        }

        return pairs;
    }

    private bool ReadyForPauseFade(IPlaybackSession session, Dictionary<string, IVolumeSession> pairs,
        MediaPlan plan, bool allowNewVolumeLeases)
    {
        if (pairs.TryGetValue(session.Id, out var audio))
        {
            if (_volumes.TryGetValue(audio.Id, out var own))
            {
                // A previously paired session may be returning its volume to the user.
                if (own.PlaybackId != session.Id || own.Target != 0 || own.Applied != 0)
                {
                    return false;
                }

                var actual = Read(audio);
                if (actual is null)
                {
                    return false;
                }

                if (actual.Value.Level <= VolumeTolerance)
                {
                    return true;
                }

                ReleaseManualVolume(audio.Id, own, plan);
            }
            else if (allowNewVolumeLeases && _volumeOverrides.GetValueOrDefault(audio.Id) != plan.Engagement &&
                Read(audio) is { Active: true } state)
            {
                // An active session at zero needs no fade. A newly active session can be acquired next tick.
                return state.Level == 0;
            }
        }
        else if (_volumes.Values.Any(lease => lease.PlaybackId == session.Id))
        {
            // Wait for an interrupted fade to restore its own session before using a direct pause.
            return false;
        }

        log($"Pause fade unavailable for {session.AppKey} · no unique active audio match or volume was changed manually");
        return true;
    }

    // Windows may still let us restore an exact old instance as it leaves the mixer.
    public void RetireVolumeSessions(IReadOnlyList<IVolumeSession> retired)
    {
        foreach (var session in retired)
        {
            if (!_volumes.Remove(session.Id, out var lease))
            {
                continue;
            }

            if (Read(session) is not { } actual)
            {
                log($"Volume restoration unavailable for {lease.AppKey} · audio session disappeared");
            }
            else if (Math.Abs(actual.Level - lease.Applied) <= VolumeTolerance &&
                actual.Level != lease.Original && SetVolume(session, lease.Original))
            {
                log($"Restored volume for {lease.AppKey} before audio-session removal · {lease.Original:P0}");
            }
        }
    }

    private void ObserveVolumeOwnership(IReadOnlyList<IVolumeSession> audio, MediaPlan plan)
    {
        var ids = audio.Select(session => session.Id).ToHashSet();
        foreach (var entry in _volumes.Where(entry => !ids.Contains(entry.Key)).ToArray())
        {
            log($"Audio session disappeared for {entry.Value.AppKey} · volume ownership ended");
            _volumes.Remove(entry.Key);
        }

        RemoveMissing(_volumeOverrides, ids);
        foreach (var session in audio)
        {
            if (_volumes.TryGetValue(session.Id, out var lease) && Read(session) is { } actual &&
                Math.Abs(actual.Level - lease.Applied) > VolumeTolerance)
            {
                ReleaseManualVolume(session.Id, lease, plan);
            }
        }
    }

    private void ReleaseManualVolume(string id, VolumeLease lease, MediaPlan plan)
    {
        _volumes.Remove(id);
        _volumeOverrides[id] = plan.Engagement == 0 ? lease.Engagement : plan.Engagement;
        log($"Volume ownership released for {lease.AppKey} after a volume change");
    }

    private void AdvanceVolumes(IReadOnlyList<IPlaybackSession>? playback,
        IReadOnlyList<IVolumeSession> audio, Dictionary<string, IVolumeSession> pairs,
        Func<MediaPlan> currentPlan, bool allowNewVolumeLeases)
    {
        var plan = currentPlan();
        var candidates = PauseFadeCandidates(playback, pairs, plan);
        foreach (var session in audio)
        {
            if (!ReferenceEquals(plan, currentPlan()))
            {
                return;
            }

            _volumes.TryGetValue(session.Id, out var lease);
            var duck = !plan.RestoreImmediately && !HasPausedSessions && plan.AppliesTo(MediaMode.VolumeDucking, session.AppKey);
            var candidate = candidates.GetValueOrDefault(session.Id);
            if (lease is null && allowNewVolumeLeases &&
                _volumeOverrides.GetValueOrDefault(session.Id) != plan.Engagement &&
                (duck || candidate is not null) && Read(session) is { Active: true } state)
            {
                var target = candidate is null ? Math.Min(state.Level, plan.VolumeCeiling) : 0;
                if (target < state.Level)
                {
                    lease = new VolumeLease(session.AppKey, candidate, state.Level, plan.Engagement,
                        plan.Transitions);
                    _volumes[session.Id] = lease;
                }
            }

            if (lease is null)
            {
                continue;
            }

            var targetLevel = lease.Original;
            if (!plan.RestoreImmediately)
            {
                if (lease.PlaybackId is null && duck)
                {
                    targetLevel = Math.Min(plan.VolumeCeiling, lease.Original);
                }
                else if (lease.PlaybackId is { } id &&
                    (id == candidate || _commands.ContainsKey(id) ||
                     (_paused.ContainsKey(id) && (pairs.TryGetValue(id, out var bound) && bound.Id == session.Id ||
                        playback is null)) ||
                     (plan.Transport == TimelineActivity.Unavailable && plan.AppliesTo(MediaMode.PauseResume, session.AppKey) &&
                        pairs.TryGetValue(id, out var temporary) && temporary.Id == session.Id &&
                        _pauseAttempts.GetValueOrDefault(id) != plan.Engagement)))
                {
                    targetLevel = 0;
                }
            }

            // Disabling the app or removing a selection restores immediately. Normal timeline
            // stops and reversals continue from the last applied volume.
            var immediate = plan.RestoreImmediately || !plan.SelectedApps.Contains(session.AppKey);
            if (immediate)
            {
                targetLevel = lease.Original;
            }

            StepVolume(session, lease, plan.Transitions ?? lease.Settings, targetLevel, immediate, clock());
        }
    }

    private Dictionary<string, string> PauseFadeCandidates(IReadOnlyList<IPlaybackSession>? playback,
        Dictionary<string, IVolumeSession> pairs, MediaPlan plan)
    {
        Dictionary<string, string> candidates = [];
        if (playback is null || plan.Transitions is not { Enabled: true })
        {
            return candidates;
        }

        foreach (var session in playback)
        {
            if (CanAttemptPause(session.Id, session.AppKey, plan) && pairs.TryGetValue(session.Id, out var volume) &&
                Read(session) is { Playback: MediaStatus.Playing, CanPause: true })
            {
                candidates[volume.Id] = session.Id;
            }
        }

        return candidates;
    }

    private void StepVolume(IVolumeSession session, VolumeLease lease, FadeSettings? settings, float target,
        bool immediate, TimeSpan now)
    {
        if (target != lease.Target || (immediate && lease.Duration > TimeSpan.Zero))
        {
            if (lease.Applied != lease.Target)
            {
                log($"Fade interrupted for {lease.AppKey} · {lease.Applied:P0} toward {target:P0}");
            }

            var rising = target > lease.Applied;
            lease.From = lease.Applied;
            lease.Target = target;
            lease.Started = now;
            lease.Duration = immediate || settings is not { Enabled: true } ? TimeSpan.Zero :
                TimeSpan.FromMilliseconds(rising ? settings.FadeInMilliseconds : settings.FadeOutMilliseconds);
            lease.Curve = settings?.Curve ?? FadeCurve.Linear;
            log($"{(rising ? "Fade in" : "Fade out")} for {lease.AppKey} · {lease.From:P0} to {target:P0}");
        }

        var fraction = lease.Progress(now);
        var level = fraction >= 1 ? lease.Target :
            (float)(lease.From + (lease.Target - lease.From) * FadeSettings.Evaluate(lease.Curve, fraction));
        if (level != lease.Applied && SetVolume(session, level))
        {
            lease.Applied = level;
        }

        if (lease.Applied == lease.Original && lease.Target == lease.Original)
        {
            _volumes.Remove(session.Id);
            log($"Restored volume for {lease.AppKey} · {lease.Original:P0}");
        }
    }

    private sealed class VolumeLease(string appKey, string? playbackId, float original,
        long engagement, FadeSettings? settings)
    {
        internal string AppKey { get; } = appKey;
        internal string? PlaybackId { get; } = playbackId;
        internal float Original { get; } = original;
        internal long Engagement { get; } = engagement;
        internal FadeSettings? Settings { get; } = settings;
        internal float Applied { get; set; } = original;
        internal float Target { get; set; } = original;
        internal float From { get; set; } = original;
        internal TimeSpan Started { get; set; }
        internal TimeSpan Duration { get; set; }
        internal FadeCurve Curve { get; set; }
        internal string Phase => Applied == Target ? "holding" : Target > From ? "fading in" : "fading out";

        internal double Progress(TimeSpan now) =>
            Duration <= TimeSpan.Zero ? 1 : Math.Clamp((now - Started) / Duration, 0, 1);
    }
}
