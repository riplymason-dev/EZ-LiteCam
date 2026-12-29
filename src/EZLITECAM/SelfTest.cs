using System.IO;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EzLiteCam;

/// <summary>
/// Автопроверка без интерфейса: EZLITECAM.exe --selftest &lt;папка&gt;.
/// Записывает экран несколько секунд (с паузой), сохраняет MP4 и отчёт.
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync(string dir)
    {
        var report = new StringBuilder();
        int failures = 0;
        void R(string s) { report.AppendLine(s); Log.Write("SELFTEST " + s); }
        try
        {
            Directory.CreateDirectory(dir);
            R($"ffmpeg: {FFmpeg.ExePath} exists={FFmpeg.Exists}");
            var hw = await FFmpeg.DetectEncodersAsync();
            R("encoders: " + string.Join(", ", hw.Select(kv => $"{kv.Key}={kv.Value}")));
            var mons = Native.GetMonitors();
            R("monitors: " + string.Join("; ", mons.Select(m => m.DisplayName + " @" + m.Bounds.X + "," + m.Bounds.Y)));

            var cases = new List<(string name, VideoEncoder enc, PixelRect rect, bool pause, bool audio)>
            {
                ("full_cpu_pause", VideoEncoder.Cpu, mons[0].Bounds, true, true),
                ("region_cpu", VideoEncoder.Cpu, new PixelRect(mons[0].Bounds.X + 101, mons[0].Bounds.Y + 51, 641, 361), false, true),
                ("full_auto_720p", FFmpeg.ResolveAuto(hw), mons[0].Bounds, false, false),
            };
            // тон 440 Гц в колонки, чтобы «звук компьютера» что-то записал
            WasapiOutHolder.Start(R);
            foreach (var c in cases)
            {
                var s = new AppSettings
                {
                    Fps = 30, RecordMic = c.audio, RecordSystem = c.audio, MicNoiseSuppression = 2, MicAutoGain = true,
                    OutputHeight = c.name.Contains("720") ? 720 : 0, CountdownEnabled = false,
                };
                var outPath = Path.Combine(dir, c.name + ".mp4");
                try
                {
                    var rec = new VideoRecorder(s, c.rect, c.enc, 6_000_000, outPath);
                    await rec.StartAsync();
                    await Task.Delay(1500);
                    rec.SetGains(2.5, 0.5);   // громкость во время записи
                    await Task.Delay(1500);
                    rec.SetGains(1.0, 3.0);
                    if (c.pause)
                    {
                        await rec.PauseAsync();
                        await Task.Delay(1000);
                        await rec.ResumeAsync();
                        await Task.Delay(2000);
                    }
                    var path = await rec.StopAsync(new Progress<string>(_ => { }));
                    var len = new FileInfo(path).Length;
                    R($"OK {c.name}: {path} {len} bytes, warnings: {string.Join(" | ", rec.Warnings)}");
                    R($"   streams: {await Probe(path)}");
                    if (len < 10_000) { failures++; R($"FAIL {c.name}: file too small"); }
                }
                catch (Exception ex)
                {
                    failures++;
                    R($"FAIL {c.name}: {ex.Message}");
                }
            }
            // только звук → MP3
            try
            {
                var s = new AppSettings { RecordMic = true, RecordSystem = true, MicNoiseSuppression = 2, DuckSystemAudio = true, FollowWindowsVolume = true, EchoCancel = true };
                var ar = new AudioRecorder(s, Path.Combine(dir, "audio_only.mp3"));
                await ar.StartAsync();
                await Task.Delay(1500);
                ar.SetGains(3.0, 2.0);
                await Task.Delay(1500);
                var p = await ar.StopAsync(new Progress<string>(_ => { }));
                R($"OK audio_only: {p} {new FileInfo(p).Length} bytes; streams: {await Probe(p)}");
            }
            catch (Exception ex) { R($"INFO audio_only: {ex.Message}"); }
            WasapiOutHolder.Stop();
        }
        catch (Exception ex)
        {
            failures++;
            R("FAIL fatal: " + ex);
        }
        R(failures == 0 ? "RESULT: PASS" : $"RESULT: {failures} FAILED");
        try
        {
            File.WriteAllText(Path.Combine(dir, "selftest.txt"), report.ToString());
            File.Copy(Log.FilePath, Path.Combine(dir, "ezlitecam.log"), true);
        }
        catch { }
        return failures == 0 ? 0 : 1;
    }

    private static async Task<string> Probe(string path)
    {
        var (_, log) = await FFmpeg.RunAsync($"-hide_banner -i {FFmpeg.Quote(path)}");
        return string.Join(" || ", log.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Stream #") || l.StartsWith("Duration")));
    }

    private static class WasapiOutHolder
    {
        private static WasapiOut? _out;
        public static void Start(Action<string> r)
        {
            try
            {
                using (var en = new NAudio.CoreAudioApi.MMDeviceEnumerator())
                {
                    foreach (var d in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.All, NAudio.CoreAudioApi.DeviceState.Active))
                        r($"device: {d.DataFlow} {d.FriendlyName} vol={d.AudioEndpointVolume.MasterVolumeLevelScalar:F2} mute={d.AudioEndpointVolume.Mute}");
                    var def = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
                    r($"default render: {def.FriendlyName}");
                    def.AudioEndpointVolume.Mute = false;
                    def.AudioEndpointVolume.MasterVolumeLevelScalar = 1f;
                }
                _out = new WasapiOut();
                _out.Init(new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.2 });
                _out.Play();
                r("tone: playing");
            }
            catch (Exception ex) { r("tone: " + ex.Message); }
        }
        public static void Stop() { try { _out?.Stop(); _out?.Dispose(); } catch { } }
    }
}
