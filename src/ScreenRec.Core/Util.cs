using System.Globalization;

namespace ScreenRec.Core;

/// <summary>カルチャに左右されない数値の文字列化（FFmpeg に渡す値は必ずこれを通す）。</summary>
public static class Inv
{
    public static string F(double v, string format = "0.######") => v.ToString(format, CultureInfo.InvariantCulture);
    public static string I(long v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>小数点以下の桁数を固定した表記。大きな値でも桁落ちしない（"0.000000" 形式は有効 15 桁で丸められる）。</summary>
    public static string Fixed(double v, int decimals) => v.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static bool TryDouble(string? s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    public static bool TryLong(string? s, out long v) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
}

public static class FileNames
{
    /// <summary>録画中の一時ファイル（映像）に付ける拡張子。</summary>
    public const string TempSuffix = ".recording.mp4";

    /// <summary>録画中の一時ファイル（音声）に付ける拡張子。映像と音声は別々の FFmpeg で書き、停止時に 1 本にまとめる。</summary>
    public const string AudioTempSuffix = ".recording.m4a";

    /// <summary>映像の一時ファイル名から、対になる音声の一時ファイル名を得る。</summary>
    public static string AudioTempFor(string videoTempPath) =>
        videoTempPath.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
            ? videoTempPath[..^TempSuffix.Length] + AudioTempSuffix
            : videoTempPath + ".m4a";

    public static string NewRecordingBaseName(DateTime localNow) =>
        "rec_" + localNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

    /// <summary>同名のファイルがあれば _2, _3 … を付けて重ならない名前にする。</summary>
    public static string MakeUnique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 2; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }

    /// <summary>元のファイル名に接尾辞を付けた出力名を作る（例: rec_x.mp4 → rec_x_clip.mp4）。</summary>
    public static string WithSuffix(string sourcePath, string suffix, string extension)
    {
        string dir = Path.GetDirectoryName(sourcePath) ?? "";
        string name = Path.GetFileNameWithoutExtension(sourcePath);
        return MakeUnique(Path.Combine(dir, $"{name}_{suffix}{extension}"));
    }
}

public static class DiskSpace
{
    public static long? GetFreeBytes(string folder)
    {
        try
        {
            string full = Path.GetFullPath(folder);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return null; // ネットワーク共有は調べない
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }
}

public static class Formatters
{
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{Inv.F(kb, "0")} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{Inv.F(mb, "0.0")} MB";
        return $"{Inv.F(mb / 1024.0, "0.00")} GB";
    }
}
