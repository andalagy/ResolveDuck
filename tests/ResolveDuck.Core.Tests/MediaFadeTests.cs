using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class MediaFadeTests
{
    [Fact]
    public async Task FadeReachesZeroBeforeBothCommandsAndReturnsToTheExactOriginalVolume()
    {
        var app = new Session("spotify", 0.83f);
        var fixture = new Fixture(app);

        await fixture.Tick(0);
        await fixture.Tick(50);
        Assert.Equal(0.415f, app.Level, 5);
        Assert.Empty(app.Commands);

        await fixture.Tick(100);
        await fixture.Tick(250);
        Assert.Equal([("pause", 0f)], app.Commands);
        Assert.Equal(0f, app.Level);

        fixture.Stop();
        await fixture.Tick(300);
        Assert.Equal([("pause", 0f), ("play", 0f)], app.Commands);
        Assert.Equal(0f, app.Level);

        await fixture.Tick(400);
        Assert.Equal(0.415f, app.Level, 5);
        await fixture.Tick(500);
        Assert.Equal(0.83f, app.Level);
        Assert.Equal(2, app.Commands.Count);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task StopDuringFadeOutReversesTheFadeEvenWhileResumeDelayKeepsTheGateEngaged()
    {
        var app = new Session("spotify", 0.8f);
        var fixture = new Fixture(app);

        await fixture.Tick(0);
        await fixture.Tick(40);
        var interruptedAt = app.Level;
        Assert.Equal(0.48f, interruptedAt, 5);

        fixture.Plan = fixture.Plan with { Transport = TimelineActivity.Stopped };
        Assert.NotEqual(0, fixture.Plan.Engagement);
        await fixture.Tick(40);
        Assert.Equal(interruptedAt, app.Level);
        await fixture.Tick(140);
        Assert.Equal(0.64f, app.Level, 5);
        await fixture.Tick(240);

        Assert.Equal(0.8f, app.Level);
        Assert.Empty(app.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task PlayDuringFadeInReversesSmoothlyAndPausesAgainAtZero()
    {
        var app = new Session("spotify", 0.8f);
        var fixture = new Fixture(app);
        await fixture.Tick(0);
        await fixture.Tick(100);

        fixture.Stop();
        await fixture.Tick(200);
        await fixture.Tick(275);
        Assert.Equal(0.3f, app.Level, 5);

        fixture.Plan = fixture.Plan with { Engagement = 2, Transport = TimelineActivity.Playing };
        var reversalLevel = app.Level;
        await fixture.Tick(275);
        Assert.Equal(reversalLevel, app.Level);
        await fixture.Tick(325);
        Assert.Equal(0.15f, app.Level, 5);
        Assert.Equal([("pause", 0f), ("play", 0f)], app.Commands);

        await fixture.Tick(375);
        await fixture.Tick(390);
        Assert.Equal([("pause", 0f), ("play", 0f), ("pause", 0f)], app.Commands);
    }

    [Fact]
    public async Task RestartBeforeTheResumeDelayElapsesKeepsTheExistingPause()
    {
        var app = new Session("spotify", 0.8f);
        var fixture = new Fixture(app);
        await fixture.Tick(0);
        await fixture.Tick(100);

        fixture.Plan = fixture.Plan with { Transport = TimelineActivity.Stopped };
        await fixture.Tick(150);
        fixture.Plan = fixture.Plan with { Engagement = 0, Transport = TimelineActivity.Playing };
        await fixture.Tick(175);
        fixture.Plan = fixture.Plan with { Engagement = 2 };
        await fixture.Tick(230);

        Assert.Equal([("pause", 0f)], app.Commands);
        Assert.Equal(0f, app.Level);
    }

    [Fact]
    public async Task EachPlayingApplicationRestoresItsOwnVolumeAndManuallyPausedMediaStaysUntouched()
    {
        var spotify = new Session("spotify", 0.72f);
        var browser = new Session("chrome", 0.36f);
        var manual = new Session("firefox", 0.57f, MediaStatus.Paused);
        var fixture = new Fixture(spotify, browser, manual);

        await fixture.Tick(0);
        await fixture.Tick(50);
        Assert.Equal(0.36f, spotify.Level, 5);
        Assert.Equal(0.18f, browser.Level, 5);
        await fixture.Tick(100);
        fixture.Stop();
        await fixture.Tick(150);
        await fixture.Tick(350);

        Assert.Equal(0.72f, spotify.Level);
        Assert.Equal(0.36f, browser.Level);
        Assert.Equal([("pause", 0f), ("play", 0f)], spotify.Commands);
        Assert.Equal([("pause", 0f), ("play", 0f)], browser.Commands);
        Assert.Equal(0.57f, manual.Level);
        Assert.Empty(manual.Commands);
        Assert.Empty(manual.VolumeWrites);
    }

    [Fact]
    public async Task PendingPauseDoesNotBlockOtherApplicationsFromResumingAndFadingIn()
    {
        var pendingPause = new TaskCompletionSource<bool>();
        var spotify = new Session("spotify", 0.8f) { PendingPause = pendingPause.Task };
        var browser = new Session("chrome", 0.4f);
        var fixture = new Fixture(true, spotify, browser);

        await fixture.Tick(0);
        await fixture.Tick(100).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([("pause", 0f)], spotify.Commands);
        Assert.Equal([("pause", 0f)], browser.Commands);

        fixture.Stop();
        await fixture.Tick(150).WaitAsync(TimeSpan.FromSeconds(2));
        await fixture.Tick(250).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([("pause", 0f), ("play", 0f)], browser.Commands);
        Assert.Equal(0.2f, browser.Level, 5);
        Assert.Equal(0f, spotify.Level);
        Assert.False(pendingPause.Task.IsCompleted);

        pendingPause.SetResult(false);
        await fixture.Tick(350);
        await fixture.Tick(550);
        Assert.Equal(0.8f, spotify.Level);
        Assert.Equal(0.4f, browser.Level);
        Assert.Equal([("pause", 0f)], spotify.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task ManualVolumeChangeDuringFadeIsPreservedAfterRestoration()
    {
        var app = new Session("spotify", 0.85f);
        var fixture = new Fixture(app);
        await fixture.Tick(0);
        await fixture.Tick(50);
        var volumeWrites = app.VolumeWrites.Count;

        app.Level = 0.6f;
        await fixture.Tick(75);
        fixture.Stop();
        await fixture.Tick(85);
        await fixture.Tick(300);

        Assert.Equal(0.6f, app.Level);
        Assert.Equal(volumeWrites, app.VolumeWrites.Count);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Theory]
    [InlineData(40, false)]
    [InlineData(100, true)]
    public async Task ShutdownRestoresVolumeImmediatelyAndResumesOnlyAnOwnedPause(int shutdownAt, bool paused)
    {
        var app = new Session("spotify", 0.71f);
        var fixture = new Fixture(app);
        await fixture.Tick(0);
        await fixture.Tick(shutdownAt);
        Assert.True(app.Level < 0.71f);

        fixture.Plan = MediaPlan.Inactive with { RestoreImmediately = true };
        await fixture.Tick(shutdownAt);

        Assert.Equal(0.71f, app.Level);
        if (paused)
        {
            Assert.Equal([("pause", 0f), ("play", 0f)], app.Commands);
        }
        else
        {
            Assert.Empty(app.Commands);
        }

        Assert.False(fixture.Coordinator.HasEffects);
    }

    [Fact]
    public async Task TemporaryDetectionLossDoesNotPauseWithoutConfirmationOrReleaseAnOwnedPause()
    {
        var app = new Session("spotify", 0.8f);
        var fixture = new Fixture(app);
        await fixture.Tick(0);
        await fixture.Tick(45);
        fixture.Plan = fixture.Plan with { Transport = TimelineActivity.Unavailable };
        await fixture.Tick(110);
        Assert.Empty(app.Commands);

        fixture.Plan = fixture.Plan with { Transport = TimelineActivity.Playing };
        await fixture.Tick(120);
        Assert.Equal([("pause", 0f)], app.Commands);
        fixture.Plan = fixture.Plan with { Transport = TimelineActivity.Unavailable };
        await fixture.Tick(145);
        Assert.Equal([("pause", 0f)], app.Commands);
        Assert.Equal(0f, app.Level);

        fixture.Stop();
        await fixture.Tick(160);
        await fixture.Tick(360);
        Assert.Equal([("pause", 0f), ("play", 0f)], app.Commands);
        Assert.Equal(0.8f, app.Level);
    }

    [Fact]
    public async Task VolumeDuckingFadesToTheCeilingAndBackWithoutChangingPlayback()
    {
        var app = new Session("spotify", 0.8f);
        var quiet = new Session("chrome", 0.1f);
        var fixture = new Fixture(app, quiet);
        fixture.Plan = fixture.Plan with { Mode = MediaMode.VolumeDucking };
        await fixture.Tick(0);
        await fixture.Tick(50);
        Assert.Equal(0.5f, app.Level, 5);
        await fixture.Tick(100);
        Assert.Equal(0.2f, app.Level);
        await fixture.Tick(200);
        Assert.Equal(0.2f, app.Level);

        fixture.Stop();
        await fixture.Tick(210);
        await fixture.Tick(310);
        Assert.Equal(0.5f, app.Level, 5);
        await fixture.Tick(410);

        Assert.Equal(0.8f, app.Level);
        Assert.Equal(0.1f, quiet.Level);
        Assert.Empty(quiet.VolumeWrites);
        Assert.Empty(app.Commands);
        Assert.Empty(quiet.Commands);
    }

    [Fact]
    public async Task AmbiguousMixerMatchReportsTheLimitationAndUsesDirectMediaCommands()
    {
        var app = new Session("spotify", 0.8f);
        var secondAudio = new Session("spotify", 0.6f, instance: "browser-tab");
        var fixture = new Fixture(app) { Audio = [app, secondAudio] };

        await fixture.Tick(0);
        Assert.Equal([("pause", 0.8f)], app.Commands);
        Assert.Contains(fixture.Log, line => line.Contains("no unique active audio match", StringComparison.Ordinal));
        fixture.Stop();
        await fixture.Tick(20);

        Assert.Equal([("pause", 0.8f), ("play", 0.8f)], app.Commands);
        Assert.Empty(app.VolumeWrites);
        Assert.Empty(secondAudio.VolumeWrites);
    }

    [Fact]
    public async Task RetiringAnAudioInstanceRestoresItsOriginalVolumeWithoutTouchingItsReplacement()
    {
        var old = new Session("spotify", 0.78f);
        var replacement = new Session("spotify", 0.42f, instance: "spotify-restarted");
        var fixture = new Fixture(old);
        await fixture.Tick(0);
        await fixture.Tick(50);
        Assert.Equal(0.39f, old.Level, 5);

        fixture.Coordinator.RetireVolumeSessions([old]);
        fixture.Audio = [replacement];
        fixture.Stop();
        await fixture.Tick(75);

        Assert.Equal(0.78f, old.Level);
        Assert.Equal(0.42f, replacement.Level);
        Assert.Empty(replacement.VolumeWrites);
        Assert.Empty(old.Commands);
        Assert.False(fixture.Coordinator.HasEffects);
    }

    private sealed class Fixture
    {
        private TimeSpan _now;
        private readonly Session[] _sessions;

        public Fixture(params Session[] sessions) : this(false, sessions) { }

        public Fixture(bool deferCommands, params Session[] sessions)
        {
            _sessions = sessions;
            Audio = sessions;
            var selectedApps = sessions.Select(session => session.AppKey).ToHashSet();
            Plan = new MediaPlan(1, MediaMode.PauseResume, selectedApps, 0.2f,
                new FadeSettings(true, 100, 200, FadeCurve.Linear), Transport: TimelineActivity.Playing);
            Coordinator = new MediaCoordinator(() => _now, Log.Add, deferCommands);
        }

        public List<string> Log { get; } = [];
        public MediaCoordinator Coordinator { get; }
        public MediaPlan Plan { get; set; }
        public IReadOnlyList<IVolumeSession> Audio { get; set; }

        public void Stop() => Plan = Plan with { Engagement = 0, Transport = TimelineActivity.Stopped };

        public Task Tick(int milliseconds)
        {
            _now = TimeSpan.FromMilliseconds(milliseconds);
            return Coordinator.ReconcileAsync(_sessions, Audio, () => Plan);
        }
    }

    private sealed class Session(string app, float level, MediaStatus initialPlayback = MediaStatus.Playing,
        string? instance = null)
        : IPlaybackSession, IVolumeSession
    {
        private MediaState _state = new(initialPlayback, true, true, 0, 0);
        public string AppKey => app;
        string IPlaybackSession.Id => $"{instance ?? app}-playback";
        string IVolumeSession.Id => $"{instance ?? app}-audio";
        public float Level { get; set; } = level;
        public List<float> VolumeWrites { get; } = [];
        public List<(string Command, float Volume)> Commands { get; } = [];
        public Task<bool>? PendingPause { get; init; }

        MediaState IPlaybackSession.Read() => _state;
        AudioState IVolumeSession.Read() => new(Level, true);

        public void SetLevel(float newLevel)
        {
            Level = newLevel;
            VolumeWrites.Add(newLevel);
        }

        public Task<bool> PauseAsync()
        {
            Commands.Add(("pause", Level));
            if (PendingPause is { } pending)
            {
                return pending;
            }
            _state = _state with { Playback = MediaStatus.Paused };
            return Task.FromResult(true);
        }

        public Task<bool> PlayAsync()
        {
            Commands.Add(("play", Level));
            _state = _state with { Playback = MediaStatus.Playing };
            return Task.FromResult(true);
        }
    }
}
