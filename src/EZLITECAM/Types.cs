using System.IO;

namespace EzLiteCam;

/// <summary>Прямоугольник в физических пикселях экрана (виртуальный рабочий стол).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>Чётные размеры (нужно для кодека H.264 / yuv420p).</summary>
    public PixelRect MakeEven() => new(X, Y, Width - (Width % 2), Height - (Height % 2));

    public override string ToString() => $"{Width}×{Height}";
}

public sealed class MonitorInfo
{
    public required PixelRect Bounds { get; init; }
    public required bool IsPrimary { get; init; }
    public required string DeviceName { get; init; }
    public int Index { get; init; }

    public string DisplayName =>
        $"Монитор {Index + 1}{(IsPrimary ? " (основной)" : "")} — {Bounds.Width}×{Bounds.Height}";
}

/// <summary>Описание записанного сырого аудиофайла (для передачи в FFmpeg).</summary>
public sealed record RawAudioTrack(string Path, string FfmpegFormat, int SampleRate, int Channels, DateTime StartUtc, double Volume, string? ExtraFilter = null, bool IsMic = false, IReadOnlyList<GainPoint>? Gains = null)
{
    public bool HasData => File.Exists(Path) && new FileInfo(Path).Length > 0;
}


/// <summary>С этого места дорожки (секунды от начала файла) действует громкость Gain.</summary>
public readonly record struct GainPoint(double Time, double Gain);

/// <summary>
/// Понятная шкала громкости 0–100, шаг в децибелах (каждое деление слышно одинаково).
/// Звук компьютера: 0 — тишина, 50 — как есть, 100 — +18 дБ.
/// Микрофон: встроенные микрофоны тихие, поэтому 50 — уже +18 дБ (бывший максимум), 100 — +36 дБ.
/// </summary>
public static class VolScale
{
    public const double DbPerStep = 0.36;   // (100 − 50) × 0,36 = 18 дБ
    public const double MicOffsetDb = 18;
    public const double MaxGain = 64;

    public static double ToGain(double pos, double offsetDb = 0) =>
        pos <= 0.5 ? 0 : Math.Pow(10, ((Math.Clamp(pos, 0, 100) - 50) * DbPerStep + offsetDb) / 20);

    public static double ToPos(double gain, double offsetDb = 0) =>
        gain <= 0.0001 ? 0 : Math.Clamp(Math.Round(50 + (20 * Math.Log10(gain) - offsetDb) / DbPerStep), 1, 100);

    public static double MicGain(double pos) => ToGain(pos, MicOffsetDb);
    public static double MicPos(double gain) => ToPos(gain, MicOffsetDb);
}
