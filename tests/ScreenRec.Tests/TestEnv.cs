using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Recording;

namespace ScreenRec.Tests;

/// <summary>FFmpeg を使う試験の共通部分（道具の場所、出力先、録画の実行、結果の解析）。</summary>
internal static class TestEnv
{
    private static FfmpegTools? _tools;
    private static FfmpegCapabilities? _caps;
    private static IReadOnlyList<EncoderChoice>? _encoders;
    private static FileLog? _log;

    /// <summary>試験で作ったファイルの置き場。CI では成果物として回収する。</summary>
    public static string OutDir
    {
        get
        {
            string dir = Environment.GetEnvironmentVariable("SCREENREC_TEST_OUT") ?? Path.Combine(Path.GetTempPath(), "screenrec_tests");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static ILog Log => _log ??= new FileLog(Path.Combine(OutDir, "tests.log"));

    public static FfmpegTools Tools =>
        _tools ??= FfmpegLocator.Find(AppContext.BaseDirectory)
                   ?? throw new TestFailedException("ffmpeg / ffprobe が見つかりません（SCREENREC_FFMPEG_DIR か PATH を確認）");

    public static async Task<FfmpegCapabilities> CapsAsync() =>
        _caps ??= await FfmpegCapabilities.ProbeAsync(Tools.FfmpegPath, Log);

    public static async Task<IReadOnlyList<EncoderChoice>> EncodersAsync() =>
        _encoders ??= await EncoderProbe.ProbeAsync(Tools.FfmpegPath, await CapsAsync(), Log);

    public static async Task<IReadOnlyList<EncoderChoice>> X264OnlyAsync()
    {
        var all = await EncodersAsync();
        var x264 = all.Where(e => e.Kind == VideoEncoderKind.X264).ToList();
        if (x264.Count == 0) throw new TestFailedException("libx264 が使えません");
        return x264;
    }

    public static string NewDir(string name)
    {
        string dir = Path.Combine(OutDir, name);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static async Task<RecordingRequest> RequestAsync(string dir, CaptureTarget target, IReadOnlyList<CaptureBackend>? backends,
        IReadOnlyList<IAudioCaptureSource>? audio = null, int fps = 30, IReadOnlyList<EncoderChoice>? encoders = null, int audioOffsetMs = 0)
    {
        return new RecordingRequest
        {
            Tools = Tools,
            Caps = await CapsAsync(),
            Target = target,
            Encoders = encoders ?? await X264OnlyAsync(),
            Backends = backends,
            Fps = fps,
            AudioSources = audio ?? Array.Empty<IAudioCaptureSource>(),
            AudioOffsetMs = audioOffsetMs,
            OutputFolder = dir,
            LogDir = Path.Combine(dir, "logs"),
            MinFreeBytes = 50L * 1024 * 1024,
            X11Display = Environment.GetEnvironmentVariable("DISPLAY") ?? ":99",
        };
    }

    public static async Task<(RecordingResult Result, RecordingSession Session)> RecordAsync(RecordingRequest req, double seconds)
    {
        var session = new RecordingSession(req, Log);
        await session.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        var result = await session.StopAsync();
        return (result, session);
    }

    /// <summary>試験用のダミーのモニター（TestSrc では位置や番号は使われない）。</summary>
    public static MonitorInfo FakeMonitor(int width = 640, int height = 360) => new()
    {
        Handle = 1, DeviceName = "test", Bounds = new PixelRect(0, 0, width, height), IsPrimary = true, AdapterIndex = 0, OutputIndex = 0,
    };

    // ---- 解析（本体は ScreenRec.Core.Diagnostics.MediaAnalysis） ----

    public static Task<short[]> DecodeAudioAsync(string file) => Wrap(() => MediaAnalysis.DecodeAudioAsync(Tools, file));

    public static Task<double[]> FrameBrightnessAsync(string file) => Wrap(() => MediaAnalysis.FrameBrightnessAsync(Tools, file));

    public static double Rms(short[] pcm, int from = 0, int count = -1) => MediaAnalysis.Rms(pcm, from, count);

    public static double Goertzel(short[] pcm, int rate, double frequency, int from = 0, int count = -1) => MediaAnalysis.Goertzel(pcm, rate, frequency, from, count);

    /// <summary>ある高さの音の強さ（50ms ごとに測った中央値）。</summary>
    public static double ToneLevel(short[] pcm, int rate, double frequency, int from = 0, int count = -1) => MediaAnalysis.ToneLevel(pcm, rate, frequency, from, count);

    private static async Task<T> Wrap<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (InvalidOperationException ex)
        {
            throw new TestFailedException(ex.Message);
        }
    }
}
