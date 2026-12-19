namespace ScreenRec.Core;

/// <summary>何を録るか。</summary>
public enum CaptureKind { Monitor, Window, Region }

/// <summary>画面の取り込みに使う FFmpeg の入口。</summary>
public enum CaptureBackend { Auto, DdaGrab, GfxCapture, GdiGrab, X11Grab, TestSrc }

public enum VideoEncoderKind { Auto, Nvenc, Amf, Qsv, X264 }

public enum QualityLevel { High, Standard, Light }

public enum OutputSizeLimit { Source, Fit1080, Fit720 }

/// <summary>物理ピクセル単位の矩形。</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public long Area => (long)Math.Max(0, Width) * Math.Max(0, Height);

    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;

    public PixelRect Intersect(PixelRect o)
    {
        int x1 = Math.Max(X, o.X), y1 = Math.Max(Y, o.Y);
        int x2 = Math.Min(Right, o.Right), y2 = Math.Min(Bottom, o.Bottom);
        return x2 <= x1 || y2 <= y1 ? new PixelRect(x1, y1, 0, 0) : new PixelRect(x1, y1, x2 - x1, y2 - y1);
    }

    public PixelRect Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);

    /// <summary>幅と高さを偶数に切り下げる（H.264 の 4:2:0 は偶数サイズが必要）。</summary>
    public PixelRect ToEvenSize() => new(X, Y, Width & ~1, Height & ~1);

    public override string ToString() => $"{Width}x{Height}+{X}+{Y}";
}

public sealed class MonitorInfo
{
    /// <summary>HMONITOR。</summary>
    public long Handle { get; init; }
    /// <summary>\\.\DISPLAY1 など。</summary>
    public string DeviceName { get; init; } = "";
    /// <summary>仮想デスクトップ座標（物理ピクセル）。</summary>
    public PixelRect Bounds { get; init; }
    public bool IsPrimary { get; init; }
    /// <summary>DXGI のアダプター番号。分からなければ -1。</summary>
    public int AdapterIndex { get; init; } = -1;
    /// <summary>そのアダプターの中での出力番号。分からなければ -1。</summary>
    public int OutputIndex { get; init; } = -1;
    public string AdapterName { get; init; } = "";
    public int Dpi { get; init; } = 96;
    /// <summary>表示順（0 始まり、プライマリが 0）。</summary>
    public int Index { get; set; }

    public double Scale => Dpi / 96.0;

    public string DisplayLabel
    {
        get
        {
            string primary = IsPrimary ? "（メイン）" : "";
            return $"画面 {Index + 1}{primary}  {Bounds.Width}×{Bounds.Height}";
        }
    }

    public override string ToString() => $"{DeviceName} {Bounds} adapter={AdapterIndex} output={OutputIndex} dpi={Dpi}";
}

public sealed class WindowInfo
{
    /// <summary>HWND。</summary>
    public long Handle { get; init; }
    public string Title { get; init; } = "";
    public string ProcessName { get; init; } = "";
    public int ProcessId { get; init; }
    /// <summary>見えている枠（物理ピクセル、仮想デスクトップ座標）。</summary>
    public PixelRect Bounds { get; init; }
    public bool IsMinimized { get; init; }

    public string DisplayLabel => string.IsNullOrEmpty(ProcessName) ? Title : $"{Title}  —  {ProcessName}";
    public override string ToString() => $"0x{Handle:X} \"{Title}\" ({ProcessName}) {Bounds}";
}

public sealed class CaptureTarget
{
    public CaptureKind Kind { get; init; }
    /// <summary>全画面・範囲指定で使うモニター。ウィンドウでは、そのウィンドウが載っているモニター（分かれば）。</summary>
    public MonitorInfo? Monitor { get; init; }
    /// <summary>範囲指定の矩形。モニターの左上を原点とする物理ピクセル。</summary>
    public PixelRect Region { get; init; }
    public WindowInfo? Window { get; init; }

    public static CaptureTarget ForMonitor(MonitorInfo m) => new() { Kind = CaptureKind.Monitor, Monitor = m };
    public static CaptureTarget ForRegion(MonitorInfo m, PixelRect regionInMonitor) =>
        new() { Kind = CaptureKind.Region, Monitor = m, Region = RegionMath.Normalize(regionInMonitor, m.Bounds.Width, m.Bounds.Height) };
    public static CaptureTarget ForWindow(WindowInfo w, MonitorInfo? m) => new() { Kind = CaptureKind.Window, Window = w, Monitor = m };

    public string Describe() => Kind switch
    {
        CaptureKind.Monitor => $"全画面 {Monitor?.DisplayLabel}",
        CaptureKind.Region => $"範囲 {Region.Width}×{Region.Height}（{Monitor?.DisplayLabel}）",
        CaptureKind.Window => $"ウィンドウ「{Window?.Title}」",
        _ => Kind.ToString(),
    };
}

public static class RegionMath
{
    public const int MinSize = 64;

    /// <summary>範囲をモニターの中に収め、偶数サイズ・最小サイズにそろえる。</summary>
    public static PixelRect Normalize(PixelRect r, int monitorWidth, int monitorHeight)
    {
        int x = Math.Clamp(r.X, 0, Math.Max(0, monitorWidth - MinSize));
        int y = Math.Clamp(r.Y, 0, Math.Max(0, monitorHeight - MinSize));
        int w = Math.Clamp(r.Width, MinSize, Math.Max(MinSize, monitorWidth - x));
        int h = Math.Clamp(r.Height, MinSize, Math.Max(MinSize, monitorHeight - y));
        w &= ~1;
        h &= ~1;
        return new PixelRect(x, y, w, h);
    }

    /// <summary>2 点（ドラッグの始点と終点）から矩形を作る。</summary>
    public static PixelRect FromPoints(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
}

/// <summary>録画プリセット。</summary>
public sealed record RecordingProfile(string Id, string DisplayName, string Description, int Fps, QualityLevel Quality, OutputSizeLimit SizeLimit)
{
    public const string CustomId = "custom";

    public static readonly IReadOnlyList<RecordingProfile> BuiltIn = new[]
    {
        new RecordingProfile("standard", "標準", "操作説明・手順の動画", 30, QualityLevel.Standard, OutputSizeLimit.Source),
        new RecordingProfile("smooth", "なめらか", "動きの速い映像（60fps）", 60, QualityLevel.Standard, OutputSizeLimit.Source),
        new RecordingProfile("long", "長時間", "Web会議・打ち合わせ", 15, QualityLevel.Light, OutputSizeLimit.Fit1080),
        new RecordingProfile("clip", "クリップ", "ブログ・X用の短い動画", 30, QualityLevel.High, OutputSizeLimit.Source),
    };

    public static RecordingProfile? Find(string? id) => BuiltIn.FirstOrDefault(p => p.Id == id);
}
