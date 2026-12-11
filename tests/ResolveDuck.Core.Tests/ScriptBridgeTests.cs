using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.Core.Tests;

public sealed class ScriptBridgeTests
{
    private const string Timecode = "TC\tproject-a\ttimeline-a\tedit\t24\t01:00:00:00";

    [Fact]
    public async Task BridgeKeepsItsHandshakeAndVisualTransportDuringABlockedCall()
    {
        await using var harness = new Harness();
        using var client = await harness.ConnectAsync();
        await client.HandshakeAsync();
        Assert.Equal("S\t1", await client.ReadAsync());
        await client.SendAsync($"PONG\t1\nRESULT\t1\t{Timecode}\n");
        Assert.Equal("S\t2", await client.ReadAsync());
        Assert.Equal("Connected · Edit", harness.Bridge.State.Latest?.Sample.Status);
        await client.SendAsync("PONG\t2\nBEGIN\tGetCurrentPage\n");
        await harness.UntilAsync(state => state.Timeouts == 1 && state.Pending?.Method == "GetCurrentPage");

        Assert.Equal(BridgePhase.Ready, harness.Bridge.State.Phase);
        Assert.True(harness.Bridge.State.Busy(Clock.Now));
        Assert.NotNull(harness.Bridge.State.LastContact);
        var gate = new TransportGate();
        var coordinator = new MediaCoordinator(() => Clock.Now, _ => { });
        var external = new MediaFixture();
        var plan = MediaPlan.Inactive;
        foreach (var (milliseconds, screen) in new[]
        {
            (0, TimelineActivity.Playing), (32, TimelineActivity.Playing),
            (64, TimelineActivity.Playing), (280, TimelineActivity.Playing),
            (460, TimelineActivity.Stopped), (492, TimelineActivity.Stopped), (530, TimelineActivity.Stopped)
        })
        {
            // The IPC is still genuinely waiting for an API response during the entire scenario.
            Assert.True(harness.Bridge.State.Busy(Clock.Now));
            var at = TimeSpan.FromMilliseconds(milliseconds);
            var visual = external.Debouncer.Observe(screen, at);
            var decision = HybridTransport.Decide(TimelineActivity.Unavailable, false, visual, false, true);
            gate.Observe(decision.Activity, true, at, TimeSpan.Zero, TimeSpan.Zero);
            if (gate.Engaged && plan.Engagement == 0)
            {
                plan = new MediaPlan(gate.Engagement, MediaMode.PauseResume, new HashSet<string> { external.AppKey }, 0);
            }
            else if (!gate.Engaged)
            {
                plan = MediaPlan.Inactive;
            }

            await coordinator.ReconcileAsync([external], null, () => plan);
        }

        Assert.Equal(["pause", "play"], external.Commands);
        await client.SendAsync($"END\tGetCurrentPage\nRESULT\t2\t{Timecode}\n");
        Assert.Equal("S\t3", await client.ReadAsync());
        Assert.Contains("GetCurrentPage", harness.Bridge.State.Timings);
        Assert.Contains(harness.Messages, message => message.Contains("API recovered", StringComparison.Ordinal));

        await client.SendAsync("PONG\t3\nBEGIN\tGetCurrentTimecode\nERR\tGetCurrentTimecode\tfixture failure\nRESULT\t3\tREAD_ERROR\n");
        Assert.Equal("S\t4", await client.ReadAsync());
        Assert.Contains(harness.Messages, message => message.Contains("API exception · GetCurrentTimecode", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VersionMismatchDoesNotConnectAndModeToggleReopensListener()
    {
        await using var harness = new Harness();
        using (var legacy = await harness.ConnectAsync())
        {
            await legacy.SendAsync("HELLO\tRD1\tmenu\n");
            Assert.Null(await legacy.ReadAsync());
        }

        await harness.UntilAsync(state => state.Detail?.Contains("handshake", StringComparison.Ordinal) == true);
        Assert.NotEqual(BridgePhase.Ready, harness.Bridge.State.Phase);
        harness.Bridge.Enable(false);
        await harness.UntilAsync(state => state.Phase == BridgePhase.Disabled);
        harness.Bridge.Enable(true);

        using var client = await harness.ConnectAsync();
        await client.HandshakeAsync();
        Assert.Equal("S\t1", await client.ReadAsync());
        await client.SendAsync($"PONG\t1\nRESULT\t1\t{Timecode}\n");
        Assert.Equal("S\t2", await client.ReadAsync());
        Assert.NotNull(harness.Bridge.State.Latest?.Sample.Point);
        harness.Bridge.Enable(false);
        Assert.Null(await client.ReadAsync());
    }

    [Fact]
    public async Task StudioDiagnosticMeasuresCachedCallsByWindowState()
    {
        var zoomed = 0;
        StudioWindowSnapshot WindowState() => new(42, Volatile.Read(ref zoomed) == 0
            ? StudioWindowMode.Windowed : StudioWindowMode.Maximized);

        await using var harness = new Harness("studio", () => true, WindowState);
        using var client = await harness.ConnectAsync();
        await client.HandshakeAsync("studio");
        Assert.Equal("T\t1", await client.ReadAsync());
        await client.SendAsync($"PONG\t1\nBEGIN\tGetCurrentProject\nEND\tGetCurrentProject\n" +
            $"BEGIN\tGetCurrentTimecode\nEND\tGetCurrentTimecode\nRESULT\t1\t{Timecode}\n");
        Assert.Equal("T\t2", await client.ReadAsync());
        Assert.True(harness.Bridge.State.Latest?.CachedProbe);
        Assert.Contains("0/0 valid", harness.Bridge.StudioTimingComparison.Split('\n')[0]);

        await client.SendAsync("PONG\t2\nBEGIN\tGetCurrentTimecode\n");
        await harness.UntilAsync(state => state.Timeouts > 0 && state.Pending is { DirectTimecode: true });
        // Allow a possible timer crossing while the handshake sample was still being processed.
        while (!harness.Bridge.StudioTimingComparison.Contains("1 soft timeouts", StringComparison.Ordinal))
        {
            await Task.Delay(10, harness.Stop);
        }
        await client.SendAsync($"END\tGetCurrentTimecode\nRESULT\t2\t{Timecode}\n");
        Assert.Equal("T\t3", await client.ReadAsync());
        Assert.Contains("1/1 valid · 0 changed · 1 soft timeouts", harness.Bridge.StudioTimingComparison);

        // The third request was dispatched before the window was maximized. Its
        // completed duration belongs to neither stable display-state group.
        Volatile.Write(ref zoomed, 1);
        await client.SendAsync($"PONG\t3\nBEGIN\tGetCurrentTimecode\nEND\tGetCurrentTimecode\nRESULT\t3\t{Timecode}\n");
        Assert.Equal("T\t4", await client.ReadAsync());
        var advanced = Timecode[..^2] + "01";
        await client.SendAsync($"PONG\t4\nBEGIN\tGetCurrentTimecode\nEND\tGetCurrentTimecode\nRESULT\t4\t{Timecode}\n");
        Assert.Equal("T\t5", await client.ReadAsync());
        await client.SendAsync($"PONG\t5\nBEGIN\tGetCurrentTimecode\nEND\tGetCurrentTimecode\nRESULT\t5\t{advanced}\n");
        Assert.Equal("T\t6", await client.ReadAsync());
        Assert.Contains("1/1 valid · 0 changed · 1 soft timeouts", harness.Bridge.StudioTimingComparison);
        Assert.Contains("2/2 valid · 1 changed · 0 soft timeouts", harness.Bridge.StudioTimingComparison);

        harness.Bridge.ResetTimingComparison();
        Assert.DoesNotContain("1/1 valid", harness.Bridge.StudioTimingComparison);
        Assert.DoesNotContain("2/2 valid", harness.Bridge.StudioTimingComparison);
    }

    [Fact]
    public async Task StudioRestartSwitchesFromRegularSamplesToCachedRequests()
    {
        var diagnostic = 0;
        await using var harness = new Harness("studio", () => Volatile.Read(ref diagnostic) == 1);
        using (var regular = await harness.ConnectAsync())
        {
            await regular.HandshakeAsync("studio");
            Assert.Equal("S\t1", await regular.ReadAsync());
            await regular.SendAsync($"PONG\t1\nRESULT\t1\t{Timecode}\n");
            Assert.Equal("S\t2", await regular.ReadAsync());
            Assert.False(harness.Bridge.State.Latest?.CachedProbe);
            Volatile.Write(ref diagnostic, 1);
            harness.Bridge.Restart();
            Assert.Null(await regular.ReadAsync());
        }

        using var cached = await harness.ConnectAsync();
        await cached.HandshakeAsync("studio");
        Assert.Equal("T\t1", await cached.ReadAsync());
    }

    [Fact]
    public async Task PlaybackTraceCorrelatesNativeTimeoutWithInputsAndVisualTransitions()
    {
        var trace = new ResolvePlaybackTrace();
        trace.RecordVisual(TimelineActivity.Playing, Clock.Now);
        trace.RecordKeyboard(TransportKey.J, Clock.Now);
        trace.RecordVisual(TimelineActivity.Playing, Clock.Now);

        await using var harness = new Harness("studio", () => true, trace: trace);
        using var client = await harness.ConnectAsync();
        await client.HandshakeAsync("studio");
        Assert.Equal("T\t1", await client.ReadAsync());
        await client.SendAsync($"PONG\t1\nBEGIN\tGetCurrentTimecode\nEND\tGetCurrentTimecode\nRESULT\t1\t{Timecode}\n");
        Assert.Equal("T\t2", await client.ReadAsync());
        await client.SendAsync("PONG\t2\nBEGIN\tGetCurrentTimecode\n");
        await harness.UntilAsync(state => state.Pending is { Method: "GetCurrentTimecode" });
        trace.RecordKeyboard(TransportKey.K, Clock.Now);
        trace.RecordVisual(TimelineActivity.Stopped, Clock.Now);
        await harness.UntilAsync(state => state.Timeouts > 0);

        var advanced = Timecode[..^2] + "02";
        await client.SendAsync($"END\tGetCurrentTimecode\nRESULT\t2\t{advanced}\n");
        Assert.Equal("T\t3", await client.ReadAsync());
        await client.SendAsync("PONG\t3\nBEGIN\tGetCurrentTimecode\nERR\tGetCurrentTimecode\tfixture error\nRESULT\t3\tREAD_ERROR\n");
        Assert.Equal("T\t4", await client.ReadAsync());

        var report = trace.DescribeRecent();
        Assert.Contains("GetCurrentTimecode BEGIN", report);
        Assert.Contains("GetCurrentTimecode END", report);
        Assert.Contains("GetCurrentTimecode ERR", report);
        Assert.Contains("timecode 01:00:00:02 · delta +2 frames", report);
        Assert.Contains("timecode — · delta — frames · Resolve could not read the timeline", report);
        Assert.Contains("visual at start Visual Playing", report);
        Assert.Contains("visual at observation Visual Stopped", report);
        Assert.Contains("key at start Key J", report);
        Assert.Contains("changes during interval Key K", report);
        Assert.Contains("Studio API recovered", report);
        Assert.Single(report.Split(Environment.NewLine),
            line => line.EndsWith("] Visual Playing", StringComparison.Ordinal));
    }

    [WindowsFact]
    public async Task WindowsCrtFopenModesUsedByLuaCanHandshakeAndSample()
    {
        await using var harness = new Harness();
        await harness.UntilAsync(state => state.Phase == BridgePhase.Listening);
        var payload = await Task.Run(() => ExchangeWithCrt(harness.Prefix)).WaitAsync(harness.Stop);
        Assert.StartsWith("S\t1", payload);
    }

    private static string ExchangeWithCrt(string prefix)
    {
        var basePath = $@"\\.\pipe\{prefix}";
        var samples = FOpen(basePath + "-samples", "r+b");
        Assert.NotEqual(0, samples);
        try
        {
            var commands = FOpen(basePath + "-commands", "rb");
            Assert.NotEqual(0, commands);
            try
            {
                Assert.Equal(0, SetBufferMode(samples, 0, 4, 0));
                Assert.Equal(0, SetBufferMode(commands, 0, 4, 0));
                Assert.True(FPuts("HELLO\tRD2\tmenu\n", samples) >= 0);
                Assert.Equal(0, FFlush(samples));
                var buffer = new StringBuilder(160);
                Assert.NotEqual(0, FGets(buffer, buffer.Capacity, commands));
                Assert.Equal("READY\tRD2\n", buffer.ToString());
                buffer.Clear();
                Assert.NotEqual(0, FGets(buffer, buffer.Capacity, commands));
                Assert.True(FPuts($"PONG\t1\nRESULT\t1\t{Timecode}\n", samples) >= 0);
                Assert.Equal(0, FFlush(samples));
                // A second request verifies the host processed the first sample before we disconnect.
                var request = buffer.ToString();
                buffer.Clear();
                Assert.NotEqual(0, FGets(buffer, buffer.Capacity, commands));
                Assert.Equal("S\t2\n", buffer.ToString());
                return request;
            }
            finally
            {
                FClose(commands);
            }
        }
        finally
        {
            FClose(samples);
        }
    }

    [DllImport("ucrtbase.dll", EntryPoint = "fopen", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint FOpen([MarshalAs(UnmanagedType.LPStr)] string path, [MarshalAs(UnmanagedType.LPStr)] string mode);

    [DllImport("ucrtbase.dll", EntryPoint = "fputs", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPuts([MarshalAs(UnmanagedType.LPStr)] string value, nint stream);

    [DllImport("ucrtbase.dll", EntryPoint = "setvbuf", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetBufferMode(nint stream, nint buffer, int mode, nuint size);

    [DllImport("ucrtbase.dll", EntryPoint = "fflush", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FFlush(nint stream);

    [DllImport("ucrtbase.dll", EntryPoint = "fgets", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint FGets([MarshalAs(UnmanagedType.LPStr)] StringBuilder buffer, int length, nint stream);

    [DllImport("ucrtbase.dll", EntryPoint = "fclose", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FClose(nint stream);

    private sealed class MediaFixture : IPlaybackSession
    {
        internal readonly IndicatorDebouncer Debouncer = new();
        internal List<string> Commands { get; } = [];
        private bool _playing = true;
        public string Id => "test-spotify";
        public string AppKey => "spotify";
        public MediaState Read() => new(_playing ? MediaStatus.Playing : MediaStatus.Paused, true, true, 0, 0);
        public Task<bool> PauseAsync()
        {
            Commands.Add("pause");
            _playing = false;
            return Task.FromResult(true);
        }

        public Task<bool> PlayAsync()
        {
            Commands.Add("play");
            _playing = true;
            return Task.FromResult(true);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(8));
        private readonly Task _server;
        internal ConcurrentQueue<string> Messages { get; } = new();
        internal string Prefix { get; } = "rd-test-" + Guid.NewGuid().ToString("N");
        internal ScriptBridge Bridge { get; }
        internal CancellationToken Stop => _stop.Token;

        internal Harness(string channel = "menu", Func<bool>? diagnostic = null, Func<StudioWindowSnapshot>? windowState = null,
            ResolvePlaybackTrace? trace = null)
        {
            Bridge = new ScriptBridge(channel == "studio" ? "Studio" : "Workspace", Prefix, channel, Messages.Enqueue,
                diagnostic, windowState, trace);
            Bridge.Enable(true);
            _server = Bridge.RunAsync(Stop);
        }

        internal async Task<Client> ConnectAsync()
        {
            await UntilAsync(state => state.Phase == BridgePhase.Listening);
            var client = new Client(Prefix, Stop);
            await client.ConnectAsync();
            return client;
        }

        internal async Task UntilAsync(Func<ScriptBridge.Snapshot, bool> condition)
        {
            while (!condition(Bridge.State))
            {
                await Task.Delay(10, Stop);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _server;
            _stop.Dispose();
        }
    }

    private sealed class Client(string prefix, CancellationToken stop) : IDisposable
    {
        private readonly NamedPipeClientStream _commands = new(".", prefix + "-commands", PipeDirection.In, PipeOptions.Asynchronous);
        private readonly NamedPipeClientStream _samples = new(".", prefix + "-samples", PipeDirection.InOut, PipeOptions.Asynchronous);
        private StreamReader? _reader;

        internal async Task ConnectAsync()
        {
            await Task.WhenAll(_samples.ConnectAsync(stop), _commands.ConnectAsync(stop));
            _reader = new StreamReader(_commands);
        }

        internal async Task HandshakeAsync(string channel = "menu")
        {
            await SendAsync($"HELLO\tRD2\t{channel}\n");
            Assert.Equal("READY\tRD2", await ReadAsync());
        }

        internal ValueTask SendAsync(string data) => _samples.WriteAsync(Encoding.ASCII.GetBytes(data), stop);
        internal ValueTask<string?> ReadAsync() => _reader!.ReadLineAsync(stop);
        public void Dispose()
        {
            _reader?.Dispose();
            _commands.Dispose();
            _samples.Dispose();
        }
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Requires the Windows UCRT named-pipe implementation";
            }
        }
    }
}
