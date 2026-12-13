using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace EzLiteCam;

public partial class App : Application
{
    private Mutex? _single;

    public static string VersionText
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        Log.Write($"===== EZ Lite Cam {VersionText} запущен, Windows {Environment.OSVersion.Version} =====");

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnStartup(e);
            _ = SelfTest.RunAsync(e.Args[1]).ContinueWith(t => Dispatcher.Invoke(() => Shutdown(t.Result)));
            return;
        }

        _single = new Mutex(true, "EZLITECAM_single_instance", out bool first);
        if (!first)
        {
            MessageBox.Show("EZ Lite Cam уже запущен.", "EZ Lite Cam", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
        new MainWindow().Show();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Write("Необработанная ошибка: " + e.Exception);
        e.Handled = true;
        try { ErrorWindow.Show(MainWindow, "Произошла ошибка:\n" + e.Exception.Message + "\n\n" + e.Exception.GetType().Name); }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _single?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
