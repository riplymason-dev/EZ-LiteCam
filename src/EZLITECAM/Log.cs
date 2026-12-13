using System.IO;
using System.Text;

namespace EzLiteCam;

/// <summary>Журнал работы: %LOCALAPPDATA%\EZLITECAM\logs\ezlitecam_ГГГГММДД.log</summary>
public static class Log
{
    private static readonly object Lock = new();

    public static string Folder
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EZLITECAM", "logs");
            try { Directory.CreateDirectory(d); } catch { }
            return d;
        }
    }

    public static string FilePath => Path.Combine(Folder, $"ezlitecam_{DateTime.Now:yyyyMMdd}.log");

    public static void Write(string msg)
    {
        try
        {
            lock (Lock)
                File.AppendAllText(FilePath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>Последние строки журнала (для отчёта об ошибке).</summary>
    public static string Tail(int lines = 150)
    {
        try
        {
            lock (Lock)
            {
                if (!File.Exists(FilePath)) return "";
                return string.Join(Environment.NewLine, File.ReadAllLines(FilePath, Encoding.UTF8).TakeLast(lines));
            }
        }
        catch { return ""; }
    }
}
