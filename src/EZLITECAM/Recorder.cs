using System.Diagnostics;
using System.IO;
using System.Text;

namespace EzLiteCam;

public abstract class RecorderBase
{
    protected readonly AppSettings S;
    protected readonly string TempDir;
    protected readonly Stopwatch Clock = new();
    protected AudioCapture? Mic;
    protected AudioCapture? Sys;

    public string OutputPath { get; }
    public bool IsPaused { get; protected set; }
    public List<string> Warnings { get; } = new();
    public TimeSpan Elapsed => Clock.Elapsed;
    public float MicLevel => Mic?.Level ?? 0;
    public float SysLevel => Sys?.Level ?? 0;
    public bool HasMic => Mic != null;
    public bool HasSys => Sys != null;

    /// <summary>Громкость микрофона и звука компьютера прямо во время записи.</summary>
    public void SetGains(double mic, double sys)
    {
        var m = Mic; var s = Sys;
        if (m != null) m.Gain = mic;
        if (s != null) s.Gain = sys;
    }

    /// <summary>Вызывается (из любого потока), если запись прервалась сама.</summary>
    public event Action<string>? Failed;

    protected RecorderBase(AppSettings s, string outputPath)
    {
        S = s;
        OutputPath = outputPath;
        TempDir = Path.Combine(Path.GetDirectoryName(outputPath)!, ".ezlitecam_tmp_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(TempDir);
        try { new DirectoryInfo(TempDir).Attributes |= FileAttributes.Hidden; } catch { }
    }

    protected void RaiseFailed(string msg) => Failed?.Invoke(msg);

    protected void StartAudio(string prefix)
    {
        Mic = null; Sys = null;
        if (S.RecordMic)
        {
            try
            {
                Mic = AudioCapture.CreateMicrophone(S.MicDeviceId, Path.Combine(TempDir, prefix + "_mic.raw"), S.MicVolume);
                Mic.ExtraFilter = FFmpeg.MicFilter(S.MicNoiseSuppression, S.MicAutoGain);
                Mic.MarkMic();
                Mic.Start();
            }
            catch (Exception ex)
            {
                Mic?.Dispose(); Mic = null;
                AddWarning("Микрофон не удалось включить: " + ex.Message);
            }
        }
        if (S.RecordSystem)
        {
            try
            {
                Sys = AudioCapture.CreateLoopback(S.SystemDeviceId, Path.Combine(TempDir, prefix + "_sys.raw"), S.SystemVolume);
                if (S.FollowWindowsVolume) Sys.EnableFollowSystemVolume(S.SystemDeviceId);
                Sys.Start();
            }
            catch (Exception ex)
            {
                Sys?.Dispose(); Sys = null;
                AddWarning("Звук компьютера не удалось записать: " + ex.Message);
            }
        }
    }

    protected List<RawAudioTrack> StopAudio()
    {
        var list = new List<RawAudioTrack>();
        foreach (var c in new[] { Mic, Sys })
        {
            if (c == null) continue;
            var t = c.Stop();
            c.Dispose();
            if (t.HasData) list.Add(t);
        }
        return list;
    }

    private void AddWarning(string w)
    {
        if (!Warnings.Contains(w)) Warnings.Add(w);
    }

    public long TempBytes
    {
        get
        {
            try { return new DirectoryInfo(TempDir).EnumerateFiles().Sum(f => f.Length); }
            catch { return 0; }
        }
    }

    public abstract Task StartAsync();
    public abstract Task PauseAsync();
    public abstract Task ResumeAsync();
    public abstract Task<string> StopAsync(IProgress<string> progress);
    public abstract Task AbortAsync();

    protected void CleanupTemp()
    {
        try { Directory.Delete(TempDir, true); } catch { }
    }

    protected static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }
}

/// <summary>Запись экрана: каждая пауза закрывает фрагмент, в конце фрагменты склеиваются в MP4.</summary>
public sealed class VideoRecorder : RecorderBase
{
    private sealed class Segment
    {
        public required string Video;
        public FfmpegProcess? Proc;
        public DateTime? VideoStartUtc;
        public List<RawAudioTrack> Tracks = new();
    }

    private readonly PixelRect _rect;
    private readonly long _bitrate;
    private VideoEncoder _encoder;
    private readonly List<Segment> _segments = new();
    private Segment? _current;
    private bool _stopping;

    public VideoEncoder Encoder => _encoder;

    public VideoRecorder(AppSettings s, PixelRect rect, VideoEncoder encoder, long bitrate, string outputPath)
        : base(s, outputPath)
    {
        _rect = rect.MakeEven();
        _encoder = encoder;
        _bitrate = bitrate;
    }

    public override async Task StartAsync()
    {
        try
        {
            await StartSegmentAsync();
        }
        catch when (_encoder != VideoEncoder.Cpu)
        {
            // Аппаратный кодек не запустился — переходим на процессор.
            Warnings.Add($"Кодек {FFmpeg.EncoderName(_encoder)} не запустился, используется процессор (x264).");
            Log.Write("Переход на x264");
            _encoder = VideoEncoder.Cpu;
            await StartSegmentAsync();
        }
        Clock.Start();
    }

    private async Task StartSegmentAsync()
    {
        int n = _segments.Count + 1;
        var seg = new Segment { Video = Path.Combine(TempDir, $"seg{n:D3}.mkv") };
        var args = FFmpeg.CaptureArgs(_rect, S, _encoder, _bitrate, seg.Video);
        seg.Proc = new FfmpegProcess(args);
        seg.Proc.Start();
        StartAudio($"seg{n:D3}");

        var startedUtc = DateTime.UtcNow;
        var ready = seg.Proc.Ready;
        var done = await Task.WhenAny(ready, Task.Delay(20000));
        bool ok = done == ready && ready.Result && !seg.Proc.HasExited;
        if (!ok && done != ready && !seg.Proc.HasExited)
        {
            // прогресс не распознан, но процесс жив и файл растёт — считаем, что запись идёт
            try { ok = File.Exists(seg.Video) && new FileInfo(seg.Video).Length > 0; } catch { }
        }
        if (!ok)
        {
            var log = seg.Proc.LogTail;
            Log.Write("Не удалось начать фрагмент: " + log);
            seg.Proc.Dispose();
            StopAudio();
            TryDelete(seg.Video);
            throw new InvalidOperationException("Не удалось начать захват экрана (" + FFmpeg.EncoderName(_encoder) + ").\n\n" + ShortLog(log));
        }
        double? t = seg.Proc.FirstFrameTime.IsCompleted ? seg.Proc.FirstFrameTime.Result : null;
        if (t == null || t < 1e9) // нет метки времени — берём момент запуска
            t = (startedUtc - DateTime.UnixEpoch).TotalSeconds + 0.3;
        Log.Write($"Фрагмент {n} начат, кодировщик {_encoder}, первый кадр {t:F3}");
        seg.VideoStartUtc = DateTime.UnixEpoch.AddTicks((long)(t.Value * TimeSpan.TicksPerSecond));
        _current = seg;
        _segments.Add(seg);

        var proc = seg.Proc;
        _ = proc.WaitForExitAsync().ContinueWith(_ =>
        {
            if (!_stopping && _current == seg && !IsPaused)
            {
                Log.Write("Захват неожиданно остановился: " + proc.LogTail);
                RaiseFailed("Захват экрана неожиданно остановился.\n\n" + ShortLog(proc.LogTail));
            }
        });
    }

    private async Task StopSegmentAsync()
    {
        var seg = _current;
        if (seg == null) return;
        _current = null;
        if (seg.Proc != null)
        {
            await seg.Proc.StopAsync();
            seg.Proc.Dispose();
            seg.Proc = null;
        }
        seg.Tracks = StopAudio();
    }

    public override async Task PauseAsync()
    {
        if (IsPaused) return;
        IsPaused = true;
        Clock.Stop();
        await StopSegmentAsync();
    }

    public override async Task ResumeAsync()
    {
        if (!IsPaused) return;
        await StartSegmentAsync();
        IsPaused = false;
        Clock.Start();
    }

    public override async Task<string> StopAsync(IProgress<string> progress)
    {
        _stopping = true;
        Clock.Stop();
        progress.Report("Завершение записи…");
        await StopSegmentAsync();

        var parts = new List<string>();
        int i = 0;
        foreach (var seg in _segments)
        {
            i++;
            if (!File.Exists(seg.Video) || new FileInfo(seg.Video).Length == 0) continue;
            progress.Report(_segments.Count > 1 ? $"Сведение звука ({i}/{_segments.Count})…" : "Сведение звука…");
            var muxed = Path.Combine(TempDir, $"mux{i:D3}.mkv");
            Log.Write($"Сведение фрагмента {i}: видео {SafeLen(seg.Video)} байт, дорожек {seg.Tracks.Count}");
            var (code, log) = await FFmpeg.RunAsync(FFmpeg.MuxSegmentArgs(seg.Video, seg.VideoStartUtc, seg.Tracks, S.AudioBitrateKbps, muxed, S.DuckSystemAudio, S.EchoCancel));
            if (code != 0 || !File.Exists(muxed))
            {
                // Звук не свёлся — сохраняем хотя бы видео.
                Warnings.Add("Не удалось добавить звук к фрагменту: " + ShortLog(log));
                parts.Add(seg.Video);
            }
            else parts.Add(muxed);
        }
        if (parts.Count == 0)
            throw new InvalidOperationException("Видео не было записано.");

        progress.Report("Сохранение MP4…");
        var list = Path.Combine(TempDir, "list.txt");
        await File.WriteAllLinesAsync(list, parts.Select(FFmpeg.ConcatListLine), new UTF8Encoding(false));
        var outPath = UniquePath(OutputPath);
        var (c2, log2) = await FFmpeg.RunAsync(FFmpeg.ConcatArgs(list, outPath));
        if (c2 != 0 || !File.Exists(outPath))
            throw new InvalidOperationException("Не удалось сохранить MP4. Временные файлы оставлены в папке:\n" + TempDir + "\n\n" + ShortLog(log2));

        CleanupTemp();
        return outPath;
    }

    public override async Task AbortAsync()
    {
        _stopping = true;
        Clock.Stop();
        await StopSegmentAsync();
        CleanupTemp();
    }

    private static void TryDelete(string p) { try { File.Delete(p); } catch { } }
    private static long SafeLen(string p) { try { return new FileInfo(p).Length; } catch { return -1; } }

    internal static string ShortLog(string log)
    {
        var lines = log.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0 && !l.StartsWith("  ") && !l.StartsWith("frame=")).TakeLast(8);
        return string.Join("\n", lines);
    }
}

/// <summary>Запись только звука в MP3.</summary>
public sealed class AudioRecorder : RecorderBase
{
    public AudioRecorder(AppSettings s, string outputPath) : base(s, outputPath) { }

    public override Task StartAsync()
    {
        StartAudio("audio");
        if (Mic == null && Sys == null)
        {
            CleanupTemp();
            throw new InvalidOperationException(Warnings.Count > 0
                ? string.Join("\n", Warnings)
                : "Не выбран ни один источник звука. Включите микрофон и/или звук компьютера.");
        }
        Clock.Start();
        return Task.CompletedTask;
    }

    public override Task PauseAsync()
    {
        IsPaused = true;
        Clock.Stop();
        if (Mic != null) Mic.Paused = true;
        if (Sys != null) Sys.Paused = true;
        return Task.CompletedTask;
    }

    public override Task ResumeAsync()
    {
        if (Mic != null) Mic.Paused = false;
        if (Sys != null) Sys.Paused = false;
        IsPaused = false;
        Clock.Start();
        return Task.CompletedTask;
    }

    public override async Task<string> StopAsync(IProgress<string> progress)
    {
        Clock.Stop();
        progress.Report("Завершение записи…");
        var tracks = StopAudio();
        if (tracks.Count == 0) { CleanupTemp(); throw new InvalidOperationException("Звук не был записан (тишина или устройство недоступно)."); }
        progress.Report("Сохранение MP3…");
        var outPath = UniquePath(OutputPath);
        var (code, log) = await FFmpeg.RunAsync(FFmpeg.Mp3Args(tracks, S.Mp3BitrateKbps, outPath, S.DuckSystemAudio, S.EchoCancel));
        if (code != 0 || !File.Exists(outPath))
            throw new InvalidOperationException("Не удалось сохранить MP3. Временные файлы оставлены в папке:\n" + TempDir + "\n\n" + VideoRecorder.ShortLog(log));
        CleanupTemp();
        return outPath;
    }

    public override Task AbortAsync()
    {
        Clock.Stop();
        StopAudio();
        CleanupTemp();
        return Task.CompletedTask;
    }
}
