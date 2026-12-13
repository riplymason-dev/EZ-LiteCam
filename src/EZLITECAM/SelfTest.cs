using System.IO;
using System.Text;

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
                    await Task.Delay(3000);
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
                    if (len < 10_000) { failures++; R($"FAIL {c.name}: file too small"); }
                }
                catch (Exception ex)
                {
                    failures++;
                    R($"FAIL {c.name}: {ex.Message}");
                }
            }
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
}
