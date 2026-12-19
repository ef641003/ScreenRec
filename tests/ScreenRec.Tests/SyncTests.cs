using System.Diagnostics;
using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;

namespace ScreenRec.Tests;

/// <summary>
/// 音ズレの測定（Linux の仮想画面で実行）。
/// 画面は毎秒ちょうどに 100ms だけ白く光り、音声は毎秒ちょうどに 100ms だけ鳴る。
/// 録画したファイルから両方の立ち上がりを拾い、映像が音声より何ミリ秒遅れているかを測る。
/// </summary>
public static class SyncTests
{
    internal const string FlasherScript = """
        #!/bin/bash
        export DISPLAY="$1"
        xsetroot -solid black
        while true; do
          now=$(date +%s.%N)
          wait=$(echo "$now" | awk '{printf "%.6f", 1 - ($1 - int($1))}')
          sleep "$wait"
          xsetroot -solid white
          sleep 0.1
          xsetroot -solid black
        done
        """;

    /// <summary>仮想画面全体を毎秒ちょうどに点滅させる（Linux の試験用）。返したプロセスを止めると点滅も止まる。</summary>
    internal static Process StartFlasher(string dir, string display)
    {
        string script = Path.Combine(dir, "flasher.sh");
        File.WriteAllText(script, FlasherScript.Replace("\r\n", "\n"));
        return Process.Start(new ProcessStartInfo("bash") { ArgumentList = { script, display }, UseShellExecute = false })!;
    }

    private static async Task<(double Median, double Min, double Max, int Count)> MeasureAsync(string name, int audioOffsetMs, int fps)
    {
        if (OperatingSystem.IsWindows()) Check.Skip("Linux の仮想画面でだけ実行する試験");
        string display = Environment.GetEnvironmentVariable("DISPLAY") ?? ":99";
        string dir = TestEnv.NewDir(name);
        string script = Path.Combine(dir, "flasher.sh");
        await File.WriteAllTextAsync(script, FlasherScript.Replace("\r\n", "\n"));

        using var flasher = Process.Start(new ProcessStartInfo("bash") { ArgumentList = { script, display }, UseShellExecute = false })!;
        try
        {
            await Task.Delay(1500);
            using var beep = new ToneSource("beep", new AudioFormat(48000, 2), 1000, beepOnUtcSeconds: true, amplitude: 0.8f);
            var monitor = new MonitorInfo { Handle = 1, DeviceName = display, Bounds = new PixelRect(0, 0, 320, 240), IsPrimary = true };
            var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(monitor), new[] { CaptureBackend.X11Grab }, new[] { beep }, fps: fps, audioOffsetMs: audioOffsetMs);
            var (result, _) = await TestEnv.RecordAsync(req, 10.0);
            Check.True(result.Success, result.Message);

            double[] brightness = await TestEnv.FrameBrightnessAsync(result.FilePath!);
            short[] pcm = await TestEnv.DecodeAudioAsync(result.FilePath!);
            var video = MediaAnalysis.VideoOnsets(brightness, fps);
            var audio = MediaAnalysis.AudioOnsets(pcm, 48000);
            Check.True(video.Count >= 6, $"画面の点滅を {video.Count} 回しか拾えていない");
            Check.True(audio.Count >= 6, $"音の立ち上がりを {audio.Count} 回しか拾えていない");
            var m = MediaAnalysis.MeasureSync(video, audio, 6);
            Check.True(m != null, "点滅と音の対応が取れない");
            Console.WriteLine($"           {name}: {m}（{fps}fps、補正 {audioOffsetMs} ms）");
            return (m!.MedianSeconds, m.MinSeconds, m.MaxSeconds, m.Count);
        }
        finally
        {
            try { flasher.Kill(true); } catch { /* 無視 */ }
        }
    }

    [Test("sync")]
    public static async Task AudioVideo_AreAligned_At60fps()
    {
        var m = await MeasureAsync("sync60", 0, 60);
        // 点滅を出す側の遅れ（数 ms）と、1 フレームぶんの刻み（最大 17ms）があるので、映像がわずかに遅れて見えるのが正しい
        Check.InRange(m.Median, -0.020, 0.060, "映像の遅れ（秒）");
        Check.InRange(m.Max - m.Min, 0, 0.060, "ばらつき（秒）");
    }

    [Test("sync")]
    public static async Task AudioVideo_AreAligned_At30fps()
    {
        var m = await MeasureAsync("sync30", 0, 30);
        Check.InRange(m.Median, -0.020, 0.080, "映像の遅れ（秒）");
    }

    [Test("sync")]
    public static async Task AudioOffset_Setting_ShiftsAudio()
    {
        // 音声を 100ms 遅らせる設定 → 映像の遅れは 100ms ぶん小さく（負に）なる
        var m = await MeasureAsync("sync_offset", 100, 60);
        Check.InRange(m.Median, -0.120, -0.040, "補正後の映像の遅れ（秒）");
    }
}
