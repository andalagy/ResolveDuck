using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using ResolveDuck.Core;

namespace ResolveDuck.App.Media;

internal sealed class AudioMixer(Action<string> log) : IDisposable
{
    private MMDeviceEnumerator? _enumerator;
    private MixerSession[] _sessions = [];
    private List<MMDevice> _devices = [];

    internal MixerSession[]? Refresh(Action<IReadOnlyList<MixerSession>> retiring)
    {
        List<MMDevice> devices = [];
        List<MixerSession> sessions = [];
        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            var endpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            Dictionary<uint, MediaIdentity?> applications = [];
            foreach (var endpoint in endpoints)
            {
                devices.Add(endpoint);
                var endpointId = endpoint.ID;
                var collection = endpoint.AudioSessionManager.Sessions;
                for (var index = 0; index < collection.Count; index++)
                {
                    var control = collection[index];
                    AudioSessionControl? unused = control;
                    try
                    {
                        var pid = control.GetProcessID;
                        if (pid == 0 || control.IsSystemSoundsSession || control.SimpleAudioVolume is null ||
                            control.State == AudioSessionState.AudioSessionStateExpired)
                        {
                            continue;
                        }

                        if (!applications.TryGetValue(pid, out var application))
                        {
                            application = ReadApplication(pid);
                            applications.Add(pid, application);
                        }

                        var instance = control.GetSessionInstanceIdentifier;
                        if (application is { } identity && !string.IsNullOrEmpty(instance))
                        {
                            sessions.Add(new MixerSession($"{endpointId}/{instance}", identity, control));
                            unused = null;
                        }
                    }
                    catch (COMException error)
                    {
                        log($"An audio session expired during discovery ({error.GetType().Name})");
                    }
                    finally
                    {
                        unused?.Dispose();
                    }
                }
            }

            var discovered = sessions.DistinctBy(session => session.Id).ToArray();
            var instanceIds = discovered.Select(session => session.Id).ToHashSet();
            // Offer only exact old instances to the owner for restoration. A replacement
            // session may have a different volume setting despite sharing the app identity.
            retiring(_sessions.Where(session => !instanceIds.Contains(session.Id)).ToArray());
            Release(_sessions, _devices);
            foreach (var duplicate in sessions.Except(discovered))
            {
                duplicate.Dispose();
            }

            _sessions = discovered;
            _devices = devices;
            return _sessions;
        }
        catch (Exception error)
        {
            Release(sessions, devices);
            log($"Windows audio sessions unavailable ({error.GetType().Name})");
            return null;
        }
    }

    private static MediaIdentity? ReadApplication(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            if (MediaIdentity.FromAudioProcess(process.ProcessName) is not { } executable)
            {
                return null;
            }

            using var handle = OpenProcess(0x1000, false, pid);
            if (handle.IsInvalid)
            {
                return executable;
            }

            uint count = 0;
            if (GetApplicationUserModelId(handle, ref count, null) != 122 || count is 0 or > 1_024)
            {
                return executable;
            }

            var appId = new StringBuilder((int)count);
            return GetApplicationUserModelId(handle, ref count, appId) == 0
                ? MediaIdentity.FromSystemMedia(appId.ToString())
                : executable;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        Release(_sessions, _devices);
        _enumerator?.Dispose();
        _enumerator = null;
        _sessions = [];
        _devices = [];
    }

    private void Release(IEnumerable<MixerSession> sessions, IEnumerable<MMDevice> devices)
    {
        foreach (var session in sessions)
        {
            try
            {
                session.Dispose();
            }
            catch (COMException error)
            {
                log($"An audio session disconnected ({error.GetType().Name})");
            }
        }

        foreach (var device in devices)
        {
            try
            {
                device.Dispose();
            }
            catch (COMException error)
            {
                log($"An audio endpoint disconnected ({error.GetType().Name})");
            }
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder? id);
}

internal sealed class MixerSession(string id, MediaIdentity app, AudioSessionControl control) : IVolumeSession, IDisposable
{
    public string Id => id;
    public string AppKey => app.Key;
    internal MediaIdentity App => app;

    public AudioState Read() => new(control.SimpleAudioVolume.Volume,
        control.State == AudioSessionState.AudioSessionStateActive);

    public void SetLevel(float level) => control.SimpleAudioVolume.Volume = level;

    public void Dispose() => control.Dispose();
}
