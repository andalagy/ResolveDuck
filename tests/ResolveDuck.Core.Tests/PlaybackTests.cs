using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class PlaybackTests
{
    [Theory]
    [InlineData(23.976, 15)]
    [InlineData(24, 20)]
    [InlineData(25, 16)]
    [InlineData(29.97, 20)]
    [InlineData(30, 20)]
    [InlineData(59.94, 25)]
    [InlineData(60, 20)]
    public void StandardCadenceIsDetectedWithinTargetOnRegularSamples(double fps, int interval)
    {
        var detector = new PlaybackDetector();
        var rate = new FrameRate(fps, (int)Math.Round(fps), false);
        int? onset = null;
        for (var ms = 0; ms < 2_000; ms += interval)
        {
            var frame = 86_000 + (long)(fps * ms / 1_000);
            var activity = detector.Observe(new TimelinePoint("project/timeline/edit", frame, rate), At(ms));
            if (activity == TimelineActivity.Playing)
            {
                onset ??= ms;
            }

            if (ms >= 150)
            {
                Assert.Equal(TimelineActivity.Playing, activity);
            }
        }

        Assert.NotNull(onset);
        Assert.InRange(onset.Value, 75, 150);
    }

    [Fact]
    public void ReverseCadenceAndJitterStillQualify()
    {
        var detector = new PlaybackDetector();
        int[] times = [0, 16, 31, 50, 73, 86, 110, 126, 147, 166, 186, 207, 235, 256];
        var result = TimelineActivity.Unavailable;
        foreach (var ms in times)
        {
            result = detector.Observe(Point(12000 - ms * 24 / 1000), At(ms));
            if (ms >= 126)
            {
                Assert.Equal(TimelineActivity.Playing, result);
            }
        }

        Assert.Equal(TimelineActivity.Playing, result);
    }

    [Fact]
    public void ScrubsJumpsAndIndividualStepsDoNotImplyPlayback()
    {
        var detector = new PlaybackDetector();
        var events = new Dictionary<int, int>
        {
            [40] = 1, [60] = 2, [80] = 3,       // Quick burst of frame steps.
            [260] = 4, [500] = 5, [740] = 6,    // Deliberate single frame steps.
            [860] = 500, [880] = 539, [900] = 488, [920] = 462,
            [940] = 470, [960] = 4000, [980] = 4015
        };

        var frame = 0;
        for (var ms = 0; ms <= 1_300; ms += 20)
        {
            frame = events.GetValueOrDefault(ms, frame);
            Assert.Equal(TimelineActivity.Stopped, detector.Observe(Point(frame), At(ms)));
        }
    }

    [Fact]
    public void SlowSequentialDraggingDoesNotLookLikeUnitSpeed()
    {
        var detector = new PlaybackDetector();
        for (var ms = 0; ms < 3_000; ms += 20)
        {
            Assert.Equal(TimelineActivity.Stopped, detector.Observe(Point(ms / 100), At(ms)));
        }
    }

    [Fact]
    public void UnchangedFramesDebounceToStoppedAndNewPlaybackCanEngage()
    {
        var detector = PlayingDetector();
        var result = TimelineActivity.Playing;
        for (var ms = 220; ms <= 340; ms += 20)
        {
            result = detector.Observe(Point(4), At(ms));
        }

        Assert.Equal(TimelineActivity.Stopped, result);

        for (var ms = 360; ms <= 540; ms += 20)
        {
            result = detector.Observe(Point(4 + (ms - 340) * 24 / 1_000), At(ms));
        }

        Assert.Equal(TimelineActivity.Playing, result);
    }

    [Fact]
    public void LargeSeekScopeSwapAndDisconnectionResetHistory()
    {
        var detector = PlayingDetector();
        Assert.Equal(TimelineActivity.Stopped, detector.Observe(Point(3000), At(220)));
        Assert.Equal(TimelineActivity.Stopped, detector.Observe(Point(3001, "different"), At(240)));
        Assert.Equal(TimelineActivity.Unavailable, detector.Observe(null, At(260)));
        Assert.Equal(TimelineActivity.Stopped, detector.Observe(Point(3002, "different"), At(280)));
    }

    [Fact]
    public void ResumeDelayDoesNotReleaseAcrossRapidStopStart()
    {
        var gate = new TransportGate();
        gate.Observe(TimelineActivity.Playing, true, At(100), At(50), At(160));
        Assert.False(gate.Engaged);
        gate.Observe(TimelineActivity.Playing, true, At(150), At(50), At(160));
        Assert.True(gate.Engaged);
        gate.Observe(TimelineActivity.Stopped, true, At(180), At(50), At(160));
        gate.Observe(TimelineActivity.Playing, true, At(300), At(50), At(160));
        Assert.True(gate.Engaged);
        Assert.Equal(1, gate.Engagement);
        gate.Observe(TimelineActivity.Stopped, true, At(450), At(50), At(160));
        gate.Observe(TimelineActivity.Stopped, true, At(611), At(50), At(160));
        Assert.False(gate.Engaged);
    }

    [Theory]
    [InlineData(false, TimelineActivity.Playing)]
    [InlineData(true, TimelineActivity.Unavailable)]
    public void DisableOrDisconnectImmediatelyDisarms(bool enabled, TimelineActivity activity)
    {
        var gate = new TransportGate();
        gate.Observe(TimelineActivity.Playing, true, At(1), At(0), At(200));
        Assert.True(gate.Engaged);
        gate.Observe(activity, enabled, At(2), At(0), At(200));
        Assert.False(gate.Engaged);
        gate.Observe(TimelineActivity.Playing, true, At(3), At(0), At(200));
        Assert.Equal(2, gate.Engagement);
    }

    private static PlaybackDetector PlayingDetector()
    {
        var detector = new PlaybackDetector();
        for (var ms = 0; ms < 200; ms += 20)
        {
            detector.Observe(Point(ms * 24 / 1_000), At(ms));
        }

        Assert.Equal(TimelineActivity.Playing, detector.Observe(Point(4), At(200)));
        return detector;
    }

    private static TimelinePoint Point(int frame, string context = "project/timeline/edit") =>
        new(context, frame, new FrameRate(24, 24, false));

    private static TimeSpan At(int ms) => TimeSpan.FromMilliseconds(ms);
}
