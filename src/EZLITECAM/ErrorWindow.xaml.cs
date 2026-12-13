using System.Diagnostics;
using System.Windows;

namespace EzLiteCam;

public partial class ErrorWindow : Window
{
    private readonly string _message;

    public ErrorWindow(string message, string? header = null)
    {
        InitializeComponent();
        _message = message;
        Body.Text = message;
        if (header != null) Header.Text = header;
        Log.Write("ОШИБКА: " + message);
    }

    public static void Show(Window? owner, string message, string? header = null)
    {
        var w = new ErrorWindow(message, header);
        if (owner != null && owner.IsVisible) w.Owner = owner;
        w.ShowDialog();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var report = $"EZ Lite Cam {App.VersionText}\r\nWindows {Environment.OSVersion.Version}\r\n\r\n{_message}\r\n\r\n--- журнал ---\r\n{Log.Tail()}";
        try { Clipboard.SetText(report); Copied.Visibility = Visibility.Visible; } catch { }
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); }
        catch { try { Process.Start("explorer.exe", "\"" + Log.Folder + "\""); } catch { } }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
