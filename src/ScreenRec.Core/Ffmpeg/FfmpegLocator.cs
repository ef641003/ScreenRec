namespace ScreenRec.Core.Ffmpeg;

public sealed record FfmpegTools(string FfmpegPath, string FfprobePath);

public static class FfmpegLocator
{
    /// <summary>
    /// ffmpeg と ffprobe を探す。順番は、環境変数 SCREENREC_FFMPEG_DIR、exe の隣の ffmpeg フォルダー、exe と同じフォルダー、PATH。
    /// </summary>
    public static FfmpegTools? Find(string baseDir)
    {
        string exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var dirs = new List<string>();
        string? env = Environment.GetEnvironmentVariable("SCREENREC_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) dirs.Add(env);
        dirs.Add(Path.Combine(baseDir, "ffmpeg"));
        dirs.Add(Path.Combine(baseDir, "ffmpeg", "bin"));
        dirs.Add(baseDir);

        foreach (string dir in dirs)
        {
            string f = Path.Combine(dir, "ffmpeg" + exe);
            string p = Path.Combine(dir, "ffprobe" + exe);
            if (File.Exists(f) && File.Exists(p)) return new FfmpegTools(f, p);
        }

        string? onPathF = FindOnPath("ffmpeg" + exe);
        string? onPathP = FindOnPath("ffprobe" + exe);
        if (onPathF != null && onPathP != null) return new FfmpegTools(onPathF, onPathP);
        return null;
    }

    public static string? FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* 壊れた PATH 要素は飛ばす */ }
        }
        return null;
    }
}
