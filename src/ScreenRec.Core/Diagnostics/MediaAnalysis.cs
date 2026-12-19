using ScreenRec.Core.Ffmpeg;

namespace ScreenRec.Core.Diagnostics;

/// <summary>映像が音声より何秒遅れているかの測定結果。</summary>
public sealed record SyncMeasurement(double MedianSeconds, double MinSeconds, double MaxSeconds, int Count, int VideoFlashes, int AudioBeeps)
{
    public override string ToString() =>
        $"映像の遅れ 中央値 {MedianSeconds * 1000:0.0} ms（最小 {MinSeconds * 1000:0.0} / 最大 {MaxSeconds * 1000:0.0}、{Count} 回）";
}

/// <summary>録画したファイルの中身を調べる道具（動作チェックと試験で使う）。</summary>
public static class MediaAnalysis
{
    /// <summary>音声を 48kHz モノラルの 16bit に戻して読み込む。</summary>
    public static async Task<short[]> DecodeAudioAsync(FfmpegTools tools, string file, CancellationToken ct = default)
    {
        string raw = file + ".s16";
        try
        {
            var r = await ProcessRunner.RunAsync(tools.FfmpegPath,
                new[] { "-hide_banner", "-y", "-nostdin", "-loglevel", "error", "-i", file, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", raw },
                TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            if (!r.Success) throw new InvalidOperationException("音声の取り出しに失敗: " + r.ErrorTail());
            byte[] bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            var pcm = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * 2);
            return pcm;
        }
        finally
        {
            TryDelete(raw);
        }
    }

    /// <summary>各フレームの明るさ（0〜255 の平均）。</summary>
    public static async Task<double[]> FrameBrightnessAsync(FfmpegTools tools, string file, CancellationToken ct = default)
    {
        string raw = file + ".gray";
        try
        {
            var r = await ProcessRunner.RunAsync(tools.FfmpegPath,
                new[] { "-hide_banner", "-y", "-nostdin", "-loglevel", "error", "-i", file, "-an", "-vf", "scale=8:8,format=gray", "-f", "rawvideo", raw },
                TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            if (!r.Success) throw new InvalidOperationException("映像の取り出しに失敗: " + r.ErrorTail());
            byte[] bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            var result = new double[bytes.Length / 64];
            for (int f = 0; f < result.Length; f++)
            {
                int sum = 0;
                for (int i = 0; i < 64; i++) sum += bytes[f * 64 + i];
                result[f] = sum / 64.0;
            }
            return result;
        }
        finally
        {
            TryDelete(raw);
        }
    }

    /// <summary>指定した時刻の 1 フレームの、明るさの平均とばらつき（0〜255）。真っ黒・単色の検出に使う。</summary>
    public static async Task<(double Mean, double StdDev)?> FrameStatsAsync(FfmpegTools tools, string file, double atSeconds, CancellationToken ct = default)
    {
        string raw = file + ".frame.gray";
        try
        {
            var r = await ProcessRunner.RunAsync(tools.FfmpegPath,
                new[]
                {
                    "-hide_banner", "-y", "-nostdin", "-loglevel", "error", "-ss", Inv.F(Math.Max(0, atSeconds), "0.###"), "-i", file,
                    "-an", "-frames:v", "1", "-vf", "scale=64:36,format=gray", "-f", "rawvideo", raw,
                },
                TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            if (!r.Success || !File.Exists(raw)) return null;
            byte[] bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            if (bytes.Length < 64 * 36) return null;
            double sum = 0, sumSq = 0;
            int n = 64 * 36;
            for (int i = 0; i < n; i++)
            {
                sum += bytes[i];
                sumSq += (double)bytes[i] * bytes[i];
            }
            double mean = sum / n;
            double variance = Math.Max(0, sumSq / n - mean * mean);
            return (mean, Math.Sqrt(variance));
        }
        finally
        {
            TryDelete(raw);
        }
    }

    public static double Rms(short[] pcm, int from = 0, int count = -1)
    {
        if (count < 0) count = pcm.Length - from;
        if (count <= 0) return 0;
        double sum = 0;
        for (int i = from; i < from + count; i++) sum += (double)pcm[i] * pcm[i];
        return Math.Sqrt(sum / count) / 32768.0;
    }

    public static double Peak(short[] pcm)
    {
        int max = 0;
        foreach (short s in pcm) max = Math.Max(max, Math.Abs((int)s));
        return max / 32768.0;
    }

    /// <summary>特定の周波数の成分の強さ（0〜1 程度）。</summary>
    public static double Goertzel(short[] pcm, int rate, double frequency, int from = 0, int count = -1)
    {
        if (count < 0) count = pcm.Length - from;
        if (count <= 0) return 0;
        double w = 2 * Math.PI * frequency / rate;
        double coeff = 2 * Math.Cos(w);
        double s1 = 0, s2 = 0;
        for (int i = from; i < from + count; i++)
        {
            double s0 = pcm[i] / 32768.0 + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return Math.Sqrt(Math.Max(0, power)) / count * 2;
    }

    /// <summary>
    /// ある高さの音がどれだけ入っているか（振幅、0〜1 程度）。短い区間ごとに測って中央値を取るので、
    /// 途中のわずかな高さの揺れや一瞬の途切れに左右されない。
    /// </summary>
    public static double ToneLevel(short[] pcm, int rate, double frequency, int from = 0, int count = -1, double windowSeconds = 0.05)
    {
        if (count < 0) count = pcm.Length - from;
        int window = Math.Max(64, (int)(rate * windowSeconds));
        var levels = new List<double>();
        for (int i = from; i + window <= from + count; i += window) levels.Add(Goertzel(pcm, rate, frequency, i, window));
        if (levels.Count == 0) return 0;
        levels.Sort();
        return levels[levels.Count / 2];
    }

    /// <summary>画面が暗→明に変わった時刻（秒）。しきい値は最も暗いフレームと最も明るいフレームの中間。</summary>
    public static List<double> VideoOnsets(double[] brightness, double fps)
    {
        var list = new List<double>();
        if (brightness.Length < 2) return list;
        double min = brightness.Min(), max = brightness.Max();
        if (max - min < 40) return list; // 点滅していない
        double threshold = (min + max) / 2;
        for (int i = 1; i < brightness.Length; i++)
            if (brightness[i] > threshold && brightness[i - 1] <= threshold) list.Add(i / fps);
        return list;
    }

    /// <summary>音が鳴り始めた時刻（秒）。直前に 0.25 秒以上の静けさがあるものだけを数える。</summary>
    public static List<double> AudioOnsets(short[] pcm, int rate, int threshold = 6000)
    {
        var list = new List<double>();
        int quiet = rate;
        for (int i = 0; i < pcm.Length; i++)
        {
            if (Math.Abs((int)pcm[i]) > threshold)
            {
                if (quiet > rate / 4) list.Add(i / (double)rate);
                quiet = 0;
            }
            else
            {
                quiet++;
            }
        }
        return list;
    }

    /// <summary>点滅と音の立ち上がりを突き合わせて、映像が音声より何秒遅れているかを出す。対応が取れなければ null。</summary>
    public static SyncMeasurement? MeasureSync(IReadOnlyList<double> videoOnsets, IReadOnlyList<double> audioOnsets, int minPairs = 4)
    {
        if (videoOnsets.Count == 0 || audioOnsets.Count == 0) return null;
        var offsets = new List<double>();
        foreach (double v in videoOnsets)
        {
            double nearest = audioOnsets.OrderBy(a => Math.Abs(a - v)).First();
            if (Math.Abs(nearest - v) < 0.4) offsets.Add(v - nearest);
        }
        if (offsets.Count < minPairs) return null;
        offsets.Sort();
        return new SyncMeasurement(offsets[offsets.Count / 2], offsets[0], offsets[^1], offsets.Count, videoOnsets.Count, audioOnsets.Count);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 無視 */ }
    }
}
