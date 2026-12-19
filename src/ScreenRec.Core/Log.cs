using System.Globalization;
using System.Text;

namespace ScreenRec.Core;

public interface ILog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}

public sealed class ConsoleLog : ILog
{
    public void Info(string message) => Console.WriteLine("[info] " + message);
    public void Warn(string message) => Console.WriteLine("[warn] " + message);
    public void Error(string message, Exception? ex = null) =>
        Console.WriteLine("[error] " + message + (ex == null ? "" : " :: " + ex));
}

/// <summary>1 行ずつ追記するだけの、スレッドセーフなファイルログ。</summary>
public sealed class FileLog : ILog, IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;

    public string Path { get; }

    public FileLog(string path)
    {
        Path = path;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _writer = null; // ログが書けなくてもアプリは止めない
        }
    }

    public void Info(string message) => Write("INFO ", message, null);
    public void Warn(string message) => Write("WARN ", message, null);
    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private void Write(string level, string message, Exception? ex)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + level + " " + message;
        if (ex != null) line += Environment.NewLine + ex;
        lock (_gate)
        {
            try { _writer?.WriteLine(line); } catch { /* 無視 */ }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _writer?.Dispose(); } catch { /* 無視 */ }
            _writer = null;
        }
    }
}

public sealed class TeeLog : ILog
{
    private readonly ILog[] _logs;
    public TeeLog(params ILog[] logs) => _logs = logs;
    public void Info(string message) { foreach (var l in _logs) l.Info(message); }
    public void Warn(string message) { foreach (var l in _logs) l.Warn(message); }
    public void Error(string message, Exception? ex = null) { foreach (var l in _logs) l.Error(message, ex); }
}

public static class LogFiles
{
    /// <summary>古いログを消して、新しいもの keep 個だけ残す。</summary>
    public static void Prune(string dir, string pattern, int keep)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var files = new DirectoryInfo(dir).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { /* 無視 */ }
            }
        }
        catch { /* 無視 */ }
    }
}
