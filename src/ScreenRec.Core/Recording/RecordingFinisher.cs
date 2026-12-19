using ScreenRec.Core.Ffmpeg;

namespace ScreenRec.Core.Recording;

public sealed record FinishResult(bool Success, string Message, MediaInfo? Info, string? OutputPath, string? Warning = null);

/// <summary>
/// 録画中のファイル（映像と音声の断片化 MP4）を 1 本の通常の MP4 にまとめる処理と、途中で終わった録画の復旧。
/// どちらも再圧縮しないので、長い録画でも数秒〜数十秒で終わる。
/// </summary>
public static class RecordingFinisher
{
    public static async Task<FinishResult> FinishAsync(FfmpegTools tools, string videoTemp, string? audioTemp, string finalPath, ILog log, CancellationToken ct = default)
    {
        if (!File.Exists(videoTemp) || new FileInfo(videoTemp).Length < 1024)
            return new FinishResult(false, "録画ファイルが作られませんでした", null, null);

        string? warning = null;
        string? audio = null;
        if (audioTemp != null && File.Exists(audioTemp) && new FileInfo(audioTemp).Length > 1024)
        {
            var audioInfo = await Ffprobe.ProbeAsync(tools.FfprobePath, audioTemp, ct).ConfigureAwait(false);
            if (audioInfo?.Audio != null) audio = audioTemp;
            else warning = "音声のファイルを読めなかったため、映像だけを保存しました";
        }

        long size = new FileInfo(videoTemp).Length + (audio != null ? new FileInfo(audio).Length : 0);
        // 再圧縮しないので速いが、大きなファイルでは読み書きに時間がかかる。1GB あたり 5 分を上限の目安にする
        var timeout = TimeSpan.FromMinutes(5 + size / (1024.0 * 1024 * 1024) * 5);

        var info = await RemuxOnceAsync(tools, videoTemp, audio, finalPath, timeout, log, ct).ConfigureAwait(false);
        if (info == null && audio != null)
        {
            // 音声つきでまとめられなければ、映像だけでも残す
            warning = "音声をまとめられなかったため、映像だけを保存しました。音声は別のファイルに残してあります: " + audio;
            info = await RemuxOnceAsync(tools, videoTemp, null, finalPath, timeout, log, ct).ConfigureAwait(false);
            if (info != null)
            {
                TryDelete(videoTemp);
                return new FinishResult(true, "", info, finalPath, warning);
            }
        }
        if (info == null) return new FinishResult(false, "MP4 への変換に失敗しました", null, null, warning);

        TryDelete(videoTemp);
        if (audioTemp != null) TryDelete(audioTemp);
        return new FinishResult(true, "", info, finalPath, warning);
    }

    private static async Task<MediaInfo?> RemuxOnceAsync(FfmpegTools tools, string video, string? audio, string finalPath, TimeSpan timeout, ILog log, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(tools.FfmpegPath, ExportCommandBuilder.Remux(video, audio, finalPath), timeout, ct).ConfigureAwait(false);
        bool outputOk = File.Exists(finalPath) && new FileInfo(finalPath).Length > 1024;
        if (!outputOk)
        {
            TryDelete(finalPath);
            log.Error("MP4 への変換に失敗: " + (r.TimedOut ? "時間切れ" : r.ErrorTail()));
            return null;
        }
        var info = await Ffprobe.ProbeAsync(tools.FfprobePath, finalPath, ct).ConfigureAwait(false);
        if (info?.Video == null)
        {
            TryDelete(finalPath);
            log.Error("変換後のファイルに映像がありません: " + r.ErrorTail());
            return null;
        }
        // 途中で落ちた録画は末尾が欠けているので、FFmpeg は警告やエラーコードを出す。読めるところまで保存できていればよい
        if (!r.Success) log.Warn("変換は警告つきで終了: " + r.ErrorTail(3));
        return info;
    }

    /// <summary>前回の録画が途中で終わって残ったファイル（映像）を探す。</summary>
    public static List<string> FindLeftovers(string folder)
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(folder)) return list;
            foreach (string f in Directory.GetFiles(folder, "*" + FileNames.TempSuffix))
            {
                try
                {
                    if (new FileInfo(f).Length < 1024) continue;
                    // 書き込み中のファイル（別の録画が進行中）は除く
                    using var probe = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None);
                    list.Add(f);
                }
                catch { /* 使用中、または読めない */ }
            }
        }
        catch { /* 無視 */ }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>残っていた録画中のファイルを MP4 に変換する。成功したら元のファイルは消す。</summary>
    public static async Task<FinishResult> RecoverAsync(FfmpegTools tools, string videoTemp, ILog log, CancellationToken ct = default)
    {
        string name = Path.GetFileName(videoTemp);
        string baseName = name.EndsWith(FileNames.TempSuffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^FileNames.TempSuffix.Length]
            : Path.GetFileNameWithoutExtension(name);
        string finalPath = FileNames.MakeUnique(Path.Combine(Path.GetDirectoryName(videoTemp) ?? "", baseName + "_recovered.mp4"));
        string audioTemp = FileNames.AudioTempFor(videoTemp);
        log.Info($"途中で終わった録画を復旧します: {videoTemp} → {finalPath}");
        return await FinishAsync(tools, videoTemp, File.Exists(audioTemp) ? audioTemp : null, finalPath, log, ct).ConfigureAwait(false);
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
