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
    private readonly Dictionary<nint, (uint Pid, bool IsResolve, TimeSpan At)> _processes = [];

    internal readonly record struct Target(nint Handle, int X, int Y, int Width, int Height, uint Dpi);
    internal readonly record struct Location(int X, int Y, int Width, int Height, uint Dpi);

    internal Target? ForegroundResolve() => Describe(GetForegroundWindow());

    internal Target? VisibleResolve(ScreenCalibration calibration, TimeSpan now)
    {
        if (ForegroundResolve() is { } foreground && FitsLayout(foreground, calibration))
        {
            _mainWindow = foreground.Handle;
            return foreground;
        }

        if (now >= _nextWindowSearch)
        {
            _nextWindowSearch = now + TimeSpan.FromMilliseconds(350);
            using var resolve = StudioScript.FindResolve();
            if (resolve?.MainWindowHandle is { } main && main != 0 && Describe(main) is not null)
            {
                _mainWindow = main;
            }
        }

        return Describe(_mainWindow);
    }

    internal static bool FitsLayout(Target target, ScreenCalibration calibration) =>
        target.Width == calibration.Width && target.Height == calibration.Height && target.Dpi == calibration.Dpi;

    private nint _mainWindow;
    private TimeSpan _nextWindowSearch;

    private Target? Describe(nint window)
    {
        if (window == 0 || !IsWindowVisible(window) || IsIconic(window) ||
            GetWindowThreadProcessId(window, out var pid) == 0 || pid == 0)
        {
            return null;
        }

        var now = Clock.Now;
        if (!_processes.TryGetValue(window, out var check) || check.Pid != pid ||
            now - check.At > TimeSpan.FromSeconds(1))
        {
            var isResolve = false;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                isResolve = process.ProcessName.Equals("Resolve", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The window can close while its process is being identified.
            }

            if (_processes.Count >= 12)
            {
                _processes.Clear();
            }

            check = (pid, isResolve, now);
            _processes[window] = check;
        }

        var position = new Point();
        if (!check.IsResolve || !GetClientRect(window, out var client) || !ClientToScreen(window, ref position))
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
        if (!Fits(target, x, y))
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

        if (!Visible(target, target.X + x, target.Y + y))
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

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
internal sealed record ScreenReading(TimelineActivity Activity, IndicatorMatch Forward,
    IndicatorMatch? Reverse, bool ShortcutConfirmed, bool DualCalibration, string Status)
{
    internal static ScreenReading Unknown(string reason) =>
        new(TimelineActivity.Unavailable, default, null, false, false, reason);
}

internal sealed class ScreenPlayback
{
    private readonly ScreenCapture _capture = new();
    private readonly IndicatorDebouncer _debounce = new();
    private nint _lastWindow;
    private TimeSpan _indicatorChangedAt;
    private TimelineActivity _lastIndicator;
    private bool _knownForwardPlayback;

    internal ScreenReading Read(ScreenCalibration? forward, ScreenCalibration? reverse,
        TransportHint? hint, TimeSpan now)
    {
        if (forward is null && reverse is null)
        {
            return Unavailable("No saved screen calibration");
        }

        if (_capture.VisibleResolve((forward ?? reverse)!, now) is not { } target)
        {
            return Unavailable("Calibrated Resolve window is hidden, minimized, or unavailable");
        }

        var forwardFits = forward is not null && ScreenCapture.FitsLayout(target, forward);
        var reverseFits = reverse is not null && ScreenCapture.FitsLayout(target, reverse);
        if (!forwardFits && !reverseFits)
        {
            return Unavailable($"Window layout/DPI changed ({target.Width}×{target.Height}, {target.Dpi} DPI) · recalibrate");
        }

        if (_lastWindow != target.Handle)
        {
            Reset();
            _lastWindow = target.Handle;
        }

        var forwardPatch = forwardFits ? ScreenCapture.Capture(target, forward!.X, forward.Y) : null;
        var reversePatch = reverseFits ? ScreenCapture.Capture(target, reverse!.X, reverse.Y) : null;
        var forwardMatch = forwardPatch is not null ? ScreenIndicator.Measure(forwardPatch, forward!.Stopped, forward.Playing) : default;
        var reverseMatch = reverse is null ? (IndicatorMatch?)null : reversePatch is not null
            ? ScreenIndicator.Measure(reversePatch, reverse.Stopped, reverse.Playing)
            : default(IndicatorMatch);
        var indicator = HybridTransport.CombineIndicators(forwardMatch.Activity, reverseMatch?.Activity);
        if (hint is { Key: TransportKey.J } && !reverseFits)
        {
            _knownForwardPlayback = false;
        }

        // A single inactive button does not rule out playback in the other direction.
        // After confirmed forward playback, its falling edge can establish a stop.
        if (indicator == TimelineActivity.Stopped && !reverseFits && !_knownForwardPlayback)
        {
            indicator = TimelineActivity.Unavailable;
        }

        if (indicator != _lastIndicator)
        {
            _lastIndicator = indicator;
            _indicatorChangedAt = now;
        }

        var shortcut = hint is not null && hint.Window == target.Handle &&
            hint.At <= _indicatorChangedAt && _indicatorChangedAt - hint.At <= TimeSpan.FromMilliseconds(225) &&
            HybridTransport.Supports(hint.Key, indicator);
        var activity = _debounce.Observe(indicator, now, shortcut);
        if (activity == TimelineActivity.Playing && forwardMatch.Activity == TimelineActivity.Playing)
        {
            _knownForwardPlayback = true;
        }
        else if (activity == TimelineActivity.Unavailable && forwardMatch.Activity == TimelineActivity.Unavailable)
        {
            _knownForwardPlayback = false;
        }

        var status = indicator != TimelineActivity.Unavailable ? "Calibrated state matched" :
            forwardPatch is null && reversePatch is null ? "Controls covered or off-screen" :
            !reverseFits && forwardMatch.Activity == TimelineActivity.Stopped ? "Forward idle · reverse not calibrated" :
            "Visible patch does not match calibration";
        return new ScreenReading(activity, forwardMatch, reverseMatch, _debounce.ShortcutConfirmed,
            forwardFits && reverseFits, status);
    }

    private ScreenReading Unavailable(string status)
    {
        Reset();
        return ScreenReading.Unknown(status);
    }

    internal void Reset()
    {
        _debounce.Reset();
        _lastWindow = 0;
        _lastIndicator = TimelineActivity.Unavailable;
        _knownForwardPlayback = false;
    }
}
