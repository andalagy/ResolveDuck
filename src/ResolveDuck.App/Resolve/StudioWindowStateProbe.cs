using System.Runtime.InteropServices;

namespace ResolveDuck.App.Resolve;

internal sealed class StudioWindowStateProbe
{
    private TimeSpan _nextLookup;
    private nint _window;
    private uint _processId;

    internal StudioWindowSnapshot Read()
    {
        var now = Clock.Now;
        if (now >= _nextLookup)
        {
            _nextLookup = now + TimeSpan.FromMilliseconds(500);
            _window = 0;
            _processId = 0;
            try
            {
                using var process = StudioScript.FindResolve();
                if (process is not null)
                {
                    _window = process.MainWindowHandle;
                    _processId = (uint)process.Id;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Resolve can exit between discovery and querying its main window.
            }
        }

        if (_window == 0 || GetWindowThreadProcessId(_window, out var processId) == 0 ||
            processId != _processId || !IsWindowVisible(_window) || IsIconic(_window))
        {
            return default;
        }

        return new StudioWindowSnapshot(_window, IsZoomed(_window) ? StudioWindowMode.Maximized : StudioWindowMode.Windowed);
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint window);
}
