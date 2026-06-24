using System.Windows;
using System.Windows.Threading;

namespace WindowDock;

public partial class App : Application
{
    private static readonly string _logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WindowDock.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log($"UNHANDLED: {args.Exception.GetType().Name}: {args.Exception.Message}\n{args.Exception.StackTrace}");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            Log($"FATAL: {ex?.GetType().Name}: {ex?.Message}\n{ex?.StackTrace}");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log($"TASK: {args.Exception.GetType().Name}: {args.Exception.Message}");
            args.SetObserved();
        };
    }

    internal static void Log(string msg)
    {
        try
        {
            System.IO.File.AppendAllText(_logPath,
                $"{DateTime.Now:HH:mm:ss.fff} [APP] {msg}\n");
        }
        catch { }
    }
}
