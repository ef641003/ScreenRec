using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Recording;

namespace ScreenRec.Core.Diagnostics;

public enum SelfTestStatus { Ok, Failed, Skipped }

public sealed record SelfTestItem(string Name, SelfTestStatus Status, string Detail, string? FilePath = null);

/// <summary>動作チェックの結果。</summary>
public sealed class SelfTestReport
{
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public TimeSpan Duration { get; set; }
    public List<string> Environment { get; } = new();
    public List<SelfTestItem> Items { get; } = new();

    public int OkCount => Items.Count(i => i.Status == SelfTestStatus.Ok);
    public int FailedCount => Items.Count(i => i.Status == SelfTestStatus.Failed);
    public int SkippedCount => Items.Count(i => i.Status == SelfTestStatus.Skipped);
    public bool Passed => FailedCount == 0 && OkCount > 0;

    public string Summary => $"成功 {OkCount} / 失敗 {FailedCount} / 対象外 {SkippedCount}（所要 {Formatters.Duration(Duration)}）";

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ScreenRec 動作チェック  {StartedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("結果: " + Summary);
        sb.AppendLine();
        sb.AppendLine("[項目]");
        foreach (var item in Items)
        {
            string mark = item.Status switch { SelfTestStatus.Ok => "OK  ", SelfTestStatus.Failed => "NG  ", _ => "--  " };
            sb.AppendLine(mark + item.Name);
            foreach (string line in item.Detail.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                sb.AppendLine("      " + line.TrimEnd());
        }
        sb.AppendLine();
        sb.AppendLine("[環境]");
        foreach (string line in Environment) sb.AppendLine(line);
        return sb.ToString();
    }
}

/// <summary>音ズレの測定に使う「毎秒ちょうどに 0.1 秒だけ白く光る場所」。呼び出し側が画面に用意する。</summary>
public sealed class SyncTarget : IDisposable
{
    public required MonitorInfo Monitor { get; init; }
    /// <summary>光る場所（モニターの左上からの実ピクセル）。</summary>
    public required PixelRect Region { get; init; }
    public Action? OnDispose { get; init; }

    public void Dispose()
    {
        try { OnDispose?.Invoke(); } catch { /* 無視 */ }
    }
}

public sealed class SelfTestOptions
{
    public required FfmpegTools Tools { get; init; }
    /// <summary>チェック用の録画を置くフォルダー（毎回空にする）。</summary>
    public required string WorkDir { get; init; }
    public string LogDir { get; init; } = "";
    public required IReadOnlyList<MonitorInfo> Monitors { get; init; }
    /// <summary>ウィンドウ録画のチェックに使うウィンドウ（アプリ自身の画面など）。null ならその項目は対象外。</summary>
    public WindowInfo? Window { get; init; }
    /// <summary>PC の音の取り込み元を作る。使えなければ null を返す。</summary>
    public Func<IAudioCaptureSource?>? SystemAudioFactory { get; init; }
    public Func<IAudioCaptureSource?>? MicrophoneFactory { get; init; }
    /// <summary>試す取り込み方法。null なら、この PC で使えるものをすべて。</summary>
    public IReadOnlyList<CaptureBackend>? Backends { get; init; }
    /// <summary>音ズレの測定用の点滅を画面に出す。null なら測定しない。出せなければ null を返す。</summary>
    public Func<SyncTarget?>? SyncTargetFactory { get; init; }
    public double RecordSeconds { get; init; } = 4.0;
    public Action<string>? Progress { get; init; }
    public string AppVersion { get; init; } = "";
    public string X11Display { get; init; } = ":99";
}

/// <summary>
/// 動作チェック。この PC で実際に短い録画を何本か行い、取り込み方法・エンコーダー・音声ごとに結果を確かめる。
/// うまく録画できないときの切り分けと、ビルドの確認の両方に使う。
/// </summary>
public static class SelfTest
{
    public static string BackendName(CaptureBackend b) => b switch
    {
        CaptureBackend.DdaGrab => "ddagrab",
        CaptureBackend.GfxCapture => "gfxcapture",
        CaptureBackend.GdiGrab => "gdigrab",
        CaptureBackend.X11Grab => "x11grab",
        CaptureBackend.TestSrc => "テスト映像",
        _ => b.ToString(),
    };

    public static async Task<SelfTestReport> RunAsync(SelfTestOptions o, ILog log, CancellationToken ct = default)
    {
        var report = new SelfTestReport();
        var clock = Stopwatch.StartNew();
        try
        {
            await RunCoreAsync(o, report, log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            report.Items.Add(new SelfTestItem("動作チェック", SelfTestStatus.Failed, "途中で中止されました"));
        }
        catch (Exception ex)
        {
            log.Error("動作チェックで例外", ex);
            report.Items.Add(new SelfTestItem("動作チェック", SelfTestStatus.Failed, "途中で問題が起きました: " + ex.Message));
        }
        report.Duration = clock.Elapsed;
        log.Info("動作チェック終了: " + report.Summary);
        return report;
    }

    private static async Task RunCoreAsync(SelfTestOptions o, SelfTestReport report, ILog log, CancellationToken ct)
    {
        void Progress(string text)
        {
            log.Info("動作チェック: " + text);
            try { o.Progress?.Invoke(text); } catch { /* 無視 */ }
        }

        if (Directory.Exists(o.WorkDir))
        {
            try { Directory.Delete(o.WorkDir, true); } catch { /* 使用中のファイルは残す */ }
        }
        Directory.CreateDirectory(o.WorkDir);

        report.Environment.Add($"アプリ: ScreenRec {o.AppVersion}");
        report.Environment.Add($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        report.Environment.Add($"FFmpeg: {o.Tools.FfmpegPath}");

        Progress("FFmpeg の機能を確認しています");
        var caps = await FfmpegCapabilities.ProbeAsync(o.Tools.FfmpegPath, log, ct).ConfigureAwait(false);
        report.Environment.Add("  " + caps);
        Progress("エンコーダーを確認しています");
        var encoders = await EncoderProbe.ProbeAsync(o.Tools.FfmpegPath, caps, log, ct).ConfigureAwait(false);
        report.Environment.Add("使えるエンコーダー: " + (encoders.Count == 0 ? "なし" : string.Join(", ", encoders.Select(e => $"{e.FfmpegName}(v{e.Variant})"))));
        foreach (var m in o.Monitors) report.Environment.Add($"画面 {m.Index + 1}: {m}{(m.IsPrimary ? " [メイン]" : "")} {m.AdapterName}");
        if (o.Window != null) report.Environment.Add("ウィンドウ: " + o.Window);

        if (encoders.Count == 0)
        {
            report.Items.Add(new SelfTestItem("エンコーダー", SelfTestStatus.Failed, "使えるエンコーダーがありません（FFmpeg が動いていない可能性があります）"));
            return;
        }
        report.Items.Add(new SelfTestItem("エンコーダーの確認", SelfTestStatus.Ok, string.Join(" / ", encoders.Select(e => e.DisplayName))));

        var primary = o.Monitors.FirstOrDefault(m => m.IsPrimary) ?? o.Monitors.FirstOrDefault();
        if (primary == null)
        {
            report.Items.Add(new SelfTestItem("画面の一覧", SelfTestStatus.Failed, "画面が 1 つも見つかりません"));
            return;
        }

        var ctx = new Context(o, caps, encoders, log, report, Progress, ct);
        var monitorTarget = CaptureTarget.ForMonitor(primary);
        var backends = o.Backends ?? RecordingSession.AutoBackends(monitorTarget, caps, OperatingSystem.IsWindows());
        var size = primary.Bounds.ToEvenSize();

        // 1. 画面全体を、取り込み方法ごとに
        foreach (var backend in backends)
        {
            await ctx.RecordAsync($"画面全体（{BackendName(backend)}）", "monitor_" + backend, monitorTarget, new[] { backend }, encoders, 30,
                systemAudio: true, microphone: false, expectWidth: backend == CaptureBackend.TestSrc ? 0 : size.Width, expectHeight: backend == CaptureBackend.TestSrc ? 0 : size.Height).ConfigureAwait(false);
        }

        // 2. 範囲指定（画面の中央 640x360）
        if (primary.Bounds.Width >= 800 && primary.Bounds.Height >= 500)
        {
            var region = RegionMath.Normalize(new PixelRect((primary.Bounds.Width - 640) / 2, (primary.Bounds.Height - 360) / 2, 640, 360), primary.Bounds.Width, primary.Bounds.Height);
            var regionTarget = CaptureTarget.ForRegion(primary, region);
            foreach (var backend in backends.Where(b => b != CaptureBackend.TestSrc))
            {
                await ctx.RecordAsync($"範囲指定 640x360（{BackendName(backend)}）", "region_" + backend, regionTarget, new[] { backend }, encoders, 30,
                    systemAudio: false, microphone: false, expectWidth: 640, expectHeight: 360).ConfigureAwait(false);
            }
        }
        else
        {
            report.Items.Add(new SelfTestItem("範囲指定", SelfTestStatus.Skipped, "画面が小さいため対象外"));
        }

        // 3. ウィンドウ
        if (o.Window != null)
        {
            var winMonitor = o.Monitors.FirstOrDefault(m => !m.Bounds.Intersect(o.Window.Bounds).IsEmpty) ?? primary;
            var windowTarget = CaptureTarget.ForWindow(o.Window, winMonitor);
            var windowBackends = o.Backends ?? RecordingSession.AutoBackends(windowTarget, caps, OperatingSystem.IsWindows());
            foreach (var backend in windowBackends.Where(b => b != CaptureBackend.TestSrc))
            {
                await ctx.RecordAsync($"ウィンドウ（{BackendName(backend)}）", "window_" + backend, windowTarget, new[] { backend }, encoders, 30,
                    systemAudio: false, microphone: false, expectWidth: 0, expectHeight: 0).ConfigureAwait(false);
            }
        }
        else
        {
            report.Items.Add(new SelfTestItem("ウィンドウ", SelfTestStatus.Skipped, "対象のウィンドウがないため対象外"));
        }

        // 4. 2 番目以降のエンコーダー（1 番目は上の録画で使っている）
        foreach (var enc in encoders.Skip(1))
        {
            await ctx.RecordAsync($"エンコーダー {enc.FfmpegName}", "encoder_" + enc.Kind, monitorTarget, o.Backends, new[] { enc }, 30,
                systemAudio: false, microphone: false, expectWidth: 0, expectHeight: 0).ConfigureAwait(false);
        }

        // 5. 60fps
        await ctx.RecordAsync("画面全体 60fps", "monitor_60fps", monitorTarget, o.Backends, encoders, 60,
            systemAudio: true, microphone: false, expectWidth: 0, expectHeight: 0).ConfigureAwait(false);

        // 6. マイク、7. PC の音＋マイク
        if (o.MicrophoneFactory != null)
        {
            await ctx.RecordAsync("マイクだけ", "mic_only", monitorTarget, o.Backends, encoders, 30,
                systemAudio: false, microphone: true, expectWidth: 0, expectHeight: 0, requireAudio: true).ConfigureAwait(false);
            if (o.SystemAudioFactory != null)
            {
                await ctx.RecordAsync("PC の音＋マイク", "system_and_mic", monitorTarget, o.Backends, encoders, 30,
                    systemAudio: true, microphone: true, expectWidth: 0, expectHeight: 0, requireAudio: true).ConfigureAwait(false);
            }
        }
        else
        {
            report.Items.Add(new SelfTestItem("マイク", SelfTestStatus.Skipped, "マイクが指定されていないため対象外"));
        }

        // 8. 音ズレの測定（取り込み方法ごと）
        if (o.SyncTargetFactory != null)
        {
            await ctx.MeasureSyncAsync(o.SyncTargetFactory, backends).ConfigureAwait(false);
        }
    }

    private sealed class Context
    {
        private readonly SelfTestOptions _o;
        private readonly FfmpegCapabilities _caps;
        private readonly IReadOnlyList<EncoderChoice> _encoders;
        private readonly ILog _log;
        private readonly SelfTestReport _report;
        private readonly Action<string> _progress;
        private readonly CancellationToken _ct;
        private int _serial;

        public Context(SelfTestOptions o, FfmpegCapabilities caps, IReadOnlyList<EncoderChoice> encoders, ILog log, SelfTestReport report, Action<string> progress, CancellationToken ct)
        {
            _o = o;
            _caps = caps;
            _encoders = encoders;
            _log = log;
            _report = report;
            _progress = progress;
            _ct = ct;
        }

        public async Task RecordAsync(string name, string fileTag, CaptureTarget target, IReadOnlyList<CaptureBackend>? backends, IReadOnlyList<EncoderChoice> encoders,
            int fps, bool systemAudio, bool microphone, int expectWidth, int expectHeight, bool requireAudio = false)
        {
            _ct.ThrowIfCancellationRequested();
            _progress(name + " を録画しています");
            var sources = new List<IAudioCaptureSource>();
            var notes = new List<string>();
            SelfTestItem item;
            try
            {
                if (systemAudio)
                {
                    var s = TryCreate(_o.SystemAudioFactory, "PC の音", notes);
                    if (s != null) sources.Add(s);
                }
                if (microphone)
                {
                    var s = TryCreate(_o.MicrophoneFactory, "マイク", notes);
                    if (s != null) sources.Add(s);
                }
                if (requireAudio && sources.Count == 0)
                {
                    _report.Items.Add(new SelfTestItem(name, SelfTestStatus.Skipped, "音声の取り込み元を開けないため対象外\n" + string.Join("\n", notes)));
                    return;
                }

                var req = new RecordingRequest
                {
                    Tools = _o.Tools,
                    Caps = _caps,
                    Target = target,
                    Encoders = encoders,
                    Backends = backends,
                    Fps = fps,
                    AudioSources = sources,
                    OutputFolder = _o.WorkDir,
                    BaseName = $"check_{++_serial:00}_{fileTag}".ToLowerInvariant(),
                    LogDir = _o.LogDir,
                    MinFreeBytes = 100L * 1024 * 1024,
                    X11Display = _o.X11Display,
                    TestSrcWidth = 640,
                    TestSrcHeight = 360,
                };
                var session = new RecordingSession(req, _log);
                RecordingStats? last = null;
                session.StatsUpdated += s => last = s;
                await session.StartAsync(_ct).ConfigureAwait(false);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_o.RecordSeconds), _ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 中止されたときも、録画は止めてから抜ける
                    await session.StopAsync().ConfigureAwait(false);
                    throw;
                }
                float[] peaks = session.TakeAudioPeaks();
                var result = await session.StopAsync().ConfigureAwait(false);
                item = await EvaluateAsync(name, result, last, peaks, sources, fps, expectWidth, expectHeight, notes).ConfigureAwait(false);
            }
            catch (RecordingStartException ex)
            {
                item = new SelfTestItem(name, SelfTestStatus.Failed, "録画を開始できませんでした\n" + string.Join("\n", ex.Attempts.Count > 0 ? ex.Attempts : new[] { ex.Message }));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error("動作チェックの録画で例外: " + name, ex);
                item = new SelfTestItem(name, SelfTestStatus.Failed, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                foreach (var s in sources)
                {
                    try { s.Dispose(); } catch { /* 無視 */ }
                }
            }
            _report.Items.Add(item);
            _log.Info($"動作チェック [{item.Status}] {item.Name}: {item.Detail.Replace('\n', ' ')}");
        }

        /// <summary>
        /// 画面の点滅（毎秒ちょうど）と合成した合図の音（毎秒ちょうど、スピーカーからは出ない）を一緒に録画し、
        /// 映像が音声より何ミリ秒遅れて記録されるかを取り込み方法ごとに測る。
        /// </summary>
        public async Task MeasureSyncAsync(Func<SyncTarget?> factory, IReadOnlyList<CaptureBackend> backends)
        {
            const int fps = 60;
            const double seconds = 8.0;
            _ct.ThrowIfCancellationRequested();
            _progress("音ズレを測定しています");
            SyncTarget? target;
            try
            {
                target = factory();
            }
            catch (Exception ex)
            {
                _log.Error("音ズレの測定の準備で例外", ex);
                target = null;
            }
            if (target == null)
            {
                _report.Items.Add(new SelfTestItem("音ズレの測定", SelfTestStatus.Skipped, "測定用の点滅を画面に出せないため対象外"));
                return;
            }

            using (target)
            {
                await Task.Delay(1200, _ct).ConfigureAwait(false);
                var captureTarget = CaptureTarget.ForRegion(target.Monitor, RegionMath.Normalize(target.Region, target.Monitor.Bounds.Width, target.Monitor.Bounds.Height));
                foreach (var backend in backends.Where(b => b != CaptureBackend.TestSrc))
                {
                    _ct.ThrowIfCancellationRequested();
                    string name = $"音ズレの測定（{SelfTest.BackendName(backend)}）";
                    _progress(name);
                    SelfTestItem item;
                    using var beep = new ToneSource("合図の音", new AudioFormat(48000, 2), 1000, beepOnUtcSeconds: true, amplitude: 0.8f);
                    try
                    {
                        var req = new RecordingRequest
                        {
                            Tools = _o.Tools,
                            Caps = _caps,
                            Target = captureTarget,
                            Encoders = _encoders,
                            Backends = new[] { backend },
                            Fps = fps,
                            AudioSources = new IAudioCaptureSource[] { beep },
                            OutputFolder = _o.WorkDir,
                            BaseName = $"check_{++_serial:00}_sync_{backend}".ToLowerInvariant(),
                            LogDir = _o.LogDir,
                            MinFreeBytes = 100L * 1024 * 1024,
                            X11Display = _o.X11Display,
                        };
                        var session = new RecordingSession(req, _log);
                        await session.StartAsync(_ct).ConfigureAwait(false);
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(seconds), _ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // 中止されたときも、録画は止めてから抜ける
                            await session.StopAsync().ConfigureAwait(false);
                            throw;
                        }
                        var result = await session.StopAsync().ConfigureAwait(false);
                        if (!result.Success || result.FilePath == null)
                        {
                            item = new SelfTestItem(name, SelfTestStatus.Failed, "録画を保存できませんでした: " + result.Message);
                        }
                        else
                        {
                            double[] brightness = await MediaAnalysis.FrameBrightnessAsync(_o.Tools, result.FilePath, _ct).ConfigureAwait(false);
                            short[] pcm = await MediaAnalysis.DecodeAudioAsync(_o.Tools, result.FilePath, _ct).ConfigureAwait(false);
                            var video = MediaAnalysis.VideoOnsets(brightness, fps);
                            var audio = MediaAnalysis.AudioOnsets(pcm, 48000);
                            var sync = MediaAnalysis.MeasureSync(video, audio, 4);
                            string how = $"{SelfTest.BackendName(result.Backend)} + {result.Encoder?.FfmpegName} / {fps}fps / 点滅 {video.Count} 回・音 {audio.Count} 回";
                            if (sync == null)
                            {
                                item = new SelfTestItem(name, SelfTestStatus.Failed, "点滅と音の対応が取れず、測定できませんでした\n" + how, result.FilePath);
                            }
                            else
                            {
                                // 点滅を画面に出す側の遅れ（画面の更新 1〜2 回ぶん）と 1 コマぶんの刻みがあるので、数十ミリ秒の遅れは正常
                                bool ok = sync.MedianSeconds >= -0.060 && sync.MedianSeconds <= 0.120;
                                string detail = sync + "\n" + how;
                                if (!ok) detail += "\n問題: ずれが大きすぎます（目安は −60〜+120 ms）";
                                item = new SelfTestItem(name, ok ? SelfTestStatus.Ok : SelfTestStatus.Failed, detail, result.FilePath);
                            }
                        }
                    }
                    catch (RecordingStartException ex)
                    {
                        item = new SelfTestItem(name, SelfTestStatus.Failed, "録画を開始できませんでした\n" + string.Join("\n", ex.Attempts.Count > 0 ? ex.Attempts : new[] { ex.Message }));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log.Error("音ズレの測定で例外: " + name, ex);
                        item = new SelfTestItem(name, SelfTestStatus.Failed, ex.GetType().Name + ": " + ex.Message);
                    }
                    _report.Items.Add(item);
                    _log.Info($"動作チェック [{item.Status}] {item.Name}: {item.Detail.Replace('\n', ' ')}");
                }
            }
        }

        private IAudioCaptureSource? TryCreate(Func<IAudioCaptureSource?>? factory, string label, List<string> notes)
        {
            if (factory == null)
            {
                notes.Add(label + ": 指定なし");
                return null;
            }
            try
            {
                var s = factory();
                if (s == null) notes.Add(label + ": 使える機器がありません");
                return s;
            }
            catch (Exception ex)
            {
                _log.Error(label + " を開けませんでした", ex);
                notes.Add($"{label}: 開けませんでした（{ex.Message}）");
                return null;
            }
        }

        private async Task<SelfTestItem> EvaluateAsync(string name, RecordingResult result, RecordingStats? last, float[] peaks, List<IAudioCaptureSource> sources,
            int fps, int expectWidth, int expectHeight, List<string> notes)
        {
            if (!result.Success || result.FilePath == null || result.Info?.Video == null)
            {
                return new SelfTestItem(name, SelfTestStatus.Failed, "録画を保存できませんでした: " + result.Message + "\n" + string.Join("\n", result.Warnings), result.TempPath);
            }

            var problems = new List<string>();
            var v = result.Info.Video;
            var a = result.Info.Audio;
            var lines = new List<string>
            {
                $"{v.Width}x{v.Height} {v.AvgFps:0.##}fps {v.Duration:0.00}秒 {Formatters.Bytes(result.Info.SizeBytes)} / {SelfTest.BackendName(result.Backend)} + {result.Encoder?.FfmpegName}",
            };

            if (expectWidth > 0 && (v.Width != expectWidth || v.Height != expectHeight))
                problems.Add($"大きさが違います（期待 {expectWidth}x{expectHeight}、実際 {v.Width}x{v.Height}）");
            if (Math.Abs(v.AvgFps - fps) > fps * 0.05)
                problems.Add($"フレームレートが違います（期待 {fps}、実際 {v.AvgFps:0.##}）");
            double expected = result.Elapsed.TotalSeconds;
            if (v.Duration < expected - 1.0 || v.Duration > expected + 1.0)
                problems.Add($"長さが違います（録画時間 {expected:0.00}秒、ファイル {v.Duration:0.00}秒）");
            if (Math.Abs(v.StartTime) > 0.05)
                problems.Add($"映像の開始位置が 0 ではありません（{v.StartTime:0.000}秒）");
            if (last != null)
            {
                lines.Add($"コマ: 書き出し {last.Frames} / 複製 {last.DupFrames} / 欠落 {last.DropFrames}");
            }

            if (sources.Count > 0)
            {
                if (a == null)
                {
                    problems.Add("音声が入っていません");
                }
                else
                {
                    var sb = new StringBuilder($"音声: {a.Codec} {a.SampleRate}Hz {a.Channels}ch {a.Duration:0.00}秒");
                    for (int i = 0; i < sources.Count && i < peaks.Length; i++)
                        sb.Append($" / {sources[i].Name} {sources[i].Format} 最大音量 {peaks[i]:0.000}");
                    lines.Add(sb.ToString());
                    if (Math.Abs(a.StartTime) > 0.05) problems.Add($"音声の開始位置が 0 ではありません（{a.StartTime:0.000}秒）");
                    if (Math.Abs(a.Duration - v.Duration) > 0.5) problems.Add($"映像と音声の長さが違います（映像 {v.Duration:0.00}秒、音声 {a.Duration:0.00}秒）");
                }
                for (int i = 0; i < result.AudioStats.Count; i++) lines.Add($"  {sources[i].Name}: {result.AudioStats[i]}");
            }
            else if (a != null)
            {
                problems.Add("音声なしのはずが、音声が入っています");
            }

            var stats = await MediaAnalysis.FrameStatsAsync(_o.Tools, result.FilePath, Math.Max(0.5, v.Duration / 2), _ct).ConfigureAwait(false);
            if (stats == null)
            {
                problems.Add("映像を読み出せません");
            }
            else
            {
                lines.Add($"画面の明るさ: 平均 {stats.Value.Mean:0.0} / ばらつき {stats.Value.StdDev:0.0}");
                if (stats.Value.Mean < 2 && stats.Value.StdDev < 1) problems.Add("画面が真っ黒です");
            }

            lines.AddRange(notes);
            foreach (string w in result.Warnings) lines.Add("注意: " + w);
            foreach (string p in problems) lines.Add("問題: " + p);
            return new SelfTestItem(name, problems.Count == 0 ? SelfTestStatus.Ok : SelfTestStatus.Failed, string.Join("\n", lines), result.FilePath);
        }
    }
}
