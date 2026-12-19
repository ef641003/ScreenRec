using System.Text.Json;

namespace ScreenRec.Core.Ffmpeg;

public sealed record VideoStreamInfo(string Codec, int Width, int Height, double AvgFps, double RFps, double StartTime, double Duration, long? FrameCount, string PixelFormat);

public sealed record AudioStreamInfo(string Codec, int SampleRate, int Channels, double StartTime, double Duration);

public sealed class MediaInfo
{
    public string FormatName { get; init; } = "";
    public double DurationSeconds { get; init; }
    public long SizeBytes { get; init; }
    public VideoStreamInfo? Video { get; init; }
    public AudioStreamInfo? Audio { get; init; }
    public int VideoStreamCount { get; init; }
    public int AudioStreamCount { get; init; }

    public override string ToString()
    {
        string v = Video == null ? "映像なし" : $"{Video.Codec} {Video.Width}x{Video.Height} {Inv.F(Video.AvgFps, "0.##")}fps";
        string a = Audio == null ? "音声なし" : $"{Audio.Codec} {Audio.SampleRate}Hz {Audio.Channels}ch";
        return $"{FormatName} {Inv.F(DurationSeconds, "0.00")}s {Formatters.Bytes(SizeBytes)} | {v} | {a}";
    }
}

public static class Ffprobe
{
    public static List<string> BuildArgs(string file) => new()
    {
        "-v", "error", "-print_format", "json", "-show_format", "-show_streams", file,
    };

    public static async Task<MediaInfo?> ProbeAsync(string ffprobe, string file, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync(ffprobe, BuildArgs(file), TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(r.StdOut)) return null;
        try
        {
            return Parse(r.StdOut);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static MediaInfo Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string formatName = "";
        double duration = 0;
        long size = 0;
        if (root.TryGetProperty("format", out var fmt))
        {
            formatName = Str(fmt, "format_name");
            duration = Num(fmt, "duration");
            size = (long)Num(fmt, "size");
        }

        VideoStreamInfo? video = null;
        AudioStreamInfo? audio = null;
        int vCount = 0, aCount = 0;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = Str(s, "codec_type");
                if (type == "video")
                {
                    vCount++;
                    video ??= new VideoStreamInfo(
                        Str(s, "codec_name"),
                        (int)Num(s, "width"),
                        (int)Num(s, "height"),
                        Rate(Str(s, "avg_frame_rate")),
                        Rate(Str(s, "r_frame_rate")),
                        Num(s, "start_time"),
                        Num(s, "duration"),
                        s.TryGetProperty("nb_frames", out var nf) && Inv.TryLong(nf.GetString(), out long frames) ? frames : null,
                        Str(s, "pix_fmt"));
                }
                else if (type == "audio")
                {
                    aCount++;
                    audio ??= new AudioStreamInfo(
                        Str(s, "codec_name"),
                        (int)Num(s, "sample_rate"),
                        (int)Num(s, "channels"),
                        Num(s, "start_time"),
                        Num(s, "duration"));
                }
            }
        }

        if (duration <= 0)
            duration = Math.Max(video?.Duration ?? 0, audio?.Duration ?? 0);

        return new MediaInfo
        {
            FormatName = formatName,
            DurationSeconds = duration,
            SizeBytes = size,
            Video = video,
            Audio = audio,
            VideoStreamCount = vCount,
            AudioStreamCount = aCount,
        };
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>ffprobe は数値を文字列で返すことも数値で返すこともある。</summary>
    private static double Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && Inv.TryDouble(v.GetString(), out double d)) return d;
        return 0;
    }

    /// <summary>"30000/1001" のような分数表記を数値にする。</summary>
    internal static double Rate(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int slash = s.IndexOf('/');
        if (slash < 0) return Inv.TryDouble(s, out double v) ? v : 0;
        if (Inv.TryDouble(s[..slash], out double num) && Inv.TryDouble(s[(slash + 1)..], out double den) && den != 0)
            return num / den;
        return 0;
    }
}
