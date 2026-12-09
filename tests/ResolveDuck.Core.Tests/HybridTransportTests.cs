using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using ResolveDuck.App.Resolve;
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
    public async Task NamedPipeBridgeSurvivesABlockedCallAndReportsRecovery()
    {
        var prefix = "rd-test-" + Guid.NewGuid().ToString("N");
        var messages = new ConcurrentQueue<string>();
        var bridge = new ScriptBridge("Test", prefix, () => true, messages.Enqueue);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var worker = bridge.RunAsync(stop.Token);
        try
        {
            using var commands = new NamedPipeClientStream(".", prefix + "-commands", PipeDirection.In, PipeOptions.Asynchronous);
            using var samples = new NamedPipeClientStream(".", prefix + "-samples", PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(commands.ConnectAsync(stop.Token), samples.ConnectAsync(stop.Token));
            var command = new byte[1];
            await commands.ReadExactlyAsync(command, stop.Token);
            Assert.Equal((byte)'s', command[0]);

            await samples.WriteAsync(Encoding.UTF8.GetBytes("BEGIN\tGetCurrentPage\n"), stop.Token);
            while (!messages.Any(message => message.Contains("API soft timeout", StringComparison.Ordinal)))
            {
                await Task.Delay(15, stop.Token);
            }

            Assert.True(bridge.Connected);
            Assert.Null(bridge.Latest);
            Assert.Equal("GetCurrentPage", bridge.Pending?.Method);
            await samples.WriteAsync(Encoding.UTF8.GetBytes(
                "END\tGetCurrentPage\nTC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:00\n"), stop.Token);

            // Receiving another command on the same pipe proves the worker wasn't reconnected.
            await commands.ReadExactlyAsync(command, stop.Token);
            Assert.Equal((byte)'s', command[0]);
            Assert.Equal("Connected · Edit", bridge.Latest?.Sample.Status);
            Assert.Contains("GetCurrentPage", bridge.Timings);
            Assert.Contains(messages, message => message.Contains("API responded after", StringComparison.Ordinal));

            await samples.WriteAsync(Encoding.UTF8.GetBytes(
                "BEGIN\tGetCurrentTimecode\nERR\tGetCurrentTimecode\ttest exception\nREAD_ERROR\n"), stop.Token);
            await commands.ReadExactlyAsync(command, stop.Token);
            Assert.Contains(messages, message => message.Contains("API exception · GetCurrentTimecode", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await worker;
        }
    }

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
}
