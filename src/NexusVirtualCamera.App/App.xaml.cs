using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace NexusVirtualCamera.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogFatalError("DispatcherUnhandledException", e.Exception);
        MessageBox.Show(
            $"Nexus Virtual Camera encountered an error:\n\n{e.Exception.Message}\n\nDetails saved to %LocalAppData%\\NexusVirtualCamera\\crash.log",
            "Nexus Virtual Camera",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogFatalError("AppDomain.UnhandledException", ex);
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogFatalError("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void LogFatalError(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NexusVirtualCamera");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {source}: {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Ignore secondary logging failures
        }
    }
}
