using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ResolveDuck.App.Platform;
using ResolveDuck.Core;

namespace ResolveDuck.App.Resolve;

internal sealed class ScreenCapture
{
    private nint _previousWindow;
    private uint _previousPid;
    private bool _isResolve;
    private TimeSpan _lastCheck;

    internal readonly record struct Target(nint Handle, int X, int Y, int Width, int Height, uint Dpi);
    internal readonly record struct Location(int X, int Y, int Width, int Height, uint Dpi);

    internal Target? ForegroundResolve()
    {
        var window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out var pid) == 0 || pid == 0)
        {
            return null;
        }

        if (window != _previousWindow || pid != _previousPid || Clock.Now - _lastCheck > TimeSpan.FromSeconds(1))
        {
            _previousWindow = window;
            _previousPid = pid;
            _lastCheck = Clock.Now;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                _isResolve = process.ProcessName.Equals("Resolve", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                _isResolve = false;
            }
        }

        var position = new Point();
        if (!_isResolve || !GetClientRect(window, out var client) || !ClientToScreen(window, ref position))
        {
            return null;
        }

        return new Target(window, position.X, position.Y, client.Right, client.Bottom, GetDpiForWindow(window));
    }

    internal Location? LocateCursor()
    {
        if (ForegroundResolve() is not { } target || !GetCursorPos(out var cursor))
        {
            return null;
        }

        var x = cursor.X - target.X;
        var y = cursor.Y - target.Y;
        return Fits(target, x, y) ? new Location(x, y, target.Width, target.Height, target.Dpi) : null;
    }

    internal byte[]? Capture(Location location)
    {
        if (ForegroundResolve() is not { } target || target.Dpi != location.Dpi ||
            target.Width != location.Width || target.Height != location.Height)
        {
            return null;
        }

        return Capture(target, location.X, location.Y);
    }

    internal static byte[]? Capture(Target target, int x, int y)
    {
        if (!Fits(target, x, y) || GetForegroundWindow() != target.Handle)
        {
            return null;
        }

        const int size = ScreenIndicator.Size;
        var left = target.X + x - size / 2;
        var top = target.Y + y - size / 2;
        if (!Visible(target, left, top) || !Visible(target, left + size - 1, top) ||
            !Visible(target, left, top + size - 1) || !Visible(target, left + size - 1, top + size - 1) ||
            !Visible(target, target.X + x, target.Y + y))
        {
            return null;
        }

        using var bitmap = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            try
            {
                graphics.CopyFromScreen(left, top, 0, 0, new Size(size, size), CopyPixelOperation.SourceCopy);
            }
            catch (Win32Exception)
            {
                return null;
            }
        }

        if (GetForegroundWindow() != target.Handle)
        {
            return null;
        }

        var pixels = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try
        {
            var bytes = new byte[ScreenIndicator.ByteCount];
            for (var row = 0; row < size; row++)
            {
                Marshal.Copy(pixels.Scan0 + row * pixels.Stride, bytes, row * size * 3, size * 3);
            }

            return bytes;
        }
        finally
        {
            bitmap.UnlockBits(pixels);
        }
    }

    private static bool Fits(Target target, int x, int y) => target.Dpi != 0 &&
        x >= ScreenIndicator.Size / 2 && y >= ScreenIndicator.Size / 2 &&
        x < target.Width - ScreenIndicator.Size / 2 && y < target.Height - ScreenIndicator.Size / 2;

    private static bool Visible(Target target, int x, int y) =>
        GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2) == target.Handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref Point point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
}

internal sealed record TransportHint(TransportKey Key, nint Window, TimeSpan At);
internal readonly record struct ScreenReading(TimelineActivity Activity, TimelineActivity Forward,
    TimelineActivity? Reverse, bool ShortcutConfirmed, bool DualCalibration, string Status);

internal sealed class ScreenPlayback
{
    private readonly ScreenCapture _capture = new();
    private readonly IndicatorDebouncer _debounce = new();
    private TimeSpan _nextCapture;
    private ScreenReading _last;
    private nint _lastWindow;
    private TimeSpan _indicatorChangedAt;
    private TimelineActivity _lastIndicator;

    internal ScreenReading Read(ScreenCalibration? forward, ScreenCalibration? reverse,
        TransportHint? hint, TimeSpan now)
    {
        if (forward is null && reverse is null)
        {
            return Unavailable("Calibrate the timeline Play controls");
        }

        if (now < _nextCapture)
        {
            return _last;
        }

        _nextCapture = now + TimeSpan.FromMilliseconds(24);
        if (_capture.ForegroundResolve() is not { } target)
        {
            return Unavailable("Resolve is outside the foreground");
        }

        if (_lastWindow != target.Handle)
        {
            _lastWindow = target.Handle;
            _debounce.Reset();
            _lastIndicator = TimelineActivity.Unavailable;
        }

        var forwardState = ReadIndicator(target, forward);
        var reverseState = reverse is null ? (TimelineActivity?)null : ReadIndicator(target, reverse);
        var indicator = HybridTransport.CombineIndicators(forwardState, reverseState);
        // A reverse-only calibration can confirm playback but cannot rule out forward playback.
        if (indicator != _lastIndicator)
        {
            _lastIndicator = indicator;
            _indicatorChangedAt = now;
        }

        var shortcut = hint is not null && hint.Window == target.Handle &&
            hint.At <= _indicatorChangedAt && _indicatorChangedAt - hint.At <= TimeSpan.FromMilliseconds(225) &&
            HybridTransport.Supports(hint.Key, indicator);
        var activity = _debounce.Observe(indicator, now, shortcut);
        return _last = new ScreenReading(activity, forwardState, reverseState, _debounce.ShortcutConfirmed,
            Fits(target, forward) && Fits(target, reverse),
            activity == TimelineActivity.Unavailable ? "Play controls unmatched or layout changed" : "Timeline controls matched");
    }

    private ScreenReading Unavailable(string status)
    {
        _debounce.Reset();
        _lastWindow = 0;
        return _last = new(TimelineActivity.Unavailable, TimelineActivity.Unavailable, null, false, false, status);
    }

    private static bool Fits(ScreenCapture.Target target, ScreenCalibration? sample) =>
        sample is not null && target.Dpi == sample.Dpi && target.Width == sample.Width && target.Height == sample.Height;

    private static TimelineActivity ReadIndicator(ScreenCapture.Target target, ScreenCalibration? sample) =>
        sample is not null && Fits(target, sample) && ScreenCapture.Capture(target, sample.X, sample.Y) is { } patch
            ? ScreenIndicator.Classify(patch, sample.Stopped, sample.Playing)
            : TimelineActivity.Unavailable;

    internal void Reset()
    {
        _nextCapture = TimeSpan.Zero;
        Unavailable("Waiting for screen sample");
    }
}
