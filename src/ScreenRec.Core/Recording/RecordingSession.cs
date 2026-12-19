using System.Diagnostics;
using System.Text;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Ffmpeg;

namespace ScreenRec.Core.Recording;

public enum RecordingState { Idle, Starting, Recording, Stopping, Finalizing, Completed, Failed }

public enum StopReason { User, SourceEnded, FfmpegFailed, DiskFull }

/// <summary>1 回の録画に必要な指定。</summary>
public sealed class RecordingRequest
{
    public required FfmpegTools Tools { get; init; }
    public required FfmpegCapabilities Caps { get; init; }
    public required CaptureTarget Target { get; init; }

    /// <summary>使えるエンコーダー（先頭が第一候補）。</summary>
    public required IReadOnlyList<EncoderChoice> Encoders { get; init; }

    /// <summary>取り込み方法の候補。null なら自動。</summary>
    public IReadOnlyList<CaptureBackend>? Backends { get; init; }

    public int Fps { get; init; } = 30;
    public QualityLevel Quality { get; init; } = QualityLevel.Standard;
    public OutputSizeLimit SizeLimit { get; init; } = OutputSizeLimit.Source;
    public bool CaptureCursor { get; init; } = true;

    public IReadOnlyList<IAudioCaptureSource> AudioSources { get; init; } = Array.Empty<IAudioCaptureSource>();
    public IReadOnlyList<float>? AudioGains { get; init; }

    /// <summary>音ズレの補正（ミリ秒）。正の値で音声を遅らせる。</summary>
    public int AudioOffsetMs { get; init; }

    public required string OutputFolder { get; init; }
    public string? BaseName { get; init; }
    public string LogDir { get; init; } = "";

    /// <summary>空き容量がこれを下回ったら自動で停止する。</summary>
    public long MinFreeBytes { get; init; } = 300L * 1024 * 1024;

    /// <summary>取り込みの遅れを吸収する余裕（秒）。</summary>
    public double PumpLatencySeconds { get; init; } = 0.15;

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);

    // 試験用
    public string X11Display { get; init; } = ":99";
    public int TestSrcWidth { get; init; } = 640;
    public int TestSrcHeight { get; init; } = 360;
}

public sealed record RecordingStats(TimeSpan Elapsed, long Frames, double Fps, long SizeBytes, long DupFrames, long DropFrames);

public sealed class RecordingResult
{
    public bool Success { get; init; }
    public StopReason Reason { get; init; }
    /// <summary>仕上がった MP4。</summary>
    public string? FilePath { get; init; }
    /// <summary>仕上げに失敗したときに残した録画中のファイル。</summary>
    public string? TempPath { get; init; }
    public MediaInfo? Info { get; init; }
    public string Message { get; init; } = "";
    public CaptureBackend Backend { get; init; }
    public EncoderChoice? Encoder { get; init; }
    public TimeSpan Elapsed { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public string? FfmpegLogPath { get; init; }
    public IReadOnlyList<AudioTimelineStats> AudioStats { get; init; } = Array.Empty<AudioTimelineStats>();
}

public sealed class RecordingStartException : Exception
{
    public IReadOnlyList<string> Attempts { get; }

    public RecordingStartException(string message, IReadOnlyList<string> attempts) : base(message)
    {
        Attempts = attempts;
    }
}

/// <summary>
/// 録画 1 回ぶんの進行役。映像用と音声用の FFmpeg を起動し、音声をパイプで送り、停止時に 1 本の MP4 へ仕上げる。
/// 取り込み方法やエンコーダーで起動に失敗したら、次の候補で自動的にやり直す。
/// </summary>
public sealed class RecordingSession
{
    private sealed class FfmpegProc
    {
        public required Process Process;
        public required string Name;
        public readonly Queue<string> ErrTail = new();
        public volatile ProgressSnapshot? LastProgress;
        public Thread? OutReader;
        public Thread? ErrReader;

        /// <summary>出力の読み取りが終わるのを待つ（プロセスの終了後に呼ぶ）。</summary>
        public void JoinReaders(int milliseconds)
        {
            try { OutReader?.Join(milliseconds); } catch { /* 無視 */ }
            try { ErrReader?.Join(milliseconds); } catch { /* 無視 */ }
        }

        public string Tail(int lines)
        {
            lock (ErrTail) return string.Join(" / ", ErrTail.TakeLast(lines));
        }
    }

    private sealed class Attempt
    {
        public CaptureBackend Backend;
        public EncoderChoice Encoder = null!;
        public long ClockStartTimestamp;
        public double EpochT0;
        public AudioTimeline[] Timelines = Array.Empty<AudioTimeline>();
        public IPipeEndpoint?[] Pipes = Array.Empty<IPipeEndpoint?>();
        public AudioPipeWriter?[] Writers = Array.Empty<AudioPipeWriter?>();
        public Thread?[] PumpThreads = Array.Empty<Thread?>();
        public readonly CancellationTokenSource Cts = new();
        public FfmpegProc? Video;
        public FfmpegProc? Audio;
        public readonly TaskCompletionSource<bool> FirstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public double ElapsedSeconds => (Stopwatch.GetTimestamp() - ClockStartTimestamp) / (double)Stopwatch.Frequency;
    }

    private readonly RecordingRequest _req;
    private readonly ILog _log;
    private readonly object _gate = new();
    private readonly float[] _gains;
    private readonly AudioPacketHandler?[] _handlers;
    private readonly List<string> _warnings = new();
    private Attempt? _attempt;
    private Task<RecordingResult>? _stopTask;
    private CancellationTokenSource? _monitorCts;
    private StreamWriter? _ffmpegLog;
    private string _finalPath = "";
    private string _videoTemp = "";
    private string _audioTemp = "";
    private string? _ffmpegLogPath;
    private volatile RecordingState _state = RecordingState.Idle;

    public RecordingState State => _state;
    public CaptureBackend ActiveBackend { get; private set; }
    public EncoderChoice? ActiveEncoder { get; private set; }
    /// <summary>仕上がりのファイル名（録画開始時に決まる）。</summary>
    public string OutputPath => _finalPath;
    /// <summary>録画中に書いている映像のファイル。</summary>
    public string TempPath => _videoTemp;
    public string AudioTempPath => _audioTemp;

    public event Action<RecordingStats>? StatsUpdated;
    /// <summary>録画が終わったとき（手動の停止でも、自動の停止でも）に 1 回だけ呼ばれる。</summary>
    public event Action<RecordingResult>? Finished;

    public RecordingSession(RecordingRequest request, ILog log)
    {
        _req = request;
        _log = log;
        int n = request.AudioSources.Count;
        if (n > 2) throw new ArgumentException("音声入力は 2 本までです", nameof(request));
        _gains = new float[n];
        _handlers = new AudioPacketHandler?[n];
        for (int i = 0; i < n; i++)
            _gains[i] = request.AudioGains != null && i < request.AudioGains.Count ? request.AudioGains[i] : 1f;
    }

    public TimeSpan Elapsed
    {
        get
        {
            var at = Volatile.Read(ref _attempt);
            return at == null ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, at.ElapsedSeconds));
        }
    }

    public void SetGain(int sourceIndex, float gain)
    {
        if (sourceIndex >= 0 && sourceIndex < _gains.Length) Volatile.Write(ref _gains[sourceIndex], gain);
    }

    /// <summary>各音声入力の、前回の呼び出し以降の最大振幅。レベル表示用。</summary>
    public float[] TakeAudioPeaks()
    {
        var at = Volatile.Read(ref _attempt);
        if (at == null) return new float[_gains.Length];
        var peaks = new float[at.Timelines.Length];
        for (int i = 0; i < peaks.Length; i++) peaks[i] = at.Timelines[i].TakePeak();
        return peaks;
    }

    /// <summary>取り込み方法の自動選択（優先順）。</summary>
    public static List<CaptureBackend> AutoBackends(CaptureTarget target, FfmpegCapabilities caps, bool windows)
    {
        var list = new List<CaptureBackend>();
        bool hasMonitor = target.Monitor != null;
        if (windows)
        {
            if (target.Kind == CaptureKind.Window)
            {
                if (caps.HasGfxCapture && target.Window != null) list.Add(CaptureBackend.GfxCapture);
                if (caps.HasDdaGrab && hasMonitor) list.Add(CaptureBackend.DdaGrab);
                if (caps.HasGdiGrab) list.Add(CaptureBackend.GdiGrab);
            }
            else
            {
                if (caps.HasDdaGrab && hasMonitor) list.Add(CaptureBackend.DdaGrab);
                if (caps.HasGfxCapture && hasMonitor && target.Monitor!.Handle != 0) list.Add(CaptureBackend.GfxCapture);
                if (caps.HasGdiGrab && hasMonitor) list.Add(CaptureBackend.GdiGrab);
            }
        }
        else
        {
            if (caps.HasX11Grab && hasMonitor) list.Add(CaptureBackend.X11Grab);
            list.Add(CaptureBackend.TestSrc);
        }
        return list;
    }

    /// <summary>試す順番（取り込み方法 × エンコーダー）。第一候補で駄目なら CPU エンコードでもう一度試す。</summary>
    internal static List<(CaptureBackend Backend, EncoderChoice Encoder)> BuildCandidates(IReadOnlyList<CaptureBackend> backends, IReadOnlyList<EncoderChoice> encoders)
    {
        var list = new List<(CaptureBackend, EncoderChoice)>();
        if (encoders.Count == 0) return list;
        var primary = encoders[0];
        var x264 = encoders.FirstOrDefault(e => e.Kind == VideoEncoderKind.X264);
        foreach (var b in backends)
        {
            list.Add((b, primary));
            if (x264 != null && x264.Kind != primary.Kind) list.Add((b, x264));
        }
        return list;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_state != RecordingState.Idle) throw new InvalidOperationException("この録画はすでに開始されています");
            _state = RecordingState.Starting;
        }

        var failures = new List<string>();
        bool sourcesStarted = false;
        try
        {
            if (_req.Encoders.Count == 0) throw new RecordingStartException("使えるエンコーダーがありません", failures);

            Directory.CreateDirectory(_req.OutputFolder);
            string baseName = _req.BaseName ?? FileNames.NewRecordingBaseName(DateTime.Now);
            _finalPath = FileNames.MakeUnique(Path.Combine(_req.OutputFolder, baseName + ".mp4"));
            _videoTemp = Path.Combine(_req.OutputFolder, Path.GetFileNameWithoutExtension(_finalPath) + FileNames.TempSuffix);
            _audioTemp = FileNames.AudioTempFor(_videoTemp);
            TryDelete(_videoTemp);
            TryDelete(_audioTemp);
            OpenFfmpegLog(Path.GetFileNameWithoutExtension(_finalPath));

            long? free = DiskSpace.GetFreeBytes(_req.OutputFolder);
            if (free != null && free.Value < _req.MinFreeBytes)
                throw new RecordingStartException($"保存先の空き容量が足りません（残り {Formatters.Bytes(free.Value)}）", failures);

            // 音声の取り込みを先に始めておく（機器の立ち上がり待ちを録画の外に出す）
            for (int i = 0; i < _req.AudioSources.Count; i++)
            {
                int index = i;
                _handlers[i] = (samples, ts) => OnPacket(index, samples, ts);
                _req.AudioSources[i].PacketAvailable += _handlers[i];
            }
            sourcesStarted = true;
            foreach (var src in _req.AudioSources) src.Start();

            var backends = _req.Backends ?? AutoBackends(_req.Target, _req.Caps, OperatingSystem.IsWindows());
            var candidates = BuildCandidates(backends, _req.Encoders);
            if (candidates.Count == 0) throw new RecordingStartException("この環境で使える取り込み方法がありません", failures);

            Attempt? started = null;
            foreach (var (backend, encoder) in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    started = await TryStartAsync(backend, encoder, ct).ConfigureAwait(false);
                    break;
                }
                catch (AttemptFailedException ex)
                {
                    failures.Add(ex.Message);
                    _log.Warn("録画の開始に失敗（次の候補を試します）: " + ex.Message);
                }
            }

            if (started == null)
                throw new RecordingStartException("録画を開始できませんでした。" + Environment.NewLine + string.Join(Environment.NewLine, failures), failures);

            if (failures.Count > 0) _warnings.Add("第一候補では開始できなかったため、別の方法で録画しました: " + string.Join(" / ", failures));
            ActiveBackend = started.Backend;
            ActiveEncoder = started.Encoder;
            _log.Info($"録画開始: {_req.Target.Describe()} / {started.Backend} / {started.Encoder.FfmpegName} / {_req.Fps}fps → {_finalPath}");

            _monitorCts = new CancellationTokenSource();
            lock (_gate) _state = RecordingState.Recording;
            var monitorToken = _monitorCts.Token;
            _ = Task.Run(() => MonitorAsync(started, monitorToken));
        }
        catch
        {
            if (sourcesStarted) StopSources();
            CloseFfmpegLog();
            TryDelete(_videoTemp);
            TryDelete(_audioTemp);
            lock (_gate) _state = RecordingState.Failed;
            throw;
        }
    }

    private sealed class AttemptFailedException : Exception
    {
        public AttemptFailedException(string message) : base(message) { }
    }

    private FfmpegProc StartFfmpeg(string name, List<string> args, Action<FfmpegProc, ProgressSnapshot> onProgress)
    {
        string commandLine = ProcessRunner.Describe(_req.Tools.FfmpegPath, args);
        _log.Info($"FFmpeg を起動（{name}）: {commandLine}");
        WriteFfmpegLog($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {name} ====");
        WriteFfmpegLog(commandLine);

        var p = new Process { StartInfo = ProcessRunner.CreateStartInfo(_req.Tools.FfmpegPath, args), EnableRaisingEvents = true };
        var proc = new FfmpegProc { Process = p, Name = name };
        var parser = new ProgressParser();
        p.Start();
        // 出力は専用のスレッドで読む（ProcessRunner.StartLineReader の説明を参照）
        proc.OutReader = ProcessRunner.StartLineReader(p.StandardOutput, line =>
        {
            var snap = parser.Feed(line);
            if (snap == null) return;
            proc.LastProgress = snap;
            onProgress(proc, snap);
        }, "ffmpeg stdout " + name);
        proc.ErrReader = ProcessRunner.StartLineReader(p.StandardError, line =>
        {
            lock (proc.ErrTail)
            {
                proc.ErrTail.Enqueue(line);
                while (proc.ErrTail.Count > 40) proc.ErrTail.Dequeue();
            }
            WriteFfmpegLog($"{DateTime.Now:HH:mm:ss.fff} [{name}] {line}");
        }, "ffmpeg stderr " + name);
        return proc;
    }

    private async Task<Attempt> TryStartAsync(CaptureBackend backend, EncoderChoice encoder, CancellationToken ct)
    {
        var at = new Attempt { Backend = backend, Encoder = encoder };
        int n = _req.AudioSources.Count;
        at.Timelines = new AudioTimeline[n];
        at.Pipes = new IPipeEndpoint?[n];
        at.Writers = new AudioPipeWriter?[n];
        at.PumpThreads = new Thread?[n];
        string id = $"screenrec_{Environment.ProcessId}_{Guid.NewGuid():N}";
        bool ok = false;
        try
        {
            var inputs = new List<AudioPipeInput>();
            for (int i = 0; i < n; i++)
            {
                var fmt = _req.AudioSources[i].Format;
                at.Timelines[i] = new AudioTimeline(fmt.SampleRate, fmt.Channels);
                var pipe = PipeFactory.Create($"{id}_{i}");
                at.Pipes[i] = pipe;
                inputs.Add(new AudioPipeInput(pipe.FfmpegPath, fmt.SampleRate, fmt.Channels));
            }

            // 時刻の原点。ここから先に届いた音声と映像は、すべてこの時刻からの経過で並べる
            at.ClockStartTimestamp = Stopwatch.GetTimestamp();
            at.EpochT0 = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
            Volatile.Write(ref _attempt, at);

            if (n > 0)
            {
                at.Audio = StartFfmpeg("音声", RecordCommandBuilder.BuildAudio(inputs, _audioTemp), (_, _) => { });
                double offsetSeconds = _req.AudioOffsetMs / 1000.0;
                for (int i = 0; i < n; i++)
                {
                    var pipe = at.Pipes[i]!;
                    var writer = new AudioPipeWriter(at.Timelines[i], () => at.ElapsedSeconds, _req.PumpLatencySeconds, offsetSeconds, _log, _req.AudioSources[i].Name);
                    at.Writers[i] = writer;
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            Stream s = pipe.WaitForReaderAsync(at.Cts.Token).GetAwaiter().GetResult();
                            writer.Run(s, at.Cts.Token);
                        }
                        catch (OperationCanceledException) { }
                        catch (ObjectDisposedException) { }
                        catch (Exception ex)
                        {
                            _log.Error("音声パイプの準備に失敗しました", ex);
                        }
                    })
                    { IsBackground = true, Name = "AudioPipe " + _req.AudioSources[i].Name };
                    at.PumpThreads[i] = thread;
                    thread.Start();
                }
            }

            var plan = new RecordPlan
            {
                Backend = backend,
                Target = _req.Target,
                Fps = _req.Fps,
                CaptureCursor = _req.CaptureCursor,
                Encoder = encoder,
                Quality = _req.Quality,
                SizeLimit = _req.SizeLimit,
                EpochT0 = at.EpochT0,
                OutputPath = _videoTemp,
                GfxDupFrames = _req.Caps.GfxCaptureHasDupFrames,
                X11Display = _req.X11Display,
                TestSrcWidth = _req.TestSrcWidth,
                TestSrcHeight = _req.TestSrcHeight,
            };
            at.Video = StartFfmpeg($"映像 {backend} / {encoder.FfmpegName} v{encoder.Variant}", RecordCommandBuilder.BuildVideo(plan), (_, snap) => OnVideoProgress(at, snap));

            Task videoExit = at.Video.Process.WaitForExitAsync(CancellationToken.None);
            Task audioExit = at.Audio != null ? at.Audio.Process.WaitForExitAsync(CancellationToken.None) : Task.Delay(Timeout.Infinite, at.Cts.Token);
            Task timeout = Task.Delay(_req.StartTimeout, ct);
            Task first = await Task.WhenAny(at.FirstFrame.Task, videoExit, audioExit, timeout).ConfigureAwait(false);
            if (first == at.FirstFrame.Task)
            {
                ok = true;
                return at;
            }

            ct.ThrowIfCancellationRequested();
            string reason;
            // 終了したプロセスの出力を読み切ってから、理由の文を作る
            if (first == videoExit) at.Video.JoinReaders(500);
            else if (first == audioExit) at.Audio?.JoinReaders(500);
            if (first == videoExit)
                reason = $"FFmpeg（映像）が終了しました（コード {SafeExitCode(at.Video.Process)}）。{at.Video.Tail(3)}";
            else if (first == audioExit && at.Audio != null)
                reason = $"FFmpeg（音声）が終了しました（コード {SafeExitCode(at.Audio.Process)}）。{at.Audio.Tail(3)}";
            else
                reason = $"{_req.StartTimeout.TotalSeconds:0} 秒待っても録画が始まりませんでした。{at.Video.Tail(3)}";
            throw new AttemptFailedException($"{backend} + {encoder.FfmpegName}: {reason}");
        }
        finally
        {
            if (!ok)
            {
                Volatile.Write(ref _attempt, null);
                KillAndRelease(at);
                TryDelete(_videoTemp);
                TryDelete(_audioTemp);
            }
        }
    }

    private void OnPacket(int index, ReadOnlySpan<float> samples, long timestamp)
    {
        var at = Volatile.Read(ref _attempt);
        if (at == null || index >= at.Timelines.Length) return;
        var timeline = at.Timelines[index];
        if (timeline == null) return;
        double t = (timestamp - at.ClockStartTimestamp) / (double)Stopwatch.Frequency;
        if (t < 0) return; // T0 より前に届いた音は使わない
        timeline.Write(samples, t, Volatile.Read(ref _gains[index]));
    }

    private void OnVideoProgress(Attempt at, ProgressSnapshot snap)
    {
        if (snap.Frame > 0) at.FirstFrame.TrySetResult(true);
        if (_state == RecordingState.Recording && ReferenceEquals(Volatile.Read(ref _attempt), at))
        {
            try
            {
                long size = snap.TotalSize + (at.Audio?.LastProgress?.TotalSize ?? 0);
                StatsUpdated?.Invoke(new RecordingStats(TimeSpan.FromSeconds(Math.Max(0, at.ElapsedSeconds)), snap.Frame, snap.Fps, size, snap.DupFrames, snap.DropFrames));
            }
            catch (Exception ex)
            {
                _log.Error("進行状況の通知で例外", ex);
            }
        }
    }

    private async Task MonitorAsync(Attempt at, CancellationToken ct)
    {
        try
        {
            Task videoExit = at.Video!.Process.WaitForExitAsync(ct);
            Task? audioExit = at.Audio?.Process.WaitForExitAsync(ct);
            bool audioReported = false;
            while (!ct.IsCancellationRequested)
            {
                Task tick = Task.Delay(TimeSpan.FromSeconds(3), ct);
                var waits = new List<Task> { videoExit, tick };
                if (audioExit != null && !audioReported) waits.Add(audioExit);
                Task done = await Task.WhenAny(waits).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                if (done == videoExit)
                {
                    at.Video.JoinReaders(500);
                    int code = SafeExitCode(at.Video.Process);
                    _log.Warn($"FFmpeg（映像）が録画中に終了しました（コード {code}）: {at.Video.Tail(3)}");
                    _ = StopAsync(code == 0 ? StopReason.SourceEnded : StopReason.FfmpegFailed);
                    return;
                }
                if (audioExit != null && done == audioExit)
                {
                    audioReported = true;
                    at.Audio!.JoinReaders(500);
                    _log.Warn($"FFmpeg（音声）が録画中に終了しました（コード {SafeExitCode(at.Audio!.Process)}）: {at.Audio.Tail(3)}");
                    _warnings.Add("音声の録音が途中で止まりました。映像は最後まで録画しています");
                    continue;
                }
                long? free = DiskSpace.GetFreeBytes(_req.OutputFolder);
                if (free != null && free.Value < _req.MinFreeBytes)
                {
                    _log.Warn($"空き容量が少ないため録画を停止します（残り {Formatters.Bytes(free.Value)}）");
                    _ = StopAsync(StopReason.DiskFull);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Error("録画の監視で例外", ex);
        }
    }

    /// <summary>録画を止めて MP4 に仕上げる。何度呼んでも同じ結果を返す。</summary>
    public Task<RecordingResult> StopAsync(StopReason reason = StopReason.User)
    {
        lock (_gate)
        {
            if (_stopTask != null) return _stopTask;
            if (_state != RecordingState.Recording)
            {
                return Task.FromResult(new RecordingResult { Success = false, Reason = reason, Message = "録画中ではありません" });
            }
            _state = RecordingState.Stopping;
            _stopTask = Task.Run(() => StopCoreAsync(reason));
            return _stopTask;
        }
    }

    private async Task<RecordingResult> StopCoreAsync(StopReason reason)
    {
        var at = Volatile.Read(ref _attempt)!;
        RecordingResult result;
        try
        {
            _monitorCts?.Cancel();
            TimeSpan elapsed = TimeSpan.FromSeconds(Math.Max(0, at.ElapsedSeconds));

            // 映像: q を送ると、FFmpeg は書きかけを確定して終わる
            SendQuit(at.Video);

            // 音声: 止めた時刻ぶんまで書き終えてから、パイプを閉じて終わりを知らせる
            if (at.Audio != null)
            {
                foreach (var w in at.Writers) w?.RequestStopAt(elapsed.TotalSeconds);
                var deadline = DateTime.UtcNow.AddSeconds(AudioPipeWriter.StopGraceSeconds + 1.5);
                foreach (var t in at.PumpThreads)
                {
                    int wait = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                    try { t?.Join(wait); } catch { /* 無視 */ }
                }
            }
            StopPumps(at);
            SendQuit(at.Audio);

            int videoCode = await WaitOrKillAsync(at.Video, TimeSpan.FromSeconds(20), "映像").ConfigureAwait(false);
            if (at.Audio != null) await WaitOrKillAsync(at.Audio, TimeSpan.FromSeconds(15), "音声").ConfigureAwait(false);

            var audioStats = at.Timelines.Select(t => t.GetStats()).ToList();
            for (int i = 0; i < audioStats.Count; i++)
                _log.Info($"音声 {_req.AudioSources[i].Name}: {audioStats[i]} written={at.Writers[i]?.FramesWritten}");
            string errTail = at.Video?.Tail(5) ?? "";

            KillAndRelease(at);
            StopSources();
            CloseFfmpegLog();

            lock (_gate) _state = RecordingState.Finalizing;
            if (videoCode != 0 && reason == StopReason.FfmpegFailed)
                _warnings.Add("FFmpeg が途中で止まりました。止まる直前までを保存しています");

            var fin = await RecordingFinisher.FinishAsync(_req.Tools, _videoTemp, _req.AudioSources.Count > 0 ? _audioTemp : null, _finalPath, _log).ConfigureAwait(false);
            if (fin.Warning != null) _warnings.Add(fin.Warning);
            result = new RecordingResult
            {
                Success = fin.Success,
                Reason = reason,
                FilePath = fin.Success ? _finalPath : null,
                TempPath = !fin.Success && File.Exists(_videoTemp) ? _videoTemp : null,
                Info = fin.Info,
                Message = fin.Success ? "" : fin.Message + (errTail.Length > 0 ? Environment.NewLine + errTail : ""),
                Backend = at.Backend,
                Encoder = at.Encoder,
                Elapsed = elapsed,
                Warnings = _warnings.ToList(),
                FfmpegLogPath = _ffmpegLogPath,
                AudioStats = audioStats,
            };
        }
        catch (Exception ex)
        {
            _log.Error("録画の停止処理で例外", ex);
            KillAndRelease(at);
            result = new RecordingResult
            {
                Success = false,
                Reason = reason,
                TempPath = File.Exists(_videoTemp) ? _videoTemp : null,
                Message = "録画の停止処理で問題が起きました: " + ex.Message,
                Backend = at.Backend,
                Encoder = at.Encoder,
                Warnings = _warnings.ToList(),
                FfmpegLogPath = _ffmpegLogPath,
            };
        }

        lock (_gate) _state = result.Success ? RecordingState.Completed : RecordingState.Failed;
        _log.Info(result.Success
            ? $"録画完了: {result.FilePath} ({result.Info})"
            : $"録画失敗: {result.Message}");
        try { Finished?.Invoke(result); }
        catch (Exception ex) { _log.Error("完了通知で例外", ex); }
        return result;
    }

    private static void SendQuit(FfmpegProc? proc)
    {
        if (proc == null) return;
        try
        {
            if (proc.Process.HasExited) return;
            proc.Process.StandardInput.Write('q');
            proc.Process.StandardInput.Flush();
        }
        catch { /* すでに終了している */ }
    }

    private async Task<int> WaitOrKillAsync(FfmpegProc? proc, TimeSpan timeout, string label)
    {
        if (proc == null) return 0;
        var p = proc.Process;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _warnings.Add($"FFmpeg（{label}）が時間内に終了しなかったため、強制終了しました");
            _log.Warn($"FFmpeg（{label}）が応答しないため強制終了します");
            ProcessRunner.TryKill(p);
            try { p.WaitForExit(5000); } catch { /* 無視 */ }
        }
        proc.JoinReaders(2000);
        return SafeExitCode(p);
    }

    /// <summary>音声の書き出しを止め、パイプを閉じる（FFmpeg には入力の終わりとして伝わる）。</summary>
    private static void StopPumps(Attempt at)
    {
        try { at.Cts.Cancel(); } catch { /* 無視 */ }
        foreach (var t in at.PumpThreads)
        {
            try { t?.Join(1000); } catch { /* 無視 */ }
        }
        foreach (var pipe in at.Pipes)
        {
            try { pipe?.Dispose(); } catch { /* 無視 */ }
        }
    }

    private static void KillAndRelease(Attempt at)
    {
        foreach (var proc in new[] { at.Video, at.Audio })
        {
            if (proc == null) continue;
            try
            {
                if (!proc.Process.HasExited)
                {
                    ProcessRunner.TryKill(proc.Process);
                    try { proc.Process.WaitForExit(3000); } catch { /* 無視 */ }
                }
            }
            catch { /* 無視 */ }
        }
        StopPumps(at);
        foreach (var proc in new[] { at.Video, at.Audio })
        {
            try { proc?.Process.Dispose(); } catch { /* 無視 */ }
        }
    }

    private void StopSources()
    {
        for (int i = 0; i < _req.AudioSources.Count; i++)
        {
            var src = _req.AudioSources[i];
            try
            {
                var handler = _handlers[i];
                if (handler != null) src.PacketAvailable -= handler;
                src.Stop();
            }
            catch (Exception ex)
            {
                _log.Error("音声の取り込みの停止で例外: " + src.Name, ex);
            }
        }
    }

    private void OpenFfmpegLog(string baseName)
    {
        if (string.IsNullOrEmpty(_req.LogDir)) return;
        try
        {
            Directory.CreateDirectory(_req.LogDir);
            _ffmpegLogPath = Path.Combine(_req.LogDir, $"ffmpeg_{baseName}.log");
            _ffmpegLog = new StreamWriter(new FileStream(_ffmpegLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            _log.Error("FFmpeg のログを開けませんでした", ex);
            _ffmpegLog = null;
        }
    }

    private void WriteFfmpegLog(string line)
    {
        var w = _ffmpegLog;
        if (w == null) return;
        lock (w)
        {
            try { w.WriteLine(line); } catch { /* 無視 */ }
        }
    }

    private void CloseFfmpegLog()
    {
        var w = _ffmpegLog;
        _ffmpegLog = null;
        if (w == null) return;
        lock (w)
        {
            try { w.Dispose(); } catch { /* 無視 */ }
        }
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.HasExited ? p.ExitCode : -1; }
        catch { return -1; }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
        }
        catch { /* 無視 */ }
    }
}
