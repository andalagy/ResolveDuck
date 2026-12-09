using System.Windows;
using ResolveDuck.App.Platform;
using ResolveDuck.App.Resolve;

namespace ResolveDuck.App;

public partial class App : Application
{
    private Mutex? _instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--probe-resolve-accessibility", var handle] && long.TryParse(handle, out var windowHandle))
        {
            var result = await Task.Run(() => AccessibilityProbe.Inspect((nint)windowHandle)).ConfigureAwait(false);
            Console.WriteLine(result);
            await Dispatcher.InvokeAsync(() => Shutdown());
            return;
        }

        var trayOnly = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        try
        {
            var files = new LocalFiles();
            var mutex = new Mutex(true, $@"Local\ResolveDuck-{files.UserKey}", out var firstInstance);
            if (!firstInstance)
            {
                mutex.Dispose();
                if (!trayOnly)
                {
                    MessageBox.Show("ResolveDuck is already running. Open it from the Windows system tray.",
                        "ResolveDuck", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                Shutdown();
                return;
            }

            _instance = mutex;
            var window = new MainWindow(files);
            MainWindow = window;
            window.Start(trayOnly);
        }
        catch (Exception error)
        {
            MessageBox.Show($"ResolveDuck could not start.\n\n{error.Message}", "ResolveDuck",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
