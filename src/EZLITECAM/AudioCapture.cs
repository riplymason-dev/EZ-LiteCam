using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EzLiteCam;

public sealed record AudioDeviceItem(string? Id, string Name)
{
    public override string ToString() => Name;
}

public static class AudioDevices
{
    public static List<AudioDeviceItem> List(DataFlow flow)
    {
        var result = new List<AudioDeviceItem> { new(null, "Устройство по умолчанию") };
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try { result.Add(new AudioDeviceItem(d.ID, d.FriendlyName)); } catch { }
            }
        }
        catch { }
        return result;
    }

    public static MMDevice? Get(string? id, DataFlow flow)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            if (!string.IsNullOrEmpty(id))
            {
                try { return en.GetDevice(id); } catch { /* устройство отключено — берём по умолчанию */ }
            }
            return en.GetDefaultAudioEndpoint(flow, flow == DataFlow.Capture ? Role.Console : Role.Multimedia);
        }
        catch { return null; }
    }
}

/// <summary>
/// Захват звука через WASAPI (микрофон или «звук компьютера» через loopback) в сырой PCM-файл.
/// Сырой формат не ограничен 4 ГБ и не портится при аварийном завершении.
/// </summary>
public sealed class AudioCapture : IDisposable
{
    private static readonly Guid FloatGuid = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly WasapiCapture _capture;
    private readonly WasapiOut? _silence;   // держит loopback «живым», когда ничего не играет
    private readonly FileStream _file;
    private readonly object _lock = new();
    private double _gain;                       // текущая громкость (меняется на лету)
    private readonly List<GainPoint> _gains = new(); // когда и как меняли громкость (время в файле)
    private DateTime? _startUtc;
    private volatile bool _paused;
    private bool _stopped;
    private long _position; // байт с начала захвата, включая паузы и вставленную тишину
    private long _deviceBytes, _filledBytes, _packets;
    private float _maxPeak;
    private DateTime _lastPacket;
    private double _maxPacketGapMs;

    public string FilePath { get; }
    public string? ExtraFilter { get; set; }
    public bool IsMic { get; private set; }
    public void MarkMic() => IsMic = true;

    // Громкость Windows для «звука компьютера»: loopback снимает звук ДО регулятора громкости,
    // поэтому применяем его сами, чтобы запись звучала так же, как в колонках.
    private AudioEndpointVolume? _endpointVolume;
    private volatile float _systemGain = 1f;
    public bool FollowSystemVolume { get; private set; }
    public float Level { get; private set; }  // 0..1, для индикатора
    public Exception? Error { get; private set; }
    public long BytesWritten { get; private set; }

    public bool Paused { get => _paused; set => _paused = value; }

    /// <summary>
    /// Громкость дорожки (1 = 100 %). Можно менять во время записи: изменение запоминается
    /// с отметкой времени и применяется при сведении с этого места.
    /// </summary>
    public double Gain
    {
        get => _gain;
        set
        {
            value = Math.Clamp(value, 0, VolScale.MaxGain);
            lock (_lock)
            {
                if (Math.Abs(value - _gain) < 0.001) return;
                _gain = value;
                double t = (double)BytesWritten / _capture.WaveFormat.AverageBytesPerSecond;
                var last = _gains[^1];
                // пока ползунок тянут, отметки сливаются в одну (не чаще 4 раз в секунду)
                if (t - last.Time < 0.25) _gains[^1] = last with { Gain = value };
                else _gains.Add(new GainPoint(t, value));
            }
        }
    }

    private readonly bool _isLoopback;

    private AudioCapture(WasapiCapture capture, WasapiOut? silence, string path, double volume)
    {
        _isLoopback = capture is WasapiLoopbackCapture;
        _capture = capture;
        _silence = silence;
        _gain = volume;
        _gains.Add(new GainPoint(0, volume));
        FilePath = path;
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) => { Error ??= e.Exception; };
    }

    public static AudioCapture CreateMicrophone(string? deviceId, string path, double volume)
    {
        var dev = AudioDevices.Get(deviceId, DataFlow.Capture) ?? throw new InvalidOperationException("Микрофон не найден.");
        var cap = new WasapiCapture(dev, true, 200);
        return new AudioCapture(cap, null, path, volume);
    }

    public static AudioCapture CreateLoopback(string? deviceId, string path, double volume)
    {
        var dev = AudioDevices.Get(deviceId, DataFlow.Render) ?? throw new InvalidOperationException("Устройство воспроизведения не найдено.");
        var cap = new WasapiLoopbackCapture(dev);
        WasapiOut? silence = null;
        try
        {
            var dev2 = AudioDevices.Get(deviceId, DataFlow.Render)!;
            silence = new WasapiOut(dev2, AudioClientShareMode.Shared, true, 100);
            var mix = dev2.AudioClient.MixFormat;
            silence.Init(new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)));
        }
        catch { silence = null; }
        return new AudioCapture(cap, silence, path, volume);
    }

    public void EnableFollowSystemVolume(string? deviceId)
    {
        try
        {
            var dev = AudioDevices.Get(deviceId, DataFlow.Render);
            if (dev == null) return;
            _endpointVolume = dev.AudioEndpointVolume;
            UpdateSystemGain(_endpointVolume.Mute, _endpointVolume.MasterVolumeLevel);
            _endpointVolume.OnVolumeNotification += d =>
            {
                try { UpdateSystemGain(d.Muted, _endpointVolume.MasterVolumeLevel); } catch { }
            };
            FollowSystemVolume = true;
            Log.Write($"Звук компьютера следует за громкостью Windows: сейчас {_endpointVolume.MasterVolumeLevelScalar:P0} ({_endpointVolume.MasterVolumeLevel:F1} дБ)");
        }
        catch (Exception ex) { Log.Write("Громкость Windows недоступна: " + ex.Message); }
    }

    private void UpdateSystemGain(bool muted, float db) =>
        _systemGain = muted ? 0f : (float)Math.Pow(10, Math.Clamp(db, -96f, 0f) / 20.0);

    private void ApplyGain(byte[] buf, int count, float g)
    {
        var wf = _capture.WaveFormat;
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat || (wf is WaveFormatExtensible ext && ext.SubFormat == FloatGuid);
        if (isFloat && wf.BitsPerSample == 32)
        {
            var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, count - count % 4));
            for (int i = 0; i < f.Length; i++) f[i] *= g;
        }
        else if (wf.BitsPerSample == 16)
        {
            var sh = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(buf.AsSpan(0, count - count % 2));
            for (int i = 0; i < sh.Length; i++) sh[i] = (short)(sh[i] * g);
        }
    }

    public void Start()
    {
        try { _silence?.Play(); } catch { }
        _capture.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        lock (_lock)
        {
            if (_stopped) return;
            if (_startUtc == null)
            {
                // Пакет содержит звук, записанный до момента вызова — сдвигаем отметку назад.
                var dur = TimeSpan.FromSeconds((double)e.BytesRecorded / _capture.WaveFormat.AverageBytesPerSecond);
                _startUtc = DateTime.UtcNow - dur;
            }
            if (FollowSystemVolume)
            {
                var g = _systemGain;
                if (g < 0.999f) ApplyGain(e.Buffer, e.BytesRecorded, g);
            }
            var pk = Peak(e.Buffer, e.BytesRecorded);
            Level = Math.Max(Level * 0.6f, pk);
            if (pk > _maxPeak) _maxPeak = pk;
            _packets++;
            var nowP = DateTime.UtcNow;
            if (_lastPacket != default) _maxPacketGapMs = Math.Max(_maxPacketGapMs, (nowP - _lastPacket).TotalMilliseconds);
            _lastPacket = nowP;
            _deviceBytes += e.BytesRecorded;

            // Если устройство «молчало» (loopback не присылает данные, когда ничего не играет)
            // или его часы отстают — дописываем тишину, чтобы звук не разъезжался с видео.
            var wf = _capture.WaveFormat;
            long expected = (long)((DateTime.UtcNow - _startUtc.Value).TotalSeconds * wf.AverageBytesPerSecond);
            long gap = expected - (_position + e.BytesRecorded);
            // Только для «звука компьютера» и только при долгом молчании устройства (> 1,5 с).
            // Короткие задержки пакетов (нагрузка на процессор) — НЕ пропуски: данные придут следом,
            // и вставка тишины давала бы «провалы» в звуке.
            if (_isLoopback && gap > wf.AverageBytesPerSecond * 3 / 2)
            {
                gap -= gap % wf.BlockAlign;
                if (!_paused) WriteZeros(gap);
                _position += gap;
                _filledBytes += gap;
            }

            _position += e.BytesRecorded;
            if (_paused) return;
            try
            {
                _file.Write(e.Buffer, 0, e.BytesRecorded);
                BytesWritten += e.BytesRecorded;
            }
            catch (Exception ex) { Error ??= ex; }
        }
    }

    private void WriteZeros(long count)
    {
        var zero = new byte[64 * 1024];
        try
        {
            while (count > 0)
            {
                int n = (int)Math.Min(count, zero.Length);
                _file.Write(zero, 0, n);
                BytesWritten += n;
                count -= n;
            }
        }
        catch (Exception ex) { Error ??= ex; }
    }

    private float Peak(byte[] buf, int count)
    {
        var wf = _capture.WaveFormat;
        float peak = 0;
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (wf is WaveFormatExtensible ext && ext.SubFormat == FloatGuid);
        if (isFloat && wf.BitsPerSample == 32)
        {
            for (int i = 0; i + 3 < count; i += 16) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buf, i)));
        }
        else if (wf.BitsPerSample == 16)
        {
            for (int i = 0; i + 1 < count; i += 8) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buf, i) / 32768f));
        }
        else if (wf.BitsPerSample == 32)
        {
            for (int i = 0; i + 3 < count; i += 16) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt32(buf, i) / 2147483648f));
        }
        return Math.Min(1f, peak * (float)_gain);
    }

    /// <summary>Останавливает запись и возвращает описание дорожки.</summary>
    public RawAudioTrack Stop()
    {
        try { _capture.StopRecording(); } catch { }
        for (int i = 0; i < 50 && _capture.CaptureState != CaptureState.Stopped; i++) Thread.Sleep(10);
        lock (_lock)
        {
            _stopped = true;
            try { _file.Flush(); } catch { }
            _file.Dispose();
        }
        try { _silence?.Stop(); } catch { }
        var wf = _capture.WaveFormat;
        Log.Write($"Звук {System.IO.Path.GetFileName(FilePath)}: громкость {string.Join(" → ", _gains.Select(g => $"{g.Gain:P0}@{g.Time:F1}с"))}, формат {wf}, пакетов {_packets}, от устройства {_deviceBytes} Б, дописано тишины {_filledBytes} Б, макс. уровень {_maxPeak:F3}, макс. пауза между пакетами {_maxPacketGapMs:F0} мс, ошибка {Error?.Message ?? "нет"}");
        return new RawAudioTrack(FilePath, FfmpegFormat(wf), wf.SampleRate, wf.Channels, _startUtc ?? DateTime.UtcNow, _gains[0].Gain, ExtraFilter, IsMic, _gains.ToArray());
    }

    private static string FfmpegFormat(WaveFormat wf)
    {
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (wf is WaveFormatExtensible ext && ext.SubFormat == FloatGuid);
        if (isFloat) return wf.BitsPerSample == 64 ? "f64le" : "f32le";
        return wf.BitsPerSample switch
        {
            8 => "u8",
            16 => "s16le",
            24 => "s24le",
            _ => "s32le",
        };
    }

    public void Dispose()
    {
        try { _capture.Dispose(); } catch { }
        try { _silence?.Dispose(); } catch { }
        try { _file.Dispose(); } catch { }
    }
}

/// <summary>Показ уровня до записи (микрофон или звук компьютера) с учётом выбранной громкости.</summary>
public sealed class LevelMonitor : IDisposable
{
    private static readonly Guid FloatGuid = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly WasapiCapture _capture;
    private float _peak;

    public double Gain { get; set; } = 1.0;

    /// <summary>Пиковый уровень за последний интервал (0..∞, 1 = 0 дБ), сбрасывается при чтении.</summary>
    public float TakePeak()
    {
        var p = _peak;
        _peak = 0;
        return p;
    }

    public LevelMonitor(string? deviceId, bool loopback = false)
    {
        if (loopback)
        {
            var dev = AudioDevices.Get(deviceId, DataFlow.Render) ?? throw new InvalidOperationException("Устройство воспроизведения не найдено.");
            _capture = new WasapiLoopbackCapture(dev);
        }
        else
        {
            var dev = AudioDevices.Get(deviceId, DataFlow.Capture) ?? throw new InvalidOperationException("Микрофон не найден.");
            _capture = new WasapiCapture(dev, true, 30);
        }
        _capture.DataAvailable += OnData;
    }

    public void Start() => _capture.StartRecording();

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var wf = _capture.WaveFormat;
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat || (wf is WaveFormatExtensible ext && ext.SubFormat == FloatGuid);
        float peak = 0;
        var buf = e.Buffer;
        int n = e.BytesRecorded;
        if (isFloat && wf.BitsPerSample == 32)
            for (int i = 0; i + 3 < n; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buf, i)));
        else if (wf.BitsPerSample == 16)
            for (int i = 0; i + 1 < n; i += 2) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buf, i) / 32768f));
        else if (wf.BitsPerSample == 24)
            for (int i = 0; i + 2 < n; i += 3) peak = Math.Max(peak, Math.Abs(((buf[i] << 8) | (buf[i + 1] << 16) | (buf[i + 2] << 24)) / 2147483648f));
        else if (wf.BitsPerSample == 32)
            for (int i = 0; i + 3 < n; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt32(buf, i) / 2147483648f));
        peak *= (float)Gain;
        if (peak > _peak) _peak = peak;
    }

    public void Dispose()
    {
        try { _capture.StopRecording(); } catch { }
        try { _capture.Dispose(); } catch { }
    }
}
