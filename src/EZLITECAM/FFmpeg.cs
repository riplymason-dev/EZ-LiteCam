using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace EzLiteCam;

/// <summary>Работа со встроенным FFmpeg (ffmpeg.exe лежит рядом с программой).</summary>
public static class FFmpeg
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string ExePath
    {
        get
        {
            var p = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(p)) return p;
            p = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            return p;
        }
    }

    public static bool Exists => File.Exists(ExePath);

    public static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>Запускает FFmpeg и ждёт завершения. Возвращает код выхода и хвост лога.</summary>
    public static async Task<(int code, string log)> RunAsync(string args, CancellationToken ct = default)
    {
        using var p = new FfmpegProcess(args);
        p.Start();
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, p.LogTail);
    }

    // ---------- Аппаратные кодеки ----------

    private static Dictionary<VideoEncoder, bool>? _hw;

    public static async Task<Dictionary<VideoEncoder, bool>> DetectEncodersAsync()
    {
        if (_hw != null) return _hw;
        var res = new Dictionary<VideoEncoder, bool> { [VideoEncoder.Cpu] = true };
        foreach (var e in new[] { VideoEncoder.Nvidia, VideoEncoder.Intel, VideoEncoder.Amd })
        {
            try
            {
                var args = $"-hide_banner -loglevel error -f lavfi -i testsrc2=s=1920x1080:r=30:d=2 " +
                           $"{EncoderArgs(e, 8_000_000, 30, 1)} -f null -";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var (code, _) = await RunAsync(args, cts.Token);
                res[e] = code == 0;
                Log.Write($"Проверка кодировщика {e}: {(code == 0 ? "доступен" : "недоступен")}");
            }
            catch { res[e] = false; }
        }
        _hw = res;
        return res;
    }

    public static VideoEncoder ResolveAuto(Dictionary<VideoEncoder, bool>? hw)
    {
        if (hw == null) return VideoEncoder.Cpu;
        // Intel Quick Sync в «Авто» не выбираем: на части драйверов он падает уже во время записи.
        foreach (var e in new[] { VideoEncoder.Nvidia, VideoEncoder.Amd })
            if (hw.TryGetValue(e, out var ok) && ok) return e;
        return VideoEncoder.Cpu;
    }

    public static string EncoderName(VideoEncoder e) => e switch
    {
        VideoEncoder.Nvidia => "NVIDIA NVENC",
        VideoEncoder.Intel => "Intel Quick Sync",
        VideoEncoder.Amd => "AMD AMF",
        VideoEncoder.Cpu => "Процессор (x264)",
        _ => "Авто",
    };

    /// <summary>Параметры видеокодека H.264 с целевым битрейтом (бит/с).</summary>
    public static string EncoderArgs(VideoEncoder e, long bitrate, int fps, int cpuSpeed)
    {
        string b = bitrate.ToString(Inv);
        string max = (bitrate * 3 / 2).ToString(Inv);
        string buf = (bitrate * 2).ToString(Inv);
        int gop = Math.Max(1, fps * 2);
        return e switch
        {
            VideoEncoder.Nvidia => $"-c:v h264_nvenc -preset p4 -rc vbr -b:v {b} -maxrate {max} -bufsize {buf} -g {gop} -pix_fmt yuv420p",
            VideoEncoder.Intel => $"-c:v h264_qsv -preset faster -b:v {b} -maxrate {max} -bufsize {buf} -g {gop} -pix_fmt nv12",
            VideoEncoder.Amd => $"-c:v h264_amf -usage transcoding -quality balanced -rc vbr_peak -b:v {b} -maxrate {max} -bufsize {buf} -g {gop} -pix_fmt yuv420p",
            _ => $"-c:v libx264 -preset {(cpuSpeed switch { 0 => "ultrafast", 2 => "faster", _ => "veryfast" })} " +
                 $"-b:v {b} -maxrate {max} -bufsize {buf} -g {gop} -pix_fmt yuv420p",
        };
    }

    /// <summary>Команда захвата экрана в промежуточный MKV (без звука).</summary>
    public static string CaptureArgs(PixelRect r, AppSettings s, VideoEncoder enc, long bitrate, string outFile)
    {
        var sb = new StringBuilder("-hide_banner -y ");
        sb.Append($"-f gdigrab -framerate {s.Fps} -draw_mouse {(s.DrawCursor ? 1 : 0)} ");
        sb.Append($"-offset_x {r.X} -offset_y {r.Y} -video_size {r.Width}x{r.Height} -i desktop ");
        var vf = ScaleFilter(r, s.OutputHeight);
        if (vf != null) sb.Append($"-vf {vf} ");
        sb.Append(EncoderArgs(enc, bitrate, s.Fps, s.CpuSpeed)).Append(' ');
        sb.Append("-f matroska ").Append(Quote(outFile));
        return sb.ToString();
    }

    public static string? ScaleFilter(PixelRect r, int targetHeight)
    {
        if (targetHeight <= 0 || targetHeight >= r.Height) return null;
        return $"scale=-2:{targetHeight}:flags=lanczos";
    }

    public static (int w, int h) OutputSize(PixelRect r, int targetHeight)
    {
        if (targetHeight <= 0 || targetHeight >= r.Height) return (r.Width, r.Height);
        int w = (int)Math.Round(r.Width * (double)targetHeight / r.Height);
        w -= w % 2;
        return (w, targetHeight);
    }

    private static string ChannelArgs(int ch) => ch switch
    {
        1 => "-ch_layout mono",
        2 => "-ch_layout stereo",
        4 => "-ch_layout quad",
        6 => "-ch_layout 5.1",
        8 => "-ch_layout 7.1",
        _ => $"-ac {ch}",
    };

    private static string RawInput(RawAudioTrack t) =>
        $"-f {t.FfmpegFormat} -ar {t.SampleRate} {ChannelArgs(t.Channels)} -i {Quote(t.Path)} ";

    /// <summary>
    /// Фильтр смешивания дорожек. offsetsSec[i] &gt; 0 — отрезать начало, &lt; 0 — добавить тишину в начало.
    /// </summary>
    private static string MixFilter(IReadOnlyList<RawAudioTrack> tracks, IReadOnlyList<double> offsetsSec, int firstInput, bool pad, bool duck = false, bool aec = false)
    {
        var sb = new StringBuilder();
        int mi = -1, si = -1;
        for (int i = 0; i < tracks.Count; i++) { if (tracks[i].IsMic) mi = i; else si = i; }
        bool echo = aec && mi >= 0 && si >= 0 && tracks.Count == 2;
        double d = 0;
        if (echo)
        {
            // Эхоподавление: адаптивный фильтр (NLMS) учится, как музыка из колонок звучит в микрофоне,
            // и вычитает её. Опорный сигнал — чистый звук компьютера. Задержку «колонки → микрофон»
            // измеряем по самой записи: по меткам времени она известна лишь примерно, а опоздавший
            // опорный сигнал фильтр вычесть не может и сам добавляет эхо.
            double d0 = offsetsSec[si] - offsetsSec[mi];
            var est = EchoAlign.Estimate(tracks[mi], tracks[si], d0);
            if (est is { Found: true })
            {
                // 10 мс запаса до прихода эха, дальше фильтр покрывает ~160 мс отражений комнаты
                d = d0 - est.Delay + 0.01;
                Log.Write($"Эхоподавление: эхо найдено, задержка {est.Delay * 1000:F1} мс, уверенность {est.Confidence:F1}");
            }
            else
            {
                echo = false;
                Log.Write(est == null
                    ? "Эхоподавление: задержку измерить не удалось — микрофон без изменений"
                    : $"Эхоподавление: эха колонок в микрофоне не найдено (уверенность {est.Confidence:F1}) — микрофон без изменений");
            }
        }
        if (echo)
        {
            sb.Append($"[{firstInput + si}:a]asplit=2[sys_in][sys_ref0];");
            sb.Append("[sys_ref0]aresample=24000,aformat=sample_fmts=fltp:sample_rates=24000:channel_layouts=mono");
            sb.Append(Shift(d)).Append(",apad[sys_ref];");
            sb.Append($"[{firstInput + mi}:a]aresample=24000,aformat=sample_fmts=fltp:sample_rates=24000:channel_layouts=mono[mic_d];");
            sb.Append("[sys_ref][mic_d]anlms=order=4096:mu=0.2:eps=1:out_mode=o[mic_in];"); // out_mode=o — сигнал микрофона за вычетом эха
        }
        for (int i = 0; i < tracks.Count; i++)
        {
            string src = !echo ? $"[{firstInput + i}:a]" : i == mi ? "[mic_in]" : "[sys_in]";
            sb.Append(src).Append("aresample=48000,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo");
            // громкость и обработка — до сдвига, чтобы время изменений громкости совпадало со временем в файле.
            // Громкость — первой: шумоподавление и шумовой порог работают уже с нормальным уровнем голоса
            // (иначе тихий микрофон «съедался» вместе с шумом и голос становился рваным).
            sb.Append(GainFilter(tracks[i], i));
            if (!string.IsNullOrEmpty(tracks[i].ExtraFilter))
                sb.Append(',').Append(tracks[i].ExtraFilter);
            sb.Append(Dynamics(tracks[i]));
            sb.Append(Shift(offsetsSec[i]));
            sb.Append($"[a{i}];");
        }
        int micIdx = -1;
        for (int i = 0; i < tracks.Count; i++) if (tracks[i].IsMic) { micIdx = i; break; }
        if (duck && tracks.Count == 2 && micIdx >= 0)
        {
            // голос управляет громкостью звука компьютера: пока говорите — музыка тише
            int sysIdx = 1 - micIdx;
            // обе дорожки дополняются тишиной, длина итога — по микрофону (дорожки пишутся одновременно)
            sb.Append($"[a{micIdx}]asplit=2[mic_mix][mic_sc0];[mic_sc0]apad[mic_sc];");
            sb.Append($"[a{sysIdx}]apad[sys_p];");
            sb.Append("[sys_p][mic_sc]sidechaincompress=threshold=0.02:ratio=10:attack=15:release=600:makeup=1[sys_duck];");
            sb.Append("[mic_mix][sys_duck]amix=inputs=2:duration=first:normalize=0").Append(Limiter);
            sb.Append(pad ? ",apad[aout]" : "[aout]");
        }
        else if (tracks.Count == 1)
            sb.Append(pad ? "[a0]apad[aout]" : "[a0]anull[aout]");
        else
        {
            for (int i = 0; i < tracks.Count; i++) sb.Append($"[a{i}]");
            sb.Append($"amix=inputs={tracks.Count}:duration=longest:normalize=0").Append(Limiter);
            sb.Append(pad ? ",apad[aout]" : "[aout]");
        }
        return sb.ToString();
    }

    /// <summary>&gt; 0 — отрезать начало, &lt; 0 — добавить тишину в начало.</summary>
    private static string Shift(double off) =>
        off > 0.001 ? $",atrim=start={off.ToString("0.000", Inv)},asetpts=PTS-STARTPTS"
        : off < -0.001 ? $",adelay=delays={((int)Math.Round(-off * 1000)).ToString(Inv)}:all=1"
        : "";

    // защита от перегруза при усилении и при сложении дорожек
    private const string Limiter = ",alimiter=limit=0.97:level=0";

    /// <summary>Громкость дорожки: постоянная или с изменениями, сделанными во время записи.</summary>
    private static string GainFilter(RawAudioTrack t, int i)
    {
        var pts = t.Gains is { Count: > 0 } g ? g : new[] { new GainPoint(0, t.Volume) };
        var sb = new StringBuilder();
        if (pts.Count == 1)
        {
            if (Math.Abs(pts[0].Gain - 1.0) > 0.001)
                sb.Append($",volume={pts[0].Gain.ToString("0.###", Inv)}");
        }
        else
        {
            sb.Append(",asendcmd=c='");
            sb.Append(string.Join(";", pts.Skip(1).Select(p =>
                $"{p.Time.ToString("0.000", Inv)} volume@g{i} volume {p.Gain.ToString("0.###", Inv)}")));
            sb.Append($"',volume@g{i}=volume={pts[0].Gain.ToString("0.###", Inv)}:eval=frame");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Мягкое сжатие громких мест вместо жёсткого среза: при большой громкости запись действительно
    /// становится громче, а не упирается в ограничитель (раньше 300 % и 400 % звучали одинаково).
    /// </summary>
    private static string Dynamics(RawAudioTrack t)
    {
        bool boosted = (t.Gains is { Count: > 0 } g ? g.Any(p => p.Gain > 1.001) : t.Volume > 1.001);
        if (t.IsMic)
            return ",acompressor=threshold=0.125:ratio=3:attack=8:release=200:knee=4:makeup=2" + Limiter;
        return boosted ? ",acompressor=threshold=0.35:ratio=2:attack=10:release=250:knee=4" + Limiter : "";
    }

    /// <summary>Сведение видеофрагмента со звуком (видео копируется без перекодирования).</summary>
    public static string MuxSegmentArgs(string video, DateTime? videoStartUtc, IReadOnlyList<RawAudioTrack> tracks, int audioKbps, string outFile, bool duck = false, bool aec = false)
    {
        var sb = new StringBuilder("-hide_banner -y ");
        sb.Append($"-i {Quote(video)} ");
        if (tracks.Count == 0)
        {
            sb.Append("-map 0:v -c:v copy -f matroska ").Append(Quote(outFile));
            return sb.ToString();
        }
        foreach (var t in tracks) sb.Append(RawInput(t));
        var offsets = tracks.Select(t =>
        {
            double o = videoStartUtc.HasValue ? (videoStartUtc.Value - t.StartUtc).TotalSeconds : 0;
            if (Math.Abs(o) > 10) { Log.Write($"Подозрительный сдвиг звука {o:F3} с — игнорируется"); o = 0; }
            Log.Write($"Сдвиг дорожки {System.IO.Path.GetFileName(t.Path)}: {o:F3} с");
            return o;
        }).ToList();
        sb.Append("-filter_complex ").Append(Quote(MixFilter(tracks, offsets, 1, pad: true, duck, aec))).Append(' ');
        sb.Append($"-map 0:v -map [aout] -c:v copy -c:a aac -b:a {audioKbps}k -shortest -f matroska ").Append(Quote(outFile));
        return sb.ToString();
    }

    /// <summary>Обработка микрофона: шумоподавление (0..3) и автоусиление голоса.</summary>
    public static string? MicFilter(int noise, bool autoGain)
    {
        var parts = new List<string>();
        if (noise > 0)
        {
            int nr = noise switch { 1 => 10, 2 => 18, _ => 28 };
            // срезаем гул сети 50 Гц и низкочастотный шум, затем спектральное шумоподавление
            parts.Add("highpass=f=90:poles=2");
            parts.Add($"afftdn=nr={nr}:nf=-45:tn=1");
            // мягкий порог в паузах: низкий порог и плавное закрытие, чтобы не обрывать окончания слов
            if (noise >= 3) parts.Add("agate=threshold=0.004:ratio=2:attack=10:release=350");
        }
        if (autoGain) parts.Add("dynaudnorm=f=250:g=15:m=12:p=0.9");
        return parts.Count == 0 ? null : string.Join(",", parts);
    }

    /// <summary>Склейка фрагментов в итоговый MP4.</summary>
    public static string ConcatArgs(string listFile, string outFile) =>
        $"-hide_banner -y -f concat -safe 0 -i {Quote(listFile)} -map 0 -c copy -movflags +faststart {Quote(outFile)}";

    public static string ConcatListLine(string path) => "file '" + path.Replace("\\", "/").Replace("'", "'\\''") + "'";

    /// <summary>Сведение дорожек в MP3.</summary>
    public static string Mp3Args(IReadOnlyList<RawAudioTrack> tracks, int kbps, string outFile, bool duck = false, bool aec = false)
    {
        var sb = new StringBuilder("-hide_banner -y ");
        foreach (var t in tracks) sb.Append(RawInput(t));
        var min = tracks.Min(t => t.StartUtc);
        var offsets = tracks.Select(t => -(t.StartUtc - min).TotalSeconds).ToList();
        sb.Append("-filter_complex ").Append(Quote(MixFilter(tracks, offsets, 0, pad: false, duck, aec))).Append(' ');
        sb.Append($"-map [aout] -c:a libmp3lame -b:a {kbps}k -id3v2_version 3 -metadata encoded_by=EZLITECAM ").Append(Quote(outFile));
        return sb.ToString();
    }
}

/// <summary>Запущенный процесс FFmpeg с чтением лога.</summary>
public sealed class FfmpegProcess : IDisposable
{
    private static readonly Regex StartRx = new(@"Duration:.*?start:\s*(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex FrameRx = new(@"^frame=\s*(\d+)", RegexOptions.Compiled);
    private static int _counter;
    private readonly int _id = Interlocked.Increment(ref _counter);
    private bool _lastWasProgress;
    private readonly Process _p;
    private readonly LinkedList<string> _tail = new();
    private readonly TaskCompletionSource<double?> _startTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FfmpegProcess(string args)
    {
        _p = new Process
        {
            StartInfo = new ProcessStartInfo(FFmpeg.ExePath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory,
            },
            EnableRaisingEvents = true,
        };
        // ffmpeg должен «видеть» экран в реальных пикселях при масштабировании 125–200 %.
        _p.StartInfo.Environment["__COMPAT_LAYER"] = "HighDpiAware";
        _p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        _p.OutputDataReceived += (_, e) => { };
        _p.Exited += (_, _) =>
        {
            int code = -1;
            try { code = _p.ExitCode; } catch { }
            Log.Write($"ffmpeg#{_id} завершён, код {code}");
            _startTcs.TrySetResult(null);
            _readyTcs.TrySetResult(false);
        };
        Log.Write($"ffmpeg#{_id} запуск: {args}");
    }

    public int ExitCode => _p.HasExited ? _p.ExitCode : -1;
    public bool HasExited { get { try { return _p.HasExited; } catch { return true; } } }

    public string LogTail { get { lock (_tail) return string.Join(Environment.NewLine, _tail); } }

    /// <summary>Время первого кадра gdigrab (секунды Unix, по часам Windows).</summary>
    public Task<double?> FirstFrameTime => _startTcs.Task;

    /// <summary>true — FFmpeg уже закодировал первые кадры; false — завершился с ошибкой.</summary>
    public Task<bool> Ready => _readyTcs.Task;

    public void Start()
    {
        _p.Start();
        _p.BeginErrorReadLine();
        _p.BeginOutputReadLine();
    }

    private void OnLine(string? line)
    {
        if (line == null) return;
        bool progress = line.StartsWith("frame=", StringComparison.Ordinal) || line.StartsWith("size=", StringComparison.Ordinal);
        lock (_tail)
        {
            // строки прогресса не копим, храним только последнюю
            if (progress && _lastWasProgress && _tail.Count > 0) _tail.RemoveLast();
            _tail.AddLast(line);
            _lastWasProgress = progress;
            while (_tail.Count > 80) _tail.RemoveFirst();
        }
        if (!progress) Log.Write($"ffmpeg#{_id}: {line}");

        if (!_startTcs.Task.IsCompleted)
        {
            var m = StartRx.Match(line);
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                _startTcs.TrySetResult(v);
        }
        if (!_readyTcs.Task.IsCompleted)
        {
            var f = FrameRx.Match(line);
            if (f.Success && int.TryParse(f.Groups[1].Value, out var n) && n > 0)
            {
                Log.Write($"ffmpeg#{_id}: идёт кодирование ({line.Trim()})");
                _readyTcs.TrySetResult(true);
            }
        }
    }

    public Task WaitForExitAsync(CancellationToken ct = default) => _p.WaitForExitAsync(ct);

    /// <summary>Корректно завершает запись (клавиша «q»), при зависании — принудительно.</summary>
    public async Task StopAsync(int timeoutMs = 15000)
    {
        if (HasExited) return;
        try
        {
            await _p.StandardInput.WriteAsync('q');
            await _p.StandardInput.FlushAsync();
            _p.StandardInput.Close();
        }
        catch { }
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await _p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { _p.Kill(true); } catch { }
        }
    }

    public void Kill()
    {
        try { if (!_p.HasExited) _p.Kill(true); } catch { }
    }

    public void Dispose()
    {
        Kill();
        _p.Dispose();
    }
}
