using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using StorageSense.Core;

namespace StorageSense.App;

public partial class App : Application
{
    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, @"Local\StorageSense.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show(
                "StorageSense is already running. Look for it in the taskbar.",
                "StorageSense",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var state = AppState.Current;
        try
        {
            state.Initialize();
        }
        catch (Exception ex)
        {
            WriteCrash("startup", ex);
            MessageBox.Show(
                "StorageSense could not start.\n\n" + ex.Message +
                "\n\nDetails were written to:\n" + AppPaths.CrashDirectory,
                "StorageSense",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var createMode = !state.HasPassword;
        var lockWindow = new LockWindow(createMode);
        var unlocked = lockWindow.ShowDialog() == true;
        if (!unlocked)
        {
            Shutdown();
            return;
        }

        state.StartRecoveryIfEnabled();

        var window = new MainWindow();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        _ = state.StartAsync();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrash("dispatcher", e.Exception);
        e.Handled = true;
        MessageBox.Show(
            "Something went wrong in the interface. StorageSense is still running.\n\n" +
            e.Exception.Message + "\n\nDetails: " + AppPaths.CrashDirectory,
            "StorageSense",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex) WriteCrash("domain", ex);
    }

    private static void WriteCrash(string source, Exception ex)
    {
        try
        {
            AppPaths.EnsureCreated();
            var file = Path.Combine(
                AppPaths.CrashDirectory,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{source}.txt");
            File.WriteAllText(file,
                $"{DateTime.Now:O}\n{source}\n\n{ex}\n");
            AppLogger.Instance.Error("Unhandled exception", ex.Message);
        }
        catch
        {
            // Crash logging must never mask the original failure.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { AppState.Current.Dispose(); } catch { }
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }
}
