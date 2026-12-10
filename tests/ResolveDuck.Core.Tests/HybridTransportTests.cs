using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class HybridTransportTests
{
    [Fact]
    public void BusyApiNeverStartsPlaybackWithoutVisualEvidence()
    {
        Assert.Equal(new TransportDecision(TimelineActivity.Unavailable, TransportSource.None),
            HybridTransport.Decide(TimelineActivity.Playing, false, TimelineActivity.Unavailable, true, true));
        Assert.Equal(new TransportDecision(TimelineActivity.Stopped, TransportSource.Visual),
            HybridTransport.Decide(TimelineActivity.Playing, false, TimelineActivity.Stopped, false, true));
    }

    [Theory]
    [InlineData(TimelineActivity.Playing, true, TimelineActivity.Stopped, TimelineActivity.Playing, TransportSource.Timecode)]
    [InlineData(TimelineActivity.Stopped, true, TimelineActivity.Playing, TimelineActivity.Stopped, TransportSource.Timecode)]
    [InlineData(TimelineActivity.Playing, false, TimelineActivity.Playing, TimelineActivity.Unavailable, TransportSource.None)]
    public void NativeOnlyIgnoresEvenConfirmedVisualAndShortcutEvidence(TimelineActivity timecode, bool fresh,
        TimelineActivity screen, TimelineActivity expected, TransportSource source)
    {
        Assert.Equal(new TransportDecision(expected, source),
            HybridTransport.Decide(timecode, fresh, screen, true, true, allowVisual: false));
    }

    [Fact]
    public void VisualStartAndAutomaticStopWorkThroughAScriptingStall()
    {
        var indicator = new IndicatorDebouncer();
        var gate = new TransportGate();
        foreach (var (time, raw) in new[]
        {
            (0, TimelineActivity.Stopped), (50, TimelineActivity.Stopped),
            (100, TimelineActivity.Playing), (125, TimelineActivity.Playing), (150, TimelineActivity.Playing),
            (400, TimelineActivity.Stopped), (425, TimelineActivity.Stopped), (450, TimelineActivity.Stopped)
        })
        {
            var now = Ms(time);
            var visual = indicator.Observe(raw, now);
            var decision = HybridTransport.Decide(TimelineActivity.Unavailable, false, visual, false, true);
            gate.Observe(decision.Activity, true, now, TimeSpan.Zero, TimeSpan.Zero);
            Assert.Equal(time is >= 150 and < 450, gate.Engaged);
        }

        Assert.Equal(1, gate.Engagement);
    }

    [Fact]
    public void ShortcutAcceleratesConfirmationButNeedsMatchingIndependentSamples()
    {
        var detector = new IndicatorDebouncer();
        detector.Observe(TimelineActivity.Stopped, Ms(0));
        detector.Observe(TimelineActivity.Stopped, Ms(50));
        Assert.Equal(TimelineActivity.Stopped, detector.Observe(TimelineActivity.Playing, Ms(75), true));
        Assert.Equal(TimelineActivity.Playing, detector.Observe(TimelineActivity.Playing, Ms(99), true));
        Assert.True(detector.ShortcutConfirmed);
        Assert.False(HybridTransport.Supports(TransportKey.K, TimelineActivity.Playing));
        Assert.False(HybridTransport.Supports(TransportKey.J, TimelineActivity.Stopped));
        Assert.False(HybridTransport.Supports(TransportKey.Space, TimelineActivity.Unavailable));
    }

    [Theory]
    [InlineData(TimelineActivity.Playing, TimelineActivity.Stopped, TimelineActivity.Playing)]
    [InlineData(TimelineActivity.Stopped, TimelineActivity.Playing, TimelineActivity.Playing)]
    [InlineData(TimelineActivity.Stopped, TimelineActivity.Stopped, TimelineActivity.Stopped)]
    [InlineData(TimelineActivity.Stopped, TimelineActivity.Unavailable, TimelineActivity.Unavailable)]
    [InlineData(TimelineActivity.Stopped, null, TimelineActivity.Stopped)]
    public void MatchesForwardReverseAndStopIndependently(TimelineActivity forward,
        TimelineActivity? reverse, TimelineActivity expected) =>
        Assert.Equal(expected, HybridTransport.CombineIndicators(forward, reverse));

    [Fact]
    public void LoopBoundaryKeepsEngagementAndFreshApiCanRecoverWithoutVisual()
    {
        var gate = new TransportGate();
        foreach (var state in new[] { TimelineActivity.Playing, TimelineActivity.Stopped, TimelineActivity.Playing })
        {
            var decision = HybridTransport.Decide(state, true, TimelineActivity.Playing, false, true);
            gate.Observe(decision.Activity, true, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        }

        Assert.True(gate.Engaged);
        Assert.Equal(1, gate.Engagement);
        Assert.Equal(TransportSource.Timecode, HybridTransport.Decide(TimelineActivity.Playing, true,
            TimelineActivity.Unavailable, false, true).Source);
        Assert.Equal(TransportSource.Timecode, HybridTransport.Decide(TimelineActivity.Playing, true,
            TimelineActivity.Stopped, false, false).Source);
    }

    [Fact]
    public void FirstFrameAndSeekAreNeitherConfirmedStoppedNorPlaying()
    {
        var detector = new TimecodeEvidence();
        var first = new TimelinePoint("edit", 300, new FrameRate(24, 24, false));
        Assert.Equal(TimelineActivity.Unavailable, detector.Observe(first, Ms(0)));
        Assert.Equal(TimelineActivity.Unavailable, detector.Observe(first, Ms(100)));
        Assert.Equal(TimelineActivity.Stopped, detector.Observe(first, Ms(125)));
        Assert.Equal(TimelineActivity.Unavailable, detector.Observe(first with { Frame = 600 }, Ms(145)));
        Assert.Equal(TimelineActivity.Unavailable, detector.Observe(null, Ms(180)));
    }

    [Fact]
    public void SubtleHoverMatchesTheSameTransportAndAnOverlayDoesNot()
    {
        var stopped = Enumerable.Repeat((byte)32, ScreenIndicator.ByteCount).ToArray();
        var playing = (byte[])stopped.Clone();
        Array.Fill(playing, (byte)194, 460, 126);
        var hovered = playing.Select(channel => (byte)(channel + 9)).ToArray();
        Assert.Equal(TimelineActivity.Playing, ScreenIndicator.Measure(hovered, stopped, playing).Activity);
        Array.Fill(hovered, (byte)210, 0, 1100);
        Assert.Equal(TimelineActivity.Unavailable, ScreenIndicator.Measure(hovered, stopped, playing).Activity);
    }

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
}
