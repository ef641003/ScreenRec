using System;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenRec.Core;
using ScreenRec.Core.Platform.Windows;

namespace ScreenRec.App;

/// <summary>
/// 音ズレの測定用の小さな画面。毎秒ちょうど（世界時の秒の変わり目）に 0.1 秒だけ白く光る。
/// これを録画し、同じ時刻に鳴る合図の音と突き合わせて、映像と音声のずれを測る。
/// </summary>
internal sealed class SyncFlasherWindow : Window
{
    private static readonly Brush Dark = Freeze(new SolidColorBrush(Color.FromRgb(48, 48, 48)));
    private static readonly Brush Light = Freeze(new SolidColorBrush(Colors.White));

    private readonly PixelRect _bounds;
    private Thread? _thread;
    private volatile bool _running;

    /// <param name="screenBounds">表示する位置と大きさ（画面全体を通した実ピクセル）。</param>
    public SyncFlasherWindow(PixelRect screenBounds)
    {
        _bounds = screenBounds;
        Title = "ScreenRec 音ズレの測定";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Background = Dark;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 仮の位置と大きさ。正確な値はウィンドウができてから実ピクセルで指定する
        Left = 0;
        Top = 0;
        Width = 200;
        Height = 150;
        SourceInitialized += (_, _) => ApplyBounds();
        ContentRendered += (_, _) => ApplyBounds();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(ApplyBounds));
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void ApplyBounds()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, _bounds.X, _bounds.Y, _bounds.Width, _bounds.Height, NativeMethods.SWP_NOACTIVATE);
    }

    public void StartFlashing()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sync flasher", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public void StopFlashing()
    {
        _running = false;
        var t = _thread;
        _thread = null;
        try { t?.Join(1500); } catch { /* 無視 */ }
    }

    private void Loop()
    {
        while (_running)
        {
            DateTime now = DateTime.UtcNow;
            DateTime next = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddSeconds(1);
            while (_running && (next - DateTime.UtcNow).TotalMilliseconds > 20) Thread.Sleep(5);
            while (_running && DateTime.UtcNow < next) Thread.SpinWait(50);
            if (!_running) break;
            SetBrush(Light);
            Thread.Sleep(100);
            SetBrush(Dark);
        }
    }

    private void SetBrush(Brush brush)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => Background = brush));
        }
        catch
        {
            // アプリの終了中
        }
    }
}
