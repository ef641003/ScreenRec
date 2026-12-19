using System.Diagnostics;
using System.Text;

namespace ScreenRec.Core.Ffmpeg;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;

    /// <summary>エラー出力の最後の数行（ログや画面表示用）。</summary>
    public string ErrorTail(int lines = 6)
    {
        var all = StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Length - lines)));
    }
}

public static class ProcessRunner
{
    public static ProcessStartInfo CreateStartInfo(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>プロセスを最後まで走らせて出力を集める。timeout を過ぎたら止める。</summary>
    public static async Task<ProcessResult> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        using var p = new Process { StartInfo = CreateStartInfo(file, args) };
        var so = new StringBuilder();
        var se = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (se) se.AppendLine(e.Data); };

        p.Start();
        try { p.StandardInput.Close(); } catch { /* 無視 */ }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        bool timedOut = false;
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(p);
            if (ct.IsCancellationRequested) throw;
            timedOut = true;
        }

        try { p.WaitForExit(3000); } catch { /* 無視 */ }
        int code = -1;
        try { if (p.HasExited) code = p.ExitCode; } catch { /* 無視 */ }
        string o, e2;
        lock (so) o = so.ToString();
        lock (se) e2 = se.ToString();
        return new ProcessResult(timedOut ? -1 : code, o, e2, timedOut);
    }

    public static void TryKill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { /* 無視 */ }
    }

    /// <summary>ログに残すためのコマンドライン表記。</summary>
    public static string Describe(string file, IEnumerable<string> args)
    {
        var sb = new StringBuilder(Path.GetFileName(file));
        foreach (var a in args)
        {
            sb.Append(' ');
            if (a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c == '"' || c == ';' || c == '\''))
                sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            else
                sb.Append(a);
        }
        return sb.ToString();
    }
}
