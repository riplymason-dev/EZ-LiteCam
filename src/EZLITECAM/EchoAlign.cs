using System.IO;

namespace EzLiteCam;

/// <summary>
/// Измеряет по самой записи, через сколько миллисекунд звук из колонок попадает в микрофон.
/// Метки времени начала записи у микрофона и у «звука компьютера» могут расходиться на десятки
/// миллисекунд (буферы драйверов), а эхоподавлению нужна точность до долей миллисекунды:
/// если опорный сигнал опаздывает, фильтр не может вычесть музыку и сам добавляет «эхо».
/// Метод — взаимная корреляция GCC-PHAT на частоте 8 кГц.
/// </summary>
public static class EchoAlign
{
    private const int Fs = 8000;
    private const double MinLag = -0.25, MaxLag = 0.6;  // где искать задержку, секунды
    private const double MinConfidence = 6.0;           // ниже — эха в записи нет (или оно не похоже на колонки)

    public sealed record Result(double Delay, double Confidence, bool Found);

    /// <param name="d0">Сдвиг по меткам времени: ref(t) = sys(t + d0) совпадает по времени с mic(t).</param>
    /// <returns>Задержка эха относительно ref (секунды) и уверенность; null — не удалось прочитать.</returns>
    public static Result? Estimate(RawAudioTrack mic, RawAudioTrack sys, double d0)
    {
        try
        {
            const double readSec = 150;
            var m = Load(mic, 0, readSec);
            int shift = (int)Math.Round(d0 * Fs);
            var s = Load(sys, Math.Max(0, d0), readSec + 1);
            if (m == null || s == null) return null;
            // r[t] = s_full[t + shift]; s уже начинается с max(0, d0)
            int sOff = shift - Math.Max(0, shift);          // ≤ 0: сколько нулей добавить в начало ref
            int len = Math.Min(m.Length, s.Length - sOff);
            if (len < Fs * 2) return null;
            float R(int t) { int i = t + sOff; return i >= 0 && i < s.Length ? s[i] : 0f; }

            int n = 1;
            while (n < Math.Min(len, Fs * 16)) n <<= 1;
            if (n > len) n >>= 1;
            // окно с самой громкой музыкой
            int best = 0; double bestE = -1;
            for (int st = 0; st + n <= len; st += Fs * 2)
            {
                double e = 0;
                for (int t = st; t < st + n; t += 4) { var v = R(t); e += v * v; }
                if (e > bestE) { bestE = e; best = st; }
            }
            if (bestE <= 1e-9) return new Result(0, 0, false);

            int N = n * 2;
            var xr = new double[N]; var xi = new double[N];
            var yr = new double[N]; var yi = new double[N];
            for (int t = 0; t < n; t++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * t / (n - 1)); // окно Ханна
                xr[t] = m[best + t] * w;
                yr[t] = R(best + t) * w;
            }
            Fft(xr, xi, false);
            Fft(yr, yi, false);
            for (int k = 0; k < N; k++)
            {
                // X · conj(Y), нормировка PHAT
                double re = xr[k] * yr[k] + xi[k] * yi[k];
                double im = xi[k] * yr[k] - xr[k] * yi[k];
                double mag = Math.Sqrt(re * re + im * im) + 1e-12;
                xr[k] = re / mag; xi[k] = im / mag;
            }
            Fft(xr, xi, true);

            int lo = (int)(MinLag * Fs), hi = (int)(MaxLag * Fs);
            double peak = 0, sumSq = 0; int peakLag = 0, cnt = 0;
            for (int lag = lo; lag <= hi; lag++)
            {
                double v = xr[(lag + N) % N];
                sumSq += v * v; cnt++;
                if (v > peak) { peak = v; peakLag = lag; }
            }
            double rms = Math.Sqrt(sumSq / Math.Max(1, cnt)) + 1e-12;
            double conf = peak / rms;
            return new Result((double)peakLag / Fs, conf, conf >= MinConfidence);
        }
        catch (Exception ex)
        {
            Log.Write("Эхоподавление: не удалось измерить задержку: " + ex.Message);
            return null;
        }
    }

    /// <summary>Читает кусок сырого файла в моно 8 кГц.</summary>
    private static float[]? Load(RawAudioTrack t, double fromSec, double durSec)
    {
        int bps = t.FfmpegFormat switch { "f32le" => 4, "s16le" => 2, "s32le" => 4, "f64le" => 8, "u8" => 1, _ => 0 };
        if (bps == 0 || !File.Exists(t.Path)) return null;
        int frame = bps * t.Channels;
        long startFrame = (long)(fromSec * t.SampleRate);
        long frames = (long)(durSec * t.SampleRate);
        using var f = new FileStream(t.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long total = f.Length / frame;
        if (startFrame >= total) return Array.Empty<float>();
        frames = Math.Min(frames, total - startFrame);
        f.Position = startFrame * frame;
        double ratio = (double)t.SampleRate / Fs;
        var outp = new float[(int)(frames / ratio)];
        var buf = new byte[frame * 4096];
        long done = 0; double acc = 0; int accN = 0; int o = 0; double nextEdge = ratio;
        while (done < frames && o < outp.Length)
        {
            int want = (int)Math.Min(4096, frames - done);
            int got = f.Read(buf, 0, want * frame) / frame;
            if (got <= 0) break;
            for (int i = 0; i < got && o < outp.Length; i++)
            {
                double v = 0;
                for (int c = 0; c < t.Channels; c++) v += Sample(buf, (i * t.Channels + c) * bps, t.FfmpegFormat);
                acc += v / t.Channels; accN++;
                if (done + i + 1 >= nextEdge)
                {
                    outp[o++] = (float)(acc / accN);
                    acc = 0; accN = 0; nextEdge += ratio;
                }
            }
            done += got;
        }
        return o == outp.Length ? outp : outp[..o];
    }

    private static double Sample(byte[] b, int i, string fmt) => fmt switch
    {
        "f32le" => BitConverter.ToSingle(b, i),
        "f64le" => BitConverter.ToDouble(b, i),
        "s16le" => BitConverter.ToInt16(b, i) / 32768.0,
        "s32le" => BitConverter.ToInt32(b, i) / 2147483648.0,
        "u8" => (b[i] - 128) / 128.0,
        _ => 0,
    };

    private static void Fft(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    double ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                }
            }
        }
        if (inverse) for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }
}
