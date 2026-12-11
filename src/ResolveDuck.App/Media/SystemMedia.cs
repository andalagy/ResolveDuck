using System.Runtime.InteropServices;
using ResolveDuck.Core;
using Windows.Media.Control;
using WinRT;

namespace ResolveDuck.App.Media;

internal sealed class SystemMedia(Action signal, Action<string> log) : IDisposable
{
    private static readonly Guid Unknown = new("00000000-0000-0000-C000-000000000046");
    private readonly Dictionary<nint, PlaybackSession> _sessions = [];
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private PlaybackSession[] _snapshot = [];
    private int _needsRefresh = 1;
    private long _nextId;

    internal bool HasManager => _manager is not null;

    internal async Task<PlaybackSession[]?> ReadAsync()
    {
        if (_manager is not null && Interlocked.Exchange(ref _needsRefresh, 0) == 0)
        {
            return _snapshot;
        }

        try
        {
            if (_manager is null)
            {
                using var timeout = new CancellationTokenSource(1_500);
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                    .AsTask(timeout.Token).ConfigureAwait(false);
                _manager.SessionsChanged += OnSessionsChanged;
                Interlocked.Exchange(ref _needsRefresh, 0);
            }

            var live = new HashSet<nint>();
            foreach (var session in _manager.GetSessions())
            {
                if (MediaIdentity.FromSystemMedia(session.SourceAppUserModelId) is not { } app)
                {
                    continue;
                }

                // Canonical IUnknown identifies the actual Windows session. SourceAppUserModelId
                // is suitable for preferences and can be shared by distinct live sessions.
                var key = GetComIdentity(session);
                if (live.Add(key) && !_sessions.ContainsKey(key))
                {
                    _sessions.Add(key, new PlaybackSession($"gsmtc:{++_nextId}", app, session, signal));
                }
            }

            foreach (var key in _sessions.Keys.Where(key => !live.Contains(key)).ToArray())
            {
                _sessions[key].Dispose();
                _sessions.Remove(key);
            }

            _snapshot = _sessions.Values.ToArray();
            return _snapshot;
        }
        catch (Exception error)
        {
            Interlocked.Exchange(ref _needsRefresh, 1);
            if (_manager is not null)
            {
                RemoveManager();
            }

            log($"Windows media sessions unavailable ({error.GetType().Name})");
            return null;
        }
    }

    internal void Refresh() => Interlocked.Exchange(ref _needsRefresh, 1);

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        Refresh();
        signal();
    }

    public void Dispose()
    {
        RemoveManager();
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
    }

    private void RemoveManager()
    {
        if (_manager is not { } manager)
        {
            return;
        }

        _manager = null;
        try
        {
            manager.SessionsChanged -= OnSessionsChanged;
        }
        catch (COMException)
        {
            // The Windows media service may have disconnected this manager.
        }
    }

    private static nint GetComIdentity(GlobalSystemMediaTransportControlsSession session)
    {
        var guid = Unknown;
        var native = ((IWinRTObject)session).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, in guid, out var identity));
        Marshal.Release(identity);
        GC.KeepAlive(session);
        return identity;
    }
}

internal sealed class PlaybackSession : IPlaybackSession, IDisposable
{
    private readonly GlobalSystemMediaTransportControlsSession _session;
    private readonly Action _signal;
    private long _contentRevision;
    private long _nonPausedRevision;

    public string Id { get; }
    public string AppKey => App.Key;
    internal MediaIdentity App { get; }

    internal PlaybackSession(string id, MediaIdentity app,
        GlobalSystemMediaTransportControlsSession session, Action signal)
    {
        Id = id;
        App = app;
        _session = session;
        _signal = signal;
        _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
    }

    public MediaState Read()
    {
        var info = _session.GetPlaybackInfo();
        return new MediaState(Map(info.PlaybackStatus), info.Controls.IsPauseEnabled,
            info.Controls.IsPlayEnabled, Interlocked.Read(ref _contentRevision),
            Interlocked.Read(ref _nonPausedRevision));
    }

    public Task<bool> PauseAsync() => SendAsync(() => _session.TryPauseAsync());
    public Task<bool> PlayAsync() => SendAsync(() => _session.TryPlayAsync());

    private static async Task<bool> SendAsync(Func<Windows.Foundation.IAsyncOperation<bool>> command)
    {
        using var limit = new CancellationTokenSource(1_200);
        return await command().AsTask(limit.Token).ConfigureAwait(false);
    }

    private static MediaStatus Map(GlobalSystemMediaTransportControlsSessionPlaybackStatus state) => state switch
    {
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => MediaStatus.Playing,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => MediaStatus.Paused,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped or
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => MediaStatus.Stopped,
        _ => MediaStatus.Unknown
    };

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        Interlocked.Increment(ref _contentRevision);
        _signal();
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        try
        {
            if (sender.GetPlaybackInfo().PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
            {
                Interlocked.Increment(ref _nonPausedRevision);
            }
        }
        catch (COMException)
        {
            Interlocked.Increment(ref _nonPausedRevision);
        }

        _signal();
    }

    public void Dispose()
    {
        try
        {
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
        }
        catch (COMException)
        {
            // A closed media application may already have removed its callbacks.
        }
    }
}
