using System.Diagnostics;
using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;
using ScreenRec.Core.Platform.Windows;
using ScreenRec.Core.Recording;

namespace ScreenRec.Tests;

/// <summary>
/// Windows の実機（GitHub Actions の Windows 環境を含む）でだけ動く試験。
/// 本物の画面を取り込み、取り込み方法ごとに録画できるか・音ズレがどれくらいかを確かめる。
/// </summary>
public static class WindowsTests
{
    private const string FlasherTitle = "ScreenRecTestFlasher";
    private static readonly PixelRect FlasherRect = new(40, 40, 480, 360);

    /// <summary>毎秒ちょうどに 100ms だけ白く光るウィンドウ（PowerShell 7 で動かす）。ふだんは濃い灰色（真っ黒だと「画面が真っ黒」の検出に掛かる）。</summary>
    private static readonly string FlasherScript = $$"""
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        $form = New-Object System.Windows.Forms.Form
        $form.Text = '{{FlasherTitle}}'
        $form.FormBorderStyle = 'None'
        $form.StartPosition = 'Manual'
        $form.Location = New-Object System.Drawing.Point({{FlasherRect.X}}, {{FlasherRect.Y}})
        $form.Size = New-Object System.Drawing.Size({{FlasherRect.Width}}, {{FlasherRect.Height}})
        $form.TopMost = $true
        $form.ShowInTaskbar = $true
        $form.BackColor = [System.Drawing.Color]::FromArgb(48, 48, 48)
        $form.Show()
        [System.Windows.Forms.Application]::DoEvents()
        while ($true) {
            $now = [DateTime]::UtcNow
            $next = $now.AddTicks(-($now.Ticks % 10000000)).AddSeconds(1)
            while (($next - [DateTime]::UtcNow).TotalMilliseconds -gt 20) {
                Start-Sleep -Milliseconds 5
                [System.Windows.Forms.Application]::DoEvents()
            }
            while ([DateTime]::UtcNow -lt $next) { }
            $form.BackColor = [System.Drawing.Color]::White
            $form.Refresh()
            $end = $next.AddMilliseconds(100)
            while ([DateTime]::UtcNow -lt $end) { Start-Sleep -Milliseconds 2 }
            $form.BackColor = [System.Drawing.Color]::FromArgb(48, 48, 48)
            $form.Refresh()
        }
        """;

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) Check.Skip("Windows でだけ実行する試験");
    }

    private static Process? StartFlasher(string dir)
    {
        string script = Path.Combine(dir, "flasher.ps1");
        File.WriteAllText(script, FlasherScript);
        foreach (string shell in new[] { "pwsh", "powershell" })
        {
            try
            {
                var psi = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true };
                foreach (string a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }) psi.ArgumentList.Add(a);
                var p = Process.Start(psi);
                if (p != null)
                {
                    Console.WriteLine($"           点滅ウィンドウを {shell} で起動");
                    return p;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"           {shell} を起動できない: {ex.Message}");
            }
        }
        return null;
    }

    private static async Task<WindowInfo?> WaitForFlasherAsync()
    {
        if (!OperatingSystem.IsWindows()) return null;
        for (int i = 0; i < 60; i++)
        {
            var w = WindowEnumerator.GetWindows().FirstOrDefault(x => x.Title == FlasherTitle);
            if (w != null) return w;
            await Task.Delay(250);
        }
        return null;
    }

    [Test("windows")]
    public static void Monitors_AreEnumerated()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        var monitors = MonitorEnumerator.GetMonitors(TestEnv.Log);
        foreach (var m in monitors) Console.WriteLine($"           {m.DisplayLabel} / {m} / {m.AdapterName}");
        Check.True(monitors.Count >= 1, "モニターが 1 台も見つからない");
        Check.Equal(1, monitors.Count(m => m.IsPrimary));
        Check.True(monitors[0].IsPrimary, "メインのモニターが先頭にない");
        foreach (var m in monitors)
        {
            Check.True(m.Bounds.Width >= 320 && m.Bounds.Height >= 200, "モニターの大きさがおかしい: " + m);
            Check.True(m.Handle != 0, "モニターの番号が取れていない");
            Check.True(m.DeviceName.Length > 0, "モニターの名前が取れていない");
        }
    }

    [Test("windows")]
    public static void Windows_AreEnumerated_WithoutCrashing()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        var windows = WindowEnumerator.GetWindows();
        Console.WriteLine($"           ウィンドウ {windows.Count} 件");
        foreach (var w in windows.Take(12)) Console.WriteLine("           " + w);
        foreach (var w in windows)
        {
            Check.True(w.Title.Length > 0, "題名の無いウィンドウが混ざっている");
            Check.True(w.Handle != 0, "ウィンドウの番号が取れていない");
        }
    }

    /// <summary>動作チェック（アプリの「動作チェック」と同じ処理）を、合成音を使って本物の画面に対して実行する。</summary>
    [Test("windows")]
    public static async Task SelfCheck_RecordsRealScreen_WithEveryBackend()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        string dir = TestEnv.NewDir("win_selfcheck");
        using var flasher = StartFlasher(dir);
        try
        {
            var window = await WaitForFlasherAsync();
            Console.WriteLine("           対象のウィンドウ: " + (window?.ToString() ?? "なし（ウィンドウ録画は対象外になる）"));
            var options = new SelfTestOptions
            {
                Tools = TestEnv.Tools,
                WorkDir = Path.Combine(dir, "work"),
                LogDir = Path.Combine(dir, "logs"),
                Monitors = MonitorEnumerator.GetMonitors(TestEnv.Log),
                Window = window,
                SystemAudioFactory = () => new ToneSource("PC の音", new AudioFormat(48000, 2), 440),
                MicrophoneFactory = () => new ToneSource("マイク", new AudioFormat(44100, 1), 1000),
                RecordSeconds = 4,
                AppVersion = "test",
                // 音ズレの測定には、すでに表示している点滅ウィンドウをそのまま使う
                SyncTargetFactory = window == null ? null : () =>
                {
                    var monitors = MonitorEnumerator.GetMonitors(TestEnv.Log);
                    var primary = monitors.First(m => m.IsPrimary);
                    return new SyncTarget { Monitor = primary, Region = window.Bounds.Offset(-primary.Bounds.X, -primary.Bounds.Y) };
                },
            };
            var report = await SelfTest.RunAsync(options, TestEnv.Log);
            string text = report.ToText();
            await File.WriteAllTextAsync(Path.Combine(dir, "selfcheck.txt"), text);
            foreach (string line in text.Split('\n')) Console.WriteLine("           " + line.TrimEnd());

            // GDI での取り込みはどの Windows でも動くはず。ここが通らなければアプリとして成り立たない
            SelfTestItem Item(string name) => report.Items.FirstOrDefault(i => i.Name == name) ?? throw new TestFailedException("項目が無い: " + name);
            Check.Equal(SelfTestStatus.Ok, Item("画面全体（gdigrab）").Status);
            Check.Equal(SelfTestStatus.Ok, Item("範囲指定 640x360（gdigrab）").Status);
            Check.Equal(SelfTestStatus.Ok, Item("画面全体 60fps").Status);
            Check.Equal(SelfTestStatus.Ok, Item("マイクだけ").Status);
            Check.Equal(SelfTestStatus.Ok, Item("PC の音＋マイク").Status);
            if (window != null) Check.Equal(SelfTestStatus.Ok, Item("音ズレの測定（gdigrab）").Status);
            // ほかの取り込み方法（ddagrab・gfxcapture）は、GPU の無い試験環境では動かないことがある。結果は上の一覧で確認する
            int failed = report.Items.Count(i => i.Status == SelfTestStatus.Failed);
            Console.WriteLine($"           失敗 {failed} 件（gdigrab 以外の失敗は、この環境の制約の可能性あり）");
        }
        finally
        {
            try { flasher?.Kill(true); } catch { /* 無視 */ }
        }
    }

    /// <summary>
    /// 音ズレの実測。画面の点滅（毎秒ちょうど）と合成音（毎秒ちょうど）を録画し、取り込み方法ごとに映像の遅れを測る。
    /// </summary>
    [Test("windows")]
    public static async Task Sync_VideoAndAudio_AreAligned_OnRealScreen()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        string dir = TestEnv.NewDir("win_sync");
        using var flasher = StartFlasher(dir);
        if (flasher == null) Check.Skip("PowerShell を起動できない");
        try
        {
            var window = await WaitForFlasherAsync();
            if (window == null) Check.Skip("点滅ウィンドウを表示できない（画面の無い環境）");
            Console.WriteLine("           点滅ウィンドウ: " + window);
            await Task.Delay(1500);

            var monitors = MonitorEnumerator.GetMonitors(TestEnv.Log);
            var monitor = monitors.First(m => m.IsPrimary);
            // 実際に表示されている位置を使う（表示の拡大率によっては指定どおりの大きさにならない）
            var region = RegionMath.Normalize(window!.Bounds.Offset(-monitor.Bounds.X, -monitor.Bounds.Y), monitor.Bounds.Width, monitor.Bounds.Height);
            var target = CaptureTarget.ForRegion(monitor, region);
            var caps = await TestEnv.CapsAsync();
            var backends = RecordingSession.AutoBackends(target, caps, true);
            var encoders = await TestEnv.EncodersAsync();

            var results = new List<(CaptureBackend Backend, int Fps, SyncMeasurement? Sync, string Note)>();
            foreach (var backend in backends)
            {
                foreach (int fps in new[] { 60, 30 })
                {
                    string name = $"{SelfTest.BackendName(backend)}_{fps}";
                    string sub = Path.Combine(dir, name);
                    Directory.CreateDirectory(sub);
                    using var beep = new ToneSource("beep", new AudioFormat(48000, 2), 1000, beepOnUtcSeconds: true, amplitude: 0.8f);
                    try
                    {
                        var req = await TestEnv.RequestAsync(sub, target, new[] { backend }, new[] { beep }, fps: fps, encoders: encoders);
                        var (result, _) = await TestEnv.RecordAsync(req, 9.0);
                        if (!result.Success)
                        {
                            results.Add((backend, fps, null, "録画に失敗: " + result.Message));
                            continue;
                        }
                        double[] brightness = await TestEnv.FrameBrightnessAsync(result.FilePath!);
                        short[] pcm = await TestEnv.DecodeAudioAsync(result.FilePath!);
                        var video = MediaAnalysis.VideoOnsets(brightness, fps);
                        var audio = MediaAnalysis.AudioOnsets(pcm, 48000);
                        var sync = MediaAnalysis.MeasureSync(video, audio, 5);
                        results.Add((backend, fps, sync, sync == null ? $"点滅 {video.Count} 回・音 {audio.Count} 回で、対応が取れない" : $"点滅 {video.Count} 回・音 {audio.Count} 回"));
                    }
                    catch (RecordingStartException ex)
                    {
                        results.Add((backend, fps, null, "開始できない: " + string.Join(" / ", ex.Attempts.Count > 0 ? ex.Attempts : new[] { ex.Message })));
                        break; // この取り込み方法はこの環境では使えない
                    }
                }
            }

            var lines = new List<string>();
            foreach (var r in results)
            {
                string line = r.Sync != null
                    ? $"{SelfTest.BackendName(r.Backend)} {r.Fps}fps: {r.Sync}（{r.Note}）"
                    : $"{SelfTest.BackendName(r.Backend)} {r.Fps}fps: 測定できず（{r.Note}）";
                lines.Add(line);
                Console.WriteLine("           " + line);
            }
            await File.WriteAllLinesAsync(Path.Combine(dir, "sync.txt"), lines);

            // GDI での取り込みは必ず測定できること
            var gdi = results.Where(r => r.Backend == CaptureBackend.GdiGrab && r.Sync != null).ToList();
            Check.True(gdi.Count >= 1, "gdigrab で音ズレを測定できなかった");
            // 測定できたものは、どの取り込み方法でも許容範囲に入っていること。
            // 点滅を表示する側の遅れ（画面の更新 1 回ぶん）と 1 コマぶんの刻みがあるので、映像が少し遅れて見えるのが正しい
            foreach (var r in results.Where(r => r.Sync != null))
            {
                Check.InRange(r.Sync!.MedianSeconds, -0.060, 0.150, $"映像の遅れ（秒）: {SelfTest.BackendName(r.Backend)} {r.Fps}fps");
                Check.InRange(r.Sync.MaxSeconds - r.Sync.MinSeconds, 0, 0.120, $"ばらつき（秒）: {SelfTest.BackendName(r.Backend)} {r.Fps}fps");
            }
        }
        finally
        {
            try { flasher?.Kill(true); } catch { /* 無視 */ }
        }
    }
}
