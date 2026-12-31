using Microsoft.UI.Xaml;
using ProjectReleaseGuard;

namespace TempMonitor;

public partial class App : Application
{
    private Window? _mainWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // ModuleInitializer already verified network UTC before Main(); re-check here before creating any window.
        if (ReleaseStartupGate.IsSessionExpired)
        {
            Environment.Exit(0);
            return;
        }

        _mainWindow = new MainWindow();
        var window = _mainWindow;
        var dispatcher = window.DispatcherQueue;

        ReleaseStartupGate.RegisterUiGracefulExitHandler(() =>
        {
            try
            {
                using var done = new ManualResetEventSlim(false);
                if (dispatcher.TryEnqueue(() =>
                {
                    try { window.Close(); } catch { }
                    try { Current?.Exit(); } catch { }
                    done.Set();
                }))
                {
                    done.Wait(TimeSpan.FromSeconds(5));
                }
            }
            catch
            {
                // Fall through to silent Environment.Exit(0) in ReleaseStartupGate
            }
        });

        _mainWindow.Activate();
    }
}
