using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace ScreenRec.Core;

/// <summary>アプリが書き、FFmpeg が読むパイプ。</summary>
public interface IPipeEndpoint : IDisposable
{
    /// <summary>FFmpeg の -i に渡すパス。</summary>
    string FfmpegPath { get; }

    /// <summary>FFmpeg が開くのを待ち、書き込み用のストリームを返す。</summary>
    Task<Stream> WaitForReaderAsync(CancellationToken ct);
}

public static class PipeFactory
{
    public static IPipeEndpoint Create(string name) =>
        OperatingSystem.IsWindows() ? new WindowsNamedPipeEndpoint(name) : new FifoPipeEndpoint(name);
}

/// <summary>Windows の名前付きパイプ（\\.\pipe\名前）。</summary>
public sealed class WindowsNamedPipeEndpoint : IPipeEndpoint
{
    private readonly NamedPipeServerStream _server;

    public string FfmpegPath { get; }

    public WindowsNamedPipeEndpoint(string name)
    {
        FfmpegPath = @"\\.\pipe\" + name;
        _server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 1 << 20);
    }

    public async Task<Stream> WaitForReaderAsync(CancellationToken ct)
    {
        await _server.WaitForConnectionAsync(ct).ConfigureAwait(false);
        return _server;
    }

    public void Dispose()
    {
        try { _server.Dispose(); } catch { /* 無視 */ }
    }
}

/// <summary>Linux の FIFO（試験用）。</summary>
public sealed class FifoPipeEndpoint : IPipeEndpoint
{
    private FileStream? _stream;
    private volatile bool _disposed;

    public string FfmpegPath { get; }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPStr)] string path, uint mode);

    public FifoPipeEndpoint(string name)
    {
        FfmpegPath = Path.Combine(Path.GetTempPath(), name + ".fifo");
        if (File.Exists(FfmpegPath)) File.Delete(FfmpegPath);
        if (mkfifo(FfmpegPath, 0x180 /* 0600 */) != 0)
            throw new IOException("mkfifo に失敗しました: " + FfmpegPath + " errno=" + Marshal.GetLastWin32Error());
    }

    public Task<Stream> WaitForReaderAsync(CancellationToken ct)
    {
        // FIFO を書き込みで開くと、読み手が開くまで待たされる
        var open = Task.Run(() =>
        {
            var fs = new FileStream(FfmpegPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.None);
            if (_disposed)
            {
                fs.Dispose();
                throw new ObjectDisposedException(nameof(FifoPipeEndpoint));
            }
            _stream = fs;
            return (Stream)fs;
        }, CancellationToken.None);
        return open.WaitAsync(ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream?.Dispose(); } catch { /* 無視 */ }
        if (_stream == null)
        {
            // まだ開く途中で止まっているかもしれないので、こちらから読み手として一瞬開いて解放する
            try
            {
                using var unblock = new FileStream(FfmpegPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            }
            catch { /* 無視 */ }
        }
        try { File.Delete(FfmpegPath); } catch { /* 無視 */ }
    }
}
