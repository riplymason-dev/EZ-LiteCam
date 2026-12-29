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
