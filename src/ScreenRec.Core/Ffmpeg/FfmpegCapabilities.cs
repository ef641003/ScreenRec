using System.Text.RegularExpressions;

namespace ScreenRec.Core.Ffmpeg;

/// <summary>同梱の FFmpeg が何をできるか（起動時に 1 回調べる）。</summary>
public sealed class FfmpegCapabilities
{
    public string VersionLine { get; init; } = "";
    public bool HasDdaGrab { get; init; }
    public bool HasGfxCapture { get; init; }
    public bool GfxCaptureHasDupFrames { get; init; }
    public bool HasGdiGrab { get; init; }
    public bool HasX11Grab { get; init; }
    public IReadOnlySet<string> Encoders { get; init; } = new HashSet<string>();

    public override string ToString() =>
        $"{VersionLine} | ddagrab={HasDdaGrab} gfxcapture={HasGfxCapture}(dup={GfxCaptureHasDupFrames}) gdigrab={HasGdiGrab} x11grab={HasX11Grab} encoders={Encoders.Count}";

    public static async Task<FfmpegCapabilities> ProbeAsync(string ffmpeg, ILog log, CancellationToken ct = default)
    {
        var timeout = TimeSpan.FromSeconds(30);
        var verTask = ProcessRunner.RunAsync(ffmpeg, new[] { "-hide_banner", "-version" }, timeout, ct);
        var filtersTask = ProcessRunner.RunAsync(ffmpeg, new[] { "-hide_banner", "-filters" }, timeout, ct);
        var devicesTask = ProcessRunner.RunAsync(ffmpeg, new[] { "-hide_banner", "-devices" }, timeout, ct);
        var encodersTask = ProcessRunner.RunAsync(ffmpeg, new[] { "-hide_banner", "-encoders" }, timeout, ct);
        await Task.WhenAll(verTask, filtersTask, devicesTask, encodersTask).ConfigureAwait(false);

        string version = FirstLine(verTask.Result.StdOut);
        string filters = filtersTask.Result.StdOut;
        string devices = devicesTask.Result.StdOut;
        bool hasGfx = HasWord(filters, "gfxcapture");
        bool gfxDup = false;
        if (hasGfx)
        {
            var help = await ProcessRunner.RunAsync(ffmpeg, new[] { "-hide_banner", "-h", "filter=gfxcapture" }, timeout, ct).ConfigureAwait(false);
            gfxDup = help.StdOut.Contains("dup_frames", StringComparison.Ordinal);
        }

        var caps = new FfmpegCapabilities
        {
            VersionLine = version,
            HasDdaGrab = HasWord(filters, "ddagrab"),
            HasGfxCapture = hasGfx,
            GfxCaptureHasDupFrames = gfxDup,
            HasGdiGrab = HasWord(devices, "gdigrab"),
            HasX11Grab = HasWord(devices, "x11grab"),
            Encoders = ParseEncoders(encodersTask.Result.StdOut),
        };
        log.Info("FFmpeg: " + caps);
        return caps;
    }

    internal static string FirstLine(string text)
    {
        int i = text.IndexOf('\n');
        return (i < 0 ? text : text[..i]).Trim();
    }

    internal static bool HasWord(string text, string word) =>
        Regex.IsMatch(text, $@"(^|\s){Regex.Escape(word)}(\s|$)", RegexOptions.Multiline);

    /// <summary>「 V....D libx264   説明」の形の行から、エンコーダー名だけを取り出す。</summary>
    internal static HashSet<string> ParseEncoders(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(text, @"^\s*[VAS][A-Z\.]{5}\s+(\S+)", RegexOptions.Multiline))
        {
            string name = m.Groups[1].Value;
            if (name != "=") set.Add(name);
        }
        return set;
    }
}
