using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class MediaTests
{
    [Fact]
    public async Task PausesOnlySelectedPlayingSessionsAndResumesOnlyItsOwn()
    {
        var fixture = new Fixture();
        var selected = new Playback("spotify-1", "spotify", MediaStatus.Playing);
        var manual = new Playback("spotify-2", "spotify", MediaStatus.Paused);
        var excluded = new Playback("chrome-1", "chrome", MediaStatus.Playing);
        await fixture.With([selected, manual, excluded]);
        await fixture.With([selected, manual, excluded]);

        Assert.Equal(["pause"], selected.Commands);
        Assert.Empty(manual.Commands);
        Assert.Empty(excluded.Commands);

        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([selected, manual, excluded]);
        await fixture.With([selected, manual, excluded]);
        Assert.Equal(["pause", "play"], selected.Commands);
        Assert.Empty(manual.Commands);
        Assert.Empty(excluded.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task AReplacementWithTheSameAppIdentityCannotInheritPauseOwnership()
    {
        var fixture = new Fixture();
        var original = new Playback("original", "spotify", MediaStatus.Playing);
        await fixture.With([original]);
        var replacement = new Playback("new", "spotify", MediaStatus.Paused);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([replacement]);
        Assert.Equal(["pause"], original.Commands);
        Assert.Empty(replacement.Commands);
    }

    [Fact]
    public async Task DiscoversAndPausesANewSelectedPlayingSessionDuringPlayback()
    {
        var fixture = new Fixture();
        await fixture.With([]);
        var restarted = new Playback("new", "spotify", MediaStatus.Playing);
        await fixture.With([restarted]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([restarted]);
        Assert.Equal(["pause", "play"], restarted.Commands);
    }

    [Theory]
    [InlineData(MediaStatus.Stopped, 0, 0)]
    [InlineData(MediaStatus.Playing, 0, 1)]
    [InlineData(MediaStatus.Paused, 1, 0)]
    [InlineData(MediaStatus.Paused, 0, 1)]
    public async Task UserOverridesAndTrackChangesPreventAutomaticResume(MediaStatus status, long content, long changed)
    {
        var fixture = new Fixture();
        var app = new Playback("s", "spotify", MediaStatus.Playing);
        await fixture.With([app]);
        app.State = new MediaState(status, true, true, content, changed);
        await fixture.With([app]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([app]);
        Assert.Equal(["pause"], app.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task RejectedPauseIsNeverRepeatedOrFollowedByPlay()
    {
        var fixture = new Fixture();
        var app = new Playback("s", "spotify", MediaStatus.Playing) { PauseAction = () => Task.FromResult(false) };
        await fixture.With([app]);
        await fixture.With([app]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([app]);
        Assert.Equal(["pause"], app.Commands);
    }

    [Fact]
    public async Task AcceptedButUnconfirmedPauseExpiresWithoutSendingPlay()
    {
        var fixture = new Fixture();
        var app = new Playback("s", "spotify", MediaStatus.Playing) { PauseAction = () => Task.FromResult(true) };
        await fixture.With([app]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With([app]);
        fixture.Now = TimeSpan.FromSeconds(2);
        app.State = app.State with { Playback = MediaStatus.Paused };
        await fixture.With([app]);
        Assert.Equal(["pause"], app.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task AStopDuringThePauseRequestRestoresTheConfirmedPause()
    {
        var fixture = new Fixture();
        TaskCompletionSource<bool> request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = new Playback("s", "spotify", MediaStatus.Playing) { PauseAction = () => request.Task };
        var inProgress = fixture.With([app]);

        Assert.Equal(["pause"], app.Commands);
        fixture.Plan = MediaPlan.Inactive;
        app.State = app.State with { Playback = MediaStatus.Paused };
        request.SetResult(true);
        await inProgress;
        Assert.Equal(["pause", "play"], app.Commands);
    }

    [Fact]
    public async Task DisableDuringOneAppRequestCannotPauseTheNextApp()
    {
        var fixture = new Fixture();
        TaskCompletionSource<bool> request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = new Playback("one", "spotify", MediaStatus.Playing) { PauseAction = () => request.Task };
        var two = new Playback("two", "spotify", MediaStatus.Playing);
        var inProgress = fixture.With([one, two]);
        fixture.Plan = MediaPlan.Inactive;
        one.State = one.State with { Playback = MediaStatus.Paused };
        request.SetResult(true);
        await inProgress;
        Assert.Equal(["pause", "play"], one.Commands);
        Assert.Empty(two.Commands);
    }

    [Fact]
    public async Task TemporaryMediaEnumerationFailureKeepsOwnershipUntilSessionsReturn()
    {
        var fixture = new Fixture();
        var app = new Playback("s", "spotify", MediaStatus.Playing);
        await fixture.With([app]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With(null);
        Assert.True(fixture.Coordinator.HasEffects);
        await fixture.With([app]);
        Assert.Equal(["pause", "play"], app.Commands);
    }

    [Fact]
    public async Task DuckModeOnlyLowersSelectedActiveSessionsAndRestoresOriginalVolume()
    {
        var fixture = new Fixture(MediaMode.VolumeDucking);
        var wanted = new Volume("selected", "spotify", 0.8f);
        var quiet = new Volume("quiet", "spotify", 0.1f);
        var excluded = new Volume("excluded", "chrome", 0.7f);
        var inactive = new Volume("inactive", "spotify", 0.9f) { Active = false };

        await fixture.With(audio: [wanted, quiet, excluded, inactive]);
        Assert.Equal(0.2f, wanted.Level);
        Assert.Empty(quiet.Changes);
        Assert.Empty(excluded.Changes);
        Assert.Empty(inactive.Changes);

        fixture.Plan = fixture.Plan with { VolumeCeiling = 0.3f };
        await fixture.With(audio: [wanted, quiet, excluded, inactive]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With(audio: [wanted, quiet, excluded, inactive]);
        Assert.Equal([0.2f, 0.3f, 0.8f], wanted.Changes);
    }

    [Fact]
    public async Task AManualVolumeChangeWinsAndIsNotOverwrittenOnExit()
    {
        var fixture = new Fixture(MediaMode.VolumeDucking);
        var audio = new Volume("s", "spotify", 0.85f);
        await fixture.With(audio: [audio]);
        audio.Level = 0.5f;
        await fixture.With(audio: [audio]);
        fixture.Plan = MediaPlan.Inactive;
        await fixture.With(audio: [audio]);
        Assert.Equal([0.2f], audio.Changes);
        Assert.Equal(0.5f, audio.Level);
    }

    [Fact]
    public async Task ChangingModesRestoresPriorEffectBeforeApplyingNewEffect()
    {
        var fixture = new Fixture();
        var app = new Playback("s", "spotify", MediaStatus.Playing);
        var audio = new Volume("a", "spotify", 0.8f);
        audio.BeforeChange = () => Assert.Equal(["pause", "play"], app.Commands);
        await fixture.With([app], [audio]);
        fixture.Plan = fixture.Plan with { Mode = MediaMode.VolumeDucking };
        await fixture.With([app], [audio]);
        Assert.Equal([0.2f], audio.Changes);

        fixture.Plan = fixture.Plan with { Mode = MediaMode.PauseResume };
        await fixture.With([app], [audio]);
        Assert.Equal([0.2f, 0.8f], audio.Changes);
        Assert.Equal(["pause", "play", "pause"], app.Commands);
    }

    [Theory]
    [InlineData(@"C:\Users\anon\AppData\Roaming\Spotify\Spotify.exe", "spotify")]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "spotify")]
    [InlineData("Chrome._crx_test", "chrome")]
    [InlineData("MSEdge", "edge")]
    [InlineData("Mozilla.Firefox.abcdef", "firefox")]
    [InlineData("UniquePlayer.App_Token!App", "id:uniqueplayer.app_token!app")]
    [InlineData(@"C:\Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe", null)]
    public void MapsKnownAppsAndExcludesResolve(string appId, string? expected) =>
        Assert.Equal(expected, MediaIdentity.FromSystemMedia(appId)?.Key);

    private sealed class Fixture
    {
        internal TimeSpan Now { get; set; }
        internal MediaPlan Plan { get; set; }
        internal MediaCoordinator Coordinator { get; }

        internal Fixture(MediaMode mode = MediaMode.PauseResume)
        {
            Plan = new MediaPlan(1, mode, new HashSet<string> { "spotify" }, 0.2f);
            Coordinator = new MediaCoordinator(() => Now, _ => { });
        }

        internal Task With(IPlaybackSession[]? playback = null, IVolumeSession[]? audio = null) =>
            Coordinator.ReconcileAsync(playback, audio, () => Plan);
    }

    private sealed class Playback(string id, string app, MediaStatus startingState) : IPlaybackSession
    {
        public string Id => id;
        public string AppKey => app;
        public MediaState State { get; set; } = new(startingState, true, true, 0, 0);
        public List<string> Commands { get; } = [];
        internal Func<Task<bool>>? PauseAction { get; init; }

        public MediaState Read() => State;

        public Task<bool> PauseAsync()
        {
            Commands.Add("pause");
            if (PauseAction is not null)
            {
                return PauseAction();
            }

            State = State with { Playback = MediaStatus.Paused };
            return Task.FromResult(true);
        }

        public Task<bool> PlayAsync()
        {
            Commands.Add("play");
            State = State with { Playback = MediaStatus.Playing };
            return Task.FromResult(true);
        }
    }

    private sealed class Volume(string id, string app, float level) : IVolumeSession
    {
        public string Id => id;
        public string AppKey => app;
        public float Level { get; set; } = level;
        public bool Active { get; init; } = true;
        public List<float> Changes { get; } = [];
        public Action? BeforeChange { get; set; }

        public AudioState Read() => new(Level, Active);

        public void SetLevel(float value)
        {
            BeforeChange?.Invoke();
            Level = value;
            Changes.Add(value);
        }
    }
}
