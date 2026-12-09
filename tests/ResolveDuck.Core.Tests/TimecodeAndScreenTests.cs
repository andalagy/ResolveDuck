using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class TimecodeAndScreenTests
{
    [Theory]
    [InlineData("29.97 DF", "00:00:59;29", "00:01:00;02")]
    [InlineData("29.97 DF", "00:09:59:29", "00:10:00:00")]
    [InlineData("59.94", "00:00:59;59", "00:01:00;04")]
    [InlineData("29.97 DF", "23:59:59;29", "00:00:00;00")]
    [InlineData("24", "23:59:59:23", "00:00:00:00")]
    [InlineData("120", "01:02:03:099", "01:02:03:100")]
    public void FrameNumbersStayConsecutiveAcrossSmpteBoundaries(string rate, string first, string second)
    {
        Assert.True(TimelinePoint.TryRead("timeline", first, rate, out var from));
        Assert.True(TimelinePoint.TryRead("timeline", second, rate, out var to));
        Assert.Equal(1, from.Rate.Distance(from.Frame, to.Frame));
        Assert.Equal(-1, from.Rate.Distance(to.Frame, from.Frame));
    }

    [Theory]
    [InlineData("29.97", "00:01:00;00")]
    [InlineData("59.94 DF", "00:11:00:03")]
    [InlineData("24", "00:00:00:24")]
    [InlineData("30", "24:00:00:00")]
    [InlineData("25", "00:00:60:01")]
    [InlineData("garbage", "01:00:00:00")]
    [InlineData("NaN", "00:00:00:01")]
    [InlineData("25 DF", "00:00:00:00")]
    public void InvalidTimecodesAreRejected(string rate, string code) =>
        Assert.False(TimelinePoint.TryRead("timeline", code, rate, out _));

    [Fact]
    public void WireSamplesRetainScopeAndRejectPartialOrUnexpectedMessages()
    {
        var sample = BridgeProtocol.Read("TC\tproject-1\ttimeline-2\tedit\t24\t01:00:00:04", "menu");
        Assert.Equal("menu/project-1/timeline-2/edit", sample.Point?.Context);
        Assert.Equal("Connected · Edit", sample.Status);
        Assert.Null(BridgeProtocol.Read("TC\tproject-1\ttimeline-2\tfusion\t24\t01:00:00:04", "menu").Point);
        Assert.Null(BridgeProtocol.Read("TC\tproject-1\ttimeline-2\tedit\t24\t01:", "menu").Point);
        Assert.Null(BridgeProtocol.Read("NO_TIMELINE", "menu").Point);
    }

    [Fact]
    public void ScreenIndicatorIgnoresStaticOrObscuredRegions()
    {
        var stopped = Enumerable.Repeat((byte)32, ScreenIndicator.ByteCount).ToArray();
        var playing = (byte[])stopped.Clone();
        Array.Fill(playing, (byte)170, 400, 120);
        var noisy = playing.Select(channel => (byte)(channel + 4)).ToArray();
        var obscured = Enumerable.Repeat((byte)160, ScreenIndicator.ByteCount).ToArray();
        Assert.True(ScreenIndicator.CanCalibrate(stopped, playing));
        Assert.False(ScreenIndicator.CanCalibrate(stopped, stopped));
        Assert.False(ScreenIndicator.CanCalibrate(stopped, obscured));
        Assert.Equal(TimelineActivity.Stopped, ScreenIndicator.Classify(stopped, stopped, playing));
        Assert.Equal(TimelineActivity.Playing, ScreenIndicator.Classify(noisy, stopped, playing));
        Assert.Equal(TimelineActivity.Unavailable, ScreenIndicator.Classify(obscured, stopped, playing));
    }

    [Fact]
    public void IndicatorDebouncerRequiresPersistentPlayingPatch()
    {
        var debouncer = new IndicatorDebouncer();
        Assert.Equal(TimelineActivity.Unavailable, debouncer.Observe(TimelineActivity.Stopped, At(0)));
        Assert.Equal(TimelineActivity.Stopped, debouncer.Observe(TimelineActivity.Stopped, At(50)));
        Assert.Equal(TimelineActivity.Stopped, debouncer.Observe(TimelineActivity.Playing, At(75)));
        Assert.Equal(TimelineActivity.Stopped, debouncer.Observe(TimelineActivity.Stopped, At(100)));
        Assert.Equal(TimelineActivity.Stopped, debouncer.Observe(TimelineActivity.Playing, At(125)));
        Assert.Equal(TimelineActivity.Playing, debouncer.Observe(TimelineActivity.Playing, At(175)));
        Assert.Equal(TimelineActivity.Playing, debouncer.Observe(TimelineActivity.Unavailable, At(180)));
        Assert.Equal(TimelineActivity.Unavailable, debouncer.Observe(TimelineActivity.Unavailable, At(280)));
    }

    private static TimeSpan At(int ms) => TimeSpan.FromMilliseconds(ms);
}
