using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EzLiteCam;

public enum CaptureMode { FullScreen, Region, AudioOnly }

public enum VideoEncoder { Auto, Cpu, Nvidia, Intel, Amd }

public sealed class AppSettings
{
    public CaptureMode Mode { get; set; } = CaptureMode.FullScreen;
    public int MonitorIndex { get; set; } = 0;          // -1 = все мониторы
    public int RegionX { get; set; } = 100;
    public int RegionY { get; set; } = 100;
    public int RegionW { get; set; } = 1280;
    public int RegionH { get; set; } = 720;

    public string OutputFolder { get; set; } = DefaultFolder();

    // Видео
    public int Fps { get; set; } = 30;
    public int OutputHeight { get; set; } = 0;          // 0 = исходное разрешение
    public int QualityPreset { get; set; } = 2;         // 0..3 (Низкое..Максимальное), 4 = своё
    public double VideoBitrateMbps { get; set; } = 8;
    public VideoEncoder Encoder { get; set; } = VideoEncoder.Auto;
    public int CpuSpeed { get; set; } = 1;              // 0 = быстрее, 1 = баланс, 2 = меньше файл
    public bool DrawCursor { get; set; } = true;
    public bool ShowClicks { get; set; } = false;

    // Звук
    public bool RecordMic { get; set; } = true;
    public string? MicDeviceId { get; set; }
    public double MicVolume { get; set; } = 7.94;       // множитель; 7,94 (+18 дБ) = «50» на шкале микрофона
    public int MicNoiseSuppression { get; set; } = 0;   // 0 выкл, 1 слабое, 2 среднее, 3 сильное
    public bool MicAutoGain { get; set; } = false;
    public bool RecordSystem { get; set; } = true;
    public string? SystemDeviceId { get; set; }
    public double SystemVolume { get; set; } = 1.0;     // 0..4 (до 400 %)
    // С 2.4.0 обе опции по умолчанию выключены: из-за них музыка в записи была еле слышна.
    // Новые имена в файле настроек, чтобы старое «включено» не перенеслось.
    [JsonPropertyName("FollowWindowsVolume2")]
    public bool FollowWindowsVolume { get; set; } = false;  // звук ПК в записи как в колонках
    [JsonPropertyName("DuckSystemAudio2")]
    public bool DuckSystemAudio { get; set; } = false;      // приглушать звук ПК, когда говорят в микрофон
    public int AudioBitrateKbps { get; set; } = 192;    // AAC в MP4
    public int Mp3BitrateKbps { get; set; } = 192;      // MP3 в режиме «Только звук»

    // Горячие клавиши
    public string HotkeyStart { get; set; } = "F9";
    public string HotkeyStop { get; set; } = "F9";
    public string HotkeyPause { get; set; } = "F10";

    // Общие
    // С 2.6.0 по умолчанию выключено (новое имя в файле настроек): окно программы видно на скриншотах и в видео
    [JsonPropertyName("HideAppFromCapture2")]
    public bool HideAppFromCapture { get; set; } = false;
    public bool HideOnRecord { get; set; } = true;       // прятать окно программы, как только началась запись
    public bool ShowRecordingFrame { get; set; } = true;
    public bool CountdownEnabled { get; set; } = true;
    public int PlannedMinutes { get; set; } = 10;
    public bool OpenFolderAfter { get; set; } = false;

    public static string DefaultFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(videos, "EZLITECAM");
    }

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EZLITECAM", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch { /* повреждённый файл — берём настройки по умолчанию */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
