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

internal sealed class ScreenPlayback
{
    private readonly ScreenCapture _capture = new();
    private readonly IndicatorDebouncer _debounce = new();
    private TimeSpan _nextCapture;
    private (TimelineActivity Activity, string Status) _last;

    internal (TimelineActivity Activity, string Status) Read(ScreenCalibration? calibration, TimeSpan now)
    {
        if (calibration is null)
        {
            Reset();
            return (TimelineActivity.Unavailable, "Screen calibration needed");
        }

        if (now < _nextCapture)
        {
            return _last;
        }

        _nextCapture = now + TimeSpan.FromMilliseconds(25);
        if (_capture.ForegroundResolve() is not { } target)
        {
            _debounce.Reset();
            return _last = (TimelineActivity.Unavailable, "Bring Resolve to the foreground");
        }

        if (target.Width != calibration.Width || target.Height != calibration.Height || target.Dpi != calibration.Dpi)
        {
            _debounce.Reset();
            return _last = (TimelineActivity.Unavailable, "Resolve layout changed · recalibrate");
        }

        var patch = ScreenCapture.Capture(target, calibration.X, calibration.Y);
        var classified = patch is not null
            ? ScreenIndicator.Classify(patch, calibration.Stopped, calibration.Playing)
            : TimelineActivity.Unavailable;
        var activity = _debounce.Observe(classified, now);
        return _last = (activity, activity == TimelineActivity.Unavailable
            ? "Timeline Play indicator not recognized"
            : "Connected · screen indicator");
    }

    internal void Reset()
    {
        _debounce.Reset();
        _nextCapture = TimeSpan.Zero;
    }
}
