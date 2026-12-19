namespace ScreenRec.Core.Ffmpeg;

public enum ExportKind { TrimCopy, TrimAccurate, LightMp4, Gif }

/// <summary>書き出しの指定。Start と End は元の動画の先頭からの秒。</summary>
public sealed class ExportRequest
{
    public required ExportKind Kind { get; init; }
    public required string InputPath { get; init; }
    public required string OutputPath { get; init; }
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    /// <summary>軽量 MP4・GIF の最大幅。</summary>
    public int MaxWidth { get; init; } = 1280;
    /// <summary>軽量 MP4・GIF のフレームレート。</summary>
    public int Fps { get; init; } = 30;

    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}

/// <summary>録画後の変換（MP4 への仕上げ、切り出し、軽量 MP4、GIF）の指定を組み立てる。</summary>
public static class ExportCommandBuilder
{
    private static List<string> Head() => new() { "-hide_banner", "-y", "-nostdin", "-nostats", "-loglevel", "warning", "-progress", "pipe:1" };

    /// <summary>
    /// 録画中のファイル（断片化 MP4）を、どこでも再生できる通常の MP4 に整える（再圧縮なし）。
    /// 音声のファイルがあれば映像と 1 本にまとめる。
    /// </summary>
    public static List<string> Remux(string videoInput, string? audioInput, string output)
    {
        var a = Head();
        a.Add("-i");
        a.Add(videoInput);
        if (audioInput != null)
        {
            a.Add("-i");
            a.Add(audioInput);
            a.AddRange(new[] { "-map", "0:v:0", "-map", "1:a:0" });
        }
        else
        {
            a.AddRange(new[] { "-map", "0" });
        }
        a.AddRange(new[] { "-c", "copy", "-movflags", "+faststart", output });
        return a;
    }

    public static List<string> Build(ExportRequest r)
    {
        if (r.EndSeconds <= r.StartSeconds) throw new ArgumentException("終了点は開始点より後にしてください", nameof(r));
        return r.Kind switch
        {
            ExportKind.TrimCopy => TrimCopy(r),
            ExportKind.TrimAccurate => TrimAccurate(r),
            ExportKind.LightMp4 => LightMp4(r),
            ExportKind.Gif => Gif(r),
            _ => throw new ArgumentOutOfRangeException(nameof(r), r.Kind, null),
        };
    }

    private static void AddRange(List<string> a, ExportRequest r)
    {
        a.Add("-ss");
        a.Add(Inv.F(r.StartSeconds, "0.000"));
        a.Add("-t");
        a.Add(Inv.F(r.DurationSeconds, "0.000"));
    }

    private static List<string> TrimCopy(ExportRequest r)
    {
        var a = Head();
        AddRange(a, r);
        a.AddRange(new[] { "-i", r.InputPath, "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", r.OutputPath });
        return a;
    }

    private static List<string> TrimAccurate(ExportRequest r)
    {
        var a = Head();
        AddRange(a, r);
        a.AddRange(new[]
        {
            "-i", r.InputPath, "-map", "0:v:0", "-map", "0:a?",
            "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart", r.OutputPath,
        });
        return a;
    }

    private static List<string> LightMp4(ExportRequest r)
    {
        int width = Math.Clamp(r.MaxWidth, 320, 3840) & ~1;
        int fps = Math.Clamp(r.Fps, 5, 60);
        var a = Head();
        AddRange(a, r);
        a.AddRange(new[]
        {
            "-i", r.InputPath, "-map", "0:v:0", "-map", "0:a?",
            "-vf", $"fps={Inv.I(fps)},scale=w='min(iw,{Inv.I(width)})':h=-2:flags=lanczos",
            "-c:v", "libx264", "-preset", "medium", "-crf", "26", "-pix_fmt", "yuv420p", "-profile:v", "high",
            "-c:a", "aac", "-b:a", "128k", "-ac", "2",
            "-movflags", "+faststart", r.OutputPath,
        });
        return a;
    }

    private static List<string> Gif(ExportRequest r)
    {
        int width = Math.Clamp(r.MaxWidth, 160, 1920);
        int fps = Math.Clamp(r.Fps, 2, 30);
        var a = Head();
        AddRange(a, r);
        a.AddRange(new[]
        {
            "-i", r.InputPath,
            "-filter_complex",
            $"[0:v:0]fps={Inv.I(fps)},scale=w='min(iw,{Inv.I(width)})':h=-1:flags=lanczos,split[s0][s1];" +
            "[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle",
            "-an", "-loop", "0", r.OutputPath,
        });
        return a;
    }
}
