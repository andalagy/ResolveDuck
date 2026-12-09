using System.Runtime.InteropServices;
using System.Windows;
using DrawingIcon = System.Drawing.Icon;

namespace ResolveDuck.App.Platform;

internal sealed class WindowIcons : IDisposable
{
    private DrawingIcon? _small;
    private DrawingIcon? _large;
    private nint _window;

    internal void Apply(nint window)
    {
        var dpi = Dpi(window);
        var small = Load(GetSystemMetricsForDpi(49, dpi), GetSystemMetricsForDpi(50, dpi));
        var large = Load(GetSystemMetricsForDpi(11, dpi), GetSystemMetricsForDpi(12, dpi));
        SendMessageW(window, 0x0080, 0, small.Handle);
        SendMessageW(window, 0x0080, 1, large.Handle);
        _small?.Dispose();
        _large?.Dispose();
        _small = small;
        _large = large;
        _window = window;
    }

    internal static uint Dpi(nint window) => Math.Max(96u, GetDpiForWindow(window));

    internal static DrawingIcon TrayIcon()
    {
        var taskbar = FindWindowW("Shell_TrayWnd", null);
        var dpi = Dpi(taskbar);
        return Load(GetSystemMetricsForDpi(49, dpi), GetSystemMetricsForDpi(50, dpi));
    }

    private static DrawingIcon Load(int width, int height)
    {
        var resource = Application.GetResourceStream(new Uri("/ResolveDuck;component/Assets/ResolveDuck.ico", UriKind.Relative));
        using var stream = resource.Stream;
        using var icon = new DrawingIcon(stream, Math.Max(16, width), Math.Max(16, height));
        return (DrawingIcon)icon.Clone();
    }

    public void Dispose()
    {
        if (_window != 0)
        {
            SendMessageW(_window, 0x0080, 0, 0);
            SendMessageW(_window, 0x0080, 1, 0);
        }

        _small?.Dispose();
        _large?.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int metric, uint dpi);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string? title);
}
