namespace ScreenRec.Core.Ffmpeg;

/// <summary>使えると確認できたエンコーダー。Variant は指定の細かさ（0 が標準、数字が大きいほど最小限）。</summary>
public sealed record EncoderChoice(VideoEncoderKind Kind, int Variant)
{
    public string FfmpegName => EncoderSpecs.FfmpegName(Kind);

    public string DisplayName => Kind switch
    {
        VideoEncoderKind.Nvenc => "NVENC（NVIDIA）",
        VideoEncoderKind.Amf => "AMF（AMD）",
        VideoEncoderKind.Qsv => "QSV（Intel）",
        VideoEncoderKind.X264 => "x264（CPU）",
        _ => "自動",
    };
}

public static class EncoderSpecs
{
    /// <summary>自動選択の優先順。</summary>
    public static readonly VideoEncoderKind[] Priority =
    {
        VideoEncoderKind.Nvenc, VideoEncoderKind.Amf, VideoEncoderKind.Qsv, VideoEncoderKind.X264,
    };

    public static string FfmpegName(VideoEncoderKind kind) => kind switch
    {
        VideoEncoderKind.Nvenc => "h264_nvenc",
        VideoEncoderKind.Amf => "h264_amf",
        VideoEncoderKind.Qsv => "h264_qsv",
        VideoEncoderKind.X264 => "libx264",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "エンコーダーが決まっていません"),
    };

    public static int VariantCount(VideoEncoderKind kind) => kind switch
    {
        VideoEncoderKind.Nvenc => 2,
        VideoEncoderKind.Amf => 3,
        VideoEncoderKind.Qsv => 2,
        VideoEncoderKind.X264 => 1,
        _ => 0,
    };

    /// <summary>エンコーダーに渡す画素形式。</summary>
    public static string PixelFormat(VideoEncoderKind kind) => kind == VideoEncoderKind.X264 ? "yuv420p" : "nv12";

    public static List<string> BuildArgs(EncoderChoice choice, QualityLevel quality, int fps)
    {
        string gop = Inv.I(Math.Max(2, fps * 2)); // 2 秒ごとにキーフレーム
        var a = new List<string> { "-c:v", FfmpegName(choice.Kind) };

        switch (choice.Kind)
        {
            case VideoEncoderKind.Nvenc:
            {
                string cq = Inv.I(quality switch { QualityLevel.High => 19, QualityLevel.Light => 28, _ => 23 });
                if (choice.Variant == 0)
                    a.AddRange(new[] { "-preset", fps >= 50 ? "p4" : "p5", "-tune", "hq", "-rc", "vbr", "-cq", cq, "-b:v", "0", "-profile:v", "high" });
                else
                    a.AddRange(new[] { "-cq", cq, "-b:v", "0" });
                break;
            }
            case VideoEncoderKind.Amf:
            {
                int qp = quality switch { QualityLevel.High => 20, QualityLevel.Light => 29, _ => 24 };
                if (choice.Variant == 0)
                    a.AddRange(new[] { "-usage", "transcoding", "-quality", "balanced", "-rc", "cqp", "-qp_i", Inv.I(qp), "-qp_p", Inv.I(qp + 2), "-qp_b", Inv.I(qp + 4), "-profile:v", "high" });
                else if (choice.Variant == 1)
                    a.AddRange(new[] { "-rc", "cqp", "-qp_i", Inv.I(qp), "-qp_p", Inv.I(qp + 2) });
                break;
            }
            case VideoEncoderKind.Qsv:
            {
                string gq = Inv.I(quality switch { QualityLevel.High => 20, QualityLevel.Light => 29, _ => 24 });
                if (choice.Variant == 0)
                    a.AddRange(new[] { "-preset", "medium", "-global_quality", gq });
                break;
            }
            case VideoEncoderKind.X264:
            {
                string crf = Inv.I(quality switch { QualityLevel.High => 19, QualityLevel.Light => 28, _ => 23 });
                a.AddRange(new[] { "-preset", fps >= 50 ? "superfast" : "veryfast", "-crf", crf, "-profile:v", "high" });
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(choice), choice.Kind, "エンコーダーが決まっていません");
        }

        // B フレームなし: 時刻が単純になり、無劣化の切り出しや断片化 MP4 と相性がよい
        a.AddRange(new[] { "-bf", "0", "-g", gop });
        return a;
    }
}

public static class EncoderProbe
{
    /// <summary>実際に短い映像を圧縮してみて、使えるエンコーダーを優先順に返す。</summary>
    public static async Task<IReadOnlyList<EncoderChoice>> ProbeAsync(string ffmpeg, FfmpegCapabilities caps, ILog log, CancellationToken ct = default)
    {
        var tasks = EncoderSpecs.Priority.Select(kind => ProbeKindAsync(ffmpeg, caps, kind, log, ct)).ToArray();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var list = results.Where(r => r != null).Select(r => r!).ToList();
        log.Info("使えるエンコーダー: " + (list.Count == 0 ? "なし" : string.Join(", ", list.Select(c => $"{c.FfmpegName}(v{c.Variant})"))));
        return list;
    }

    private static async Task<EncoderChoice?> ProbeKindAsync(string ffmpeg, FfmpegCapabilities caps, VideoEncoderKind kind, ILog log, CancellationToken ct)
    {
        string name = EncoderSpecs.FfmpegName(kind);
        if (!caps.Encoders.Contains(name)) return null;

        for (int v = 0; v < EncoderSpecs.VariantCount(kind); v++)
        {
            var choice = new EncoderChoice(kind, v);
            var result = await ProcessRunner.RunAsync(ffmpeg, BuildProbeArgs(choice), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (result.Success)
            {
                log.Info($"エンコーダー試験 {name} v{v}: OK");
                return choice;
            }
            log.Info($"エンコーダー試験 {name} v{v}: NG ({(result.TimedOut ? "時間切れ" : FfmpegCapabilities.FirstLine(result.StdErr))})");
        }
        return null;
    }

    internal static List<string> BuildProbeArgs(EncoderChoice choice)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30",
            "-frames:v", "15",
            "-vf", "format=" + EncoderSpecs.PixelFormat(choice.Kind),
        };
        args.AddRange(EncoderSpecs.BuildArgs(choice, QualityLevel.Standard, 30));
        args.AddRange(new[] { "-an", "-f", "null", "-" });
        return args;
    }
}
