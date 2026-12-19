using System.Diagnostics;
using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Recording;

namespace ScreenRec.Tests;

/// <summary>本物の FFmpeg を動かす結合試験。画面の代わりに FFmpeg の試験映像、音声の代わりに合成音を使う。</summary>
public static class FfmpegIntegrationTests
{
    private static readonly IReadOnlyList<CaptureBackend> TestSrcOnly = new[] { CaptureBackend.TestSrc };

    [Test("ffmpeg")]
    public static async Task Capabilities_And_Encoders_AreDetected()
    {
        var caps = await TestEnv.CapsAsync();
        Console.WriteLine("           " + caps);
        Check.True(caps.VersionLine.StartsWith("ffmpeg version", StringComparison.Ordinal), caps.VersionLine);
        Check.True(caps.Encoders.Contains("libx264"), "libx264 が無い");
        Check.True(caps.Encoders.Contains("aac"), "aac が無い");
        var encoders = await TestEnv.EncodersAsync();
        Console.WriteLine("           使えるエンコーダー: " + string.Join(", ", encoders.Select(e => $"{e.FfmpegName}(v{e.Variant})")));
        Check.True(encoders.Any(e => e.Kind == VideoEncoderKind.X264), "x264 が使えない");
        // CPU エンコードは必ず最後の候補になっている
        Check.Equal(VideoEncoderKind.X264, encoders[^1].Kind);
    }

    [Test("ffmpeg")]
    public static async Task Record_TestSource_WithTone_ProducesValidMp4()
    {
        string dir = TestEnv.NewDir("rec_tone");
        using var tone = new ToneSource("tone", new AudioFormat(48000, 2), 440);
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), TestSrcOnly, new[] { tone });
        var (result, session) = await TestEnv.RecordAsync(req, 4.0);

        Check.True(result.Success, result.Message);
        Check.Equal(RecordingState.Completed, session.State);
        Check.True(File.Exists(result.FilePath), "MP4 が無い");
        Check.False(File.Exists(session.TempPath), "録画中のファイル（映像）が残っている");
        Check.False(File.Exists(session.AudioTempPath), "録画中のファイル（音声）が残っている");
        Check.Equal(1, Directory.GetFiles(dir, "*.mp4").Length);
        Check.True(result.FilePath!.EndsWith(".mp4", StringComparison.Ordinal));
        var info = result.Info!;
        Console.WriteLine("           " + info);
        Check.Equal("h264", info.Video!.Codec);
        Check.Equal(640, info.Video.Width);
        Check.Equal(360, info.Video.Height);
        Check.Equal("yuv420p", info.Video.PixelFormat);
        Check.InRange(info.Video.AvgFps, 29.9, 30.1, "平均フレームレート");
        Check.Equal(30.0, info.Video.RFps);
        Check.Equal("aac", info.Audio!.Codec);
        Check.Equal(48000, info.Audio.SampleRate);
        Check.Equal(2, info.Audio.Channels);
        Check.InRange(info.DurationSeconds, 3.5, 5.5, "長さ");
        Check.InRange(Math.Abs(info.Video.Duration - info.Audio.Duration), 0, 0.35, "映像と音声の長さの差");
        Check.InRange(info.Video.StartTime, -0.001, 0.05, "映像の開始時刻");

        // 音が実際に入っている（440Hz が聞こえる）
        short[] pcm = await TestEnv.DecodeAudioAsync(result.FilePath);
        int tail = pcm.Length - 48000;
        Check.InRange(TestEnv.Rms(pcm, tail, 48000), 0.2, 0.5, "音量");
        Check.InRange(TestEnv.ToneLevel(pcm, 48000, 440, tail, 48000), 0.4, 0.6, "440Hz の強さ（元は 0.5）");
        Check.True(TestEnv.ToneLevel(pcm, 48000, 1000, tail, 48000) < 0.02, "無いはずの 1000Hz がある");

        // 音声の並べ方に異常が無い
        var stats = result.AudioStats[0];
        Console.WriteLine("           音声: " + stats);
        Check.Equal(0L, stats.DroppedFrames);
        Check.Equal(0L, stats.OverflowFrames);
        Check.True(File.Exists(result.FfmpegLogPath), "FFmpeg のログが無い");
    }

    [Test("ffmpeg")]
    public static async Task Record_TwoAudioSources_AreMixed()
    {
        string dir = TestEnv.NewDir("rec_mix");
        using var system = new ToneSource("system", new AudioFormat(44100, 2), 440, amplitude: 0.3f);
        using var mic = new ToneSource("mic", new AudioFormat(16000, 1), 1000, amplitude: 0.3f);
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), TestSrcOnly, new IAudioCaptureSource[] { system, mic });
        var (result, _) = await TestEnv.RecordAsync(req, 4.0);

        Check.True(result.Success, result.Message);
        Check.Equal(1, result.Info!.AudioStreamCount);
        Check.Equal(48000, result.Info.Audio!.SampleRate);
        short[] pcm = await TestEnv.DecodeAudioAsync(result.FilePath!);
        int tail = pcm.Length - 48000;
        // 形式の違う 2 つの入力（44.1kHz ステレオと 16kHz モノラル）が、どちらも正しい高さで入っている
        double a = TestEnv.ToneLevel(pcm, 48000, 440, tail, 48000);
        double b = TestEnv.ToneLevel(pcm, 48000, 1000, tail, 48000);
        Console.WriteLine($"           440Hz={a:0.000} 1000Hz={b:0.000}");
        Check.InRange(a, 0.24, 0.36, "PC の音（440Hz）の強さ（元は 0.3）");
        Check.InRange(b, 0.24, 0.36, "マイク（1000Hz）の強さ（元は 0.3）");
    }

    [Test("ffmpeg")]
    public static async Task Record_WithoutAudio_IsVideoOnly()
    {
        string dir = TestEnv.NewDir("rec_noaudio");
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), TestSrcOnly, fps: 60);
        var (result, _) = await TestEnv.RecordAsync(req, 3.0);
        Check.True(result.Success, result.Message);
        Check.True(result.Info!.Audio == null, "音声トラックがある");
        Check.Equal(60.0, result.Info.Video!.RFps);
        Check.InRange(result.Info.Video.AvgFps, 59.5, 60.5);
    }

    [Test("ffmpeg")]
    public static async Task Record_FallsBack_WhenFirstBackendFails()
    {
        string dir = TestEnv.NewDir("rec_fallback");
        // この OS では使えない取り込み方法を先頭に置く → 自動で次の候補に切り替わること
        var broken = OperatingSystem.IsWindows() ? CaptureBackend.X11Grab : CaptureBackend.GdiGrab;
        using var tone = new ToneSource("tone", new AudioFormat(48000, 2), 440);
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), new[] { broken, CaptureBackend.TestSrc }, new[] { tone });
        var (result, session) = await TestEnv.RecordAsync(req, 3.0);
        Check.True(result.Success, result.Message);
        Check.Equal(CaptureBackend.TestSrc, session.ActiveBackend);
        Check.True(result.Warnings.Count > 0, "切り替えたことが警告に出ていない");
        Check.True(result.Info!.Audio != null, "切り替え後に音声が付いていない");
        short[] pcm = await TestEnv.DecodeAudioAsync(result.FilePath!);
        Check.True(TestEnv.Rms(pcm, pcm.Length - 48000, 48000) > 0.2, "切り替え後の音が入っていない");
    }

    [Test("ffmpeg")]
    public static async Task Record_Fails_Cleanly_WhenNothingWorks()
    {
        string dir = TestEnv.NewDir("rec_fail");
        var broken = OperatingSystem.IsWindows() ? CaptureBackend.X11Grab : CaptureBackend.GdiGrab;
        using var tone = new ToneSource("tone", new AudioFormat(48000, 2), 440);
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), new[] { broken }, new[] { tone });
        var session = new RecordingSession(req, TestEnv.Log);
        bool threw = false;
        try
        {
            await session.StartAsync();
        }
        catch (RecordingStartException ex)
        {
            threw = true;
            Check.True(ex.Attempts.Count >= 1);
        }
        Check.True(threw, "開始に失敗したのに例外が出ない");
        Check.Equal(RecordingState.Failed, session.State);
        Check.Equal(0, Directory.GetFiles(dir, "*.mp4").Length);
        var stop = await session.StopAsync();
        Check.False(stop.Success);
    }

    [Test("ffmpeg")]
    public static async Task Export_AllKinds_ProducePlayableFiles()
    {
        string dir = TestEnv.NewDir("export");
        string source = Path.Combine(dir, "source.mp4");
        var gen = await ProcessRunner.RunAsync(TestEnv.Tools.FfmpegPath, new[]
        {
            "-hide_banner", "-y", "-nostdin", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "8", "-c:v", "libx264", "-preset", "ultrafast", "-bf", "0", "-g", "60", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "2", source,
        }, TimeSpan.FromMinutes(2));
        Check.True(gen.Success, gen.ErrorTail());

        async Task<MediaInfo> Run(ExportKind kind, string name, int width = 1280, int fps = 30)
        {
            string output = Path.Combine(dir, name);
            var req = new ExportRequest { Kind = kind, InputPath = source, OutputPath = output, StartSeconds = 2.0, EndSeconds = 5.0, MaxWidth = width, Fps = fps };
            var r = await ProcessRunner.RunAsync(TestEnv.Tools.FfmpegPath, ExportCommandBuilder.Build(req), TimeSpan.FromMinutes(3));
            Check.True(r.Success, $"{kind}: {r.ErrorTail()}");
            var info = await Ffprobe.ProbeAsync(TestEnv.Tools.FfprobePath, output);
            Check.True(info?.Video != null, $"{kind}: 出力を読めない");
            Console.WriteLine($"           {kind}: {info}");
            return info!;
        }

        var copy = await Run(ExportKind.TrimCopy, "copy.mp4");
        Check.InRange(copy.DurationSeconds, 2.9, 3.2, "無劣化の切り出しの長さ（開始がキーフレーム 2.0 秒に一致）");
        Check.Equal(1280, copy.Video!.Width);
        Check.True(copy.Audio != null);

        var exact = await Run(ExportKind.TrimAccurate, "exact.mp4");
        Check.InRange(exact.DurationSeconds, 2.95, 3.1, "正確な切り出しの長さ");
        Check.Equal(90L, exact.Video!.FrameCount ?? 0);

        var light = await Run(ExportKind.LightMp4, "light.mp4", width: 640);
        Check.Equal(640, light.Video!.Width);
        Check.Equal(360, light.Video.Height);
        Check.True(light.Audio != null);
        Check.True(light.SizeBytes < copy.SizeBytes, "軽量版のほうが大きい");

        var gif = await Run(ExportKind.Gif, "clip.gif", width: 320, fps: 10);
        Check.Equal("gif", gif.Video!.Codec);
        Check.Equal(320, gif.Video.Width);
        Check.True(gif.Audio == null);
        Check.InRange(gif.Video.AvgFps, 9.5, 10.5);
    }

    [Test("ffmpeg")]
    public static async Task Recovery_AfterKill_SalvagesRecordedPart()
    {
        string dir = TestEnv.NewDir("recovery");
        string temp = Path.Combine(dir, "rec_crash" + FileNames.TempSuffix);
        var plan = new RecordPlan
        {
            Backend = CaptureBackend.TestSrc,
            Target = CaptureTarget.ForMonitor(TestEnv.FakeMonitor()),
            Fps = 30,
            Encoder = (await TestEnv.X264OnlyAsync())[0],
            EpochT0 = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds,
            OutputPath = temp,
        };
        using (var p = new Process { StartInfo = ProcessRunner.CreateStartInfo(TestEnv.Tools.FfmpegPath, RecordCommandBuilder.BuildVideo(plan)) })
        {
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            await Task.Delay(6500);
            p.Kill(entireProcessTree: true); // FFmpeg ごと落ちた状況
            p.WaitForExit(5000);
        }
        Check.True(File.Exists(temp), "録画中のファイルが無い");

        var leftovers = RecordingFinisher.FindLeftovers(dir);
        Check.Equal(1, leftovers.Count);
        var result = await RecordingFinisher.RecoverAsync(TestEnv.Tools, leftovers[0], TestEnv.Log);
        Check.True(result.Success, result.Message);
        Console.WriteLine("           復旧: " + result.Info);
        Check.True(result.OutputPath!.EndsWith("rec_crash_recovered.mp4", StringComparison.Ordinal), result.OutputPath);
        Check.InRange(result.Info!.DurationSeconds, 3.5, 7.0, "復旧できた長さ");
        Check.False(File.Exists(temp), "復旧後に元のファイルが残っている");
        Check.Equal(0, RecordingFinisher.FindLeftovers(dir).Count);
    }

    [Test("ffmpeg")]
    public static async Task Recovery_OfInterruptedRecording_KeepsVideoAndAudio()
    {
        // 録画中のファイルを途中の状態のまま写し取る（アプリが落ちたときにディスクに残る姿と同じ）
        string dir = TestEnv.NewDir("recovery_av");
        string crashDir = Path.Combine(dir, "crashed");
        Directory.CreateDirectory(crashDir);
        using var tone = new ToneSource("tone", new AudioFormat(48000, 2), 440);
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), TestSrcOnly, new[] { tone });
        var session = new RecordingSession(req, TestEnv.Log);
        await session.StartAsync();
        await Task.Delay(6500);
        string videoCopy = Path.Combine(crashDir, Path.GetFileName(session.TempPath));
        string audioCopy = Path.Combine(crashDir, Path.GetFileName(session.AudioTempPath));
        CopyShared(session.TempPath, videoCopy);
        CopyShared(session.AudioTempPath, audioCopy);
        var normal = await session.StopAsync();
        Check.True(normal.Success, normal.Message);

        Check.True(new FileInfo(videoCopy).Length > 1024, "映像の書きかけが空");
        Check.True(new FileInfo(audioCopy).Length > 1024, "音声の書きかけが空");
        var leftovers = RecordingFinisher.FindLeftovers(crashDir);
        Check.Equal(1, leftovers.Count);
        var result = await RecordingFinisher.RecoverAsync(TestEnv.Tools, leftovers[0], TestEnv.Log);
        Check.True(result.Success, result.Message);
        Console.WriteLine("           復旧: " + result.Info + (result.Warning == null ? "" : " / " + result.Warning));
        Check.True(result.Info!.Video != null && result.Info.Audio != null, "復旧したファイルに映像か音声が無い");
        Check.InRange(result.Info.Video!.Duration, 3.5, 7.0, "復旧できた映像の長さ");
        Check.InRange(result.Info.Audio!.Duration, 3.5, 7.0, "復旧できた音声の長さ");
        Check.False(File.Exists(videoCopy) || File.Exists(audioCopy), "復旧後に書きかけが残っている");
        short[] pcm = await TestEnv.DecodeAudioAsync(result.OutputPath!);
        Check.InRange(TestEnv.ToneLevel(pcm, 48000, 440, 48000, 48000), 0.4, 0.6, "復旧した音声の 440Hz の強さ");
    }

    private static void CopyShared(string source, string destination)
    {
        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    [Test("ffmpeg")]
    public static async Task Stop_IsIdempotent_And_FinishedFiresOnce()
    {
        string dir = TestEnv.NewDir("rec_stop_twice");
        var req = await TestEnv.RequestAsync(dir, CaptureTarget.ForMonitor(TestEnv.FakeMonitor()), TestSrcOnly);
        var session = new RecordingSession(req, TestEnv.Log);
        int finished = 0;
        int statsCount = 0;
        session.Finished += _ => Interlocked.Increment(ref finished);
        session.StatsUpdated += _ => Interlocked.Increment(ref statsCount);
        await session.StartAsync();
        Check.Equal(RecordingState.Recording, session.State);
        await Task.Delay(2500);
        Check.InRange(session.Elapsed.TotalSeconds, 2.0, 8.0);
        var t1 = session.StopAsync();
        var t2 = session.StopAsync();
        var r1 = await t1;
        var r2 = await t2;
        Check.True(ReferenceEquals(r1, r2), "2 回目の停止が別の結果を返した");
        Check.True(r1.Success, r1.Message);
        Check.Equal(1, finished);
        Check.True(statsCount >= 2, "進行状況の通知が来ていない");
        bool threw = false;
        try { await session.StartAsync(); } catch (InvalidOperationException) { threw = true; }
        Check.True(threw, "同じ録画を 2 回開始できてしまう");
    }

    [Test("ffmpeg")]
    public static async Task SelfTest_RunsEveryItem_OnThisMachine()
    {
        if (OperatingSystem.IsWindows()) Check.Skip("Windows では windows 分類の試験で実行する");
        string dir = TestEnv.NewDir("selftest");
        var monitor = new MonitorInfo { Handle = 1, DeviceName = "test", Bounds = new PixelRect(0, 0, 1280, 720), IsPrimary = true, AdapterIndex = 0, OutputIndex = 0 };
        var options = new SelfTestOptions
        {
            Tools = TestEnv.Tools,
            WorkDir = Path.Combine(dir, "work"),
            LogDir = Path.Combine(dir, "logs"),
            Monitors = new[] { monitor },
            SystemAudioFactory = () => new ToneSource("PC の音", new AudioFormat(48000, 2), 440),
            MicrophoneFactory = () => new ToneSource("マイク", new AudioFormat(44100, 1), 1000),
            RecordSeconds = 3,
            X11Display = Environment.GetEnvironmentVariable("DISPLAY") ?? ":99",
            AppVersion = "test",
            // 音ズレの測定: 測定のときだけ、仮想画面を点滅させる
            SyncTargetFactory = () =>
            {
                var flasher = SyncTests.StartFlasher(dir, Environment.GetEnvironmentVariable("DISPLAY") ?? ":99");
                return new SyncTarget
                {
                    Monitor = monitor,
                    Region = new PixelRect(0, 0, 320, 240),
                    OnDispose = () =>
                    {
                        try { flasher.Kill(true); } catch { /* 無視 */ }
                        flasher.Dispose();
                    },
                };
            },
        };
        var report = await SelfTest.RunAsync(options, TestEnv.Log);
        string text = report.ToText();
        await File.WriteAllTextAsync(Path.Combine(dir, "selftest.txt"), text);
        foreach (string line in text.Split('\n')) Console.WriteLine("           " + line.TrimEnd());
        Check.Equal(0, report.FailedCount);
        Check.True(report.OkCount >= 6, "成功した項目が少ない: " + report.Summary);
        Check.True(report.Items.Any(i => i.Name.Contains("x11grab") && i.Status == SelfTestStatus.Ok), "x11grab の項目が無い");
        Check.True(report.Items.Any(i => i.Name == "PC の音＋マイク" && i.Status == SelfTestStatus.Ok), "音声を混ぜる項目が無い");
        var sync = report.Items.FirstOrDefault(i => i.Name == "音ズレの測定（x11grab）");
        Check.True(sync != null && sync.Status == SelfTestStatus.Ok, "音ズレの測定の項目が無い、または失敗: " + sync?.Detail);
        Check.Contains("映像の遅れ 中央値", sync!.Detail);
    }
}
