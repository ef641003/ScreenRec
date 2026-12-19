using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenRec.Core;
using ScreenRec.Core.Platform.Windows;

namespace ScreenRec.App;

/// <summary>
/// 録画する範囲をドラッグで選ぶ画面。モニター 1 台につき 1 枚、画面いっぱいに半透明で重ねる。
/// 位置は Windows の実ピクセルで扱う（表示の拡大率が違うモニターが混ざっていてもずれないように）。
/// </summary>
internal sealed class RegionSelectWindow : Window
{
    private readonly MonitorInfo _monitor;
    private readonly Canvas _canvas = new();
    private readonly Path _dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)) };
    private readonly Rectangle _frame = new() { Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), StrokeThickness = 2, Visibility = Visibility.Collapsed };
    private readonly Border _label = new() { Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x11, 0x18, 0x27)), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Visibility = Visibility.Collapsed };
    private readonly TextBlock _labelText = new() { Foreground = Brushes.White, FontSize = 13 };
    private readonly Border _hint = new() { Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x11, 0x18, 0x27)), CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 8, 16, 8) };
    private readonly TextBlock _hintText = new() { Foreground = Brushes.White, FontSize = 15, Text = "ドラッグして録画する範囲を選んでください（Esc で取り消し）" };
    private POINT _start;
    private bool _dragging;
    private bool _done;

    /// <summary>範囲が決まった（null なら取り消し）。範囲はモニターの左上からの実ピクセル。</summary>
    public event Action<RegionSelectWindow, PixelRect?>? Completed;

    public MonitorInfo Monitor => _monitor;

    private RegionSelectWindow(MonitorInfo monitor)
    {
        _monitor = monitor;
        Title = "ScreenRec 範囲の選択";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        Cursor = Cursors.Cross;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI");
        // 仮の位置と大きさ。正確な値はウィンドウができてから実ピクセルで指定する
        Left = monitor.Bounds.X / monitor.Scale;
        Top = monitor.Bounds.Y / monitor.Scale;
        Width = Math.Max(100, monitor.Bounds.Width / monitor.Scale);
        Height = Math.Max(100, monitor.Bounds.Height / monitor.Scale);

        _label.Child = _labelText;
        _hint.Child = _hintText;
        _canvas.Children.Add(_dim);
        _canvas.Children.Add(_frame);
        _canvas.Children.Add(_label);
        _canvas.Children.Add(_hint);
        Content = _canvas;

        SourceInitialized += (_, _) => ApplyBounds();
        ContentRendered += (_, _) =>
        {
            ApplyBounds();
            UpdateVisuals(null);
        };
        SizeChanged += (_, _) => UpdateVisuals(null);
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(ApplyBounds));
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        MouseRightButtonUp += (_, _) => Finish(null);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Finish(null);
        };
    }

    /// <summary>すべてのモニターに選択用の画面を出し、ドラッグで選ばれた範囲を返す。取り消されたら null。</summary>
    public static Task<(MonitorInfo Monitor, PixelRect Region)?> SelectAsync(IReadOnlyList<MonitorInfo> monitors)
    {
        var tcs = new TaskCompletionSource<(MonitorInfo, PixelRect)?>();
        var windows = monitors.Select(m => new RegionSelectWindow(m)).ToList();
        if (windows.Count == 0)
        {
            tcs.SetResult(null);
            return tcs.Task;
        }

        void OnCompleted(RegionSelectWindow sender, PixelRect? region)
        {
            foreach (var w in windows)
            {
                w._done = true;
                try { w.Close(); } catch { /* 無視 */ }
            }
            tcs.TrySetResult(region == null ? null : (sender._monitor, region.Value));
        }

        foreach (var w in windows)
        {
            w.Completed += OnCompleted;
            w.Show();
        }
        var first = windows.FirstOrDefault(w => w._monitor.IsPrimary) ?? windows[0];
        first.Activate();
        first.Focus();
        return tcs.Task;
    }

    private void ApplyBounds()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var b = _monitor.Bounds;
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, NativeMethods.SWP_NOACTIVATE);
    }

    private static POINT CursorPosition()
    {
        NativeMethods.GetCursorPos(out POINT p);
        return p;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _start = CursorPosition();
        _dragging = true;
        CaptureMouse();
        _hint.Visibility = Visibility.Collapsed;
        UpdateVisuals(CurrentRect());
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging) UpdateVisuals(CurrentRect());
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        var raw = CurrentRect();
        if (raw.Width < RegionMath.MinSize || raw.Height < RegionMath.MinSize)
        {
            _hintText.Text = $"小さすぎます。{RegionMath.MinSize}×{RegionMath.MinSize} ピクセル以上を選んでください（Esc で取り消し）";
            _hint.Visibility = Visibility.Visible;
            UpdateVisuals(null);
            return;
        }
        Finish(RegionMath.Normalize(raw, _monitor.Bounds.Width, _monitor.Bounds.Height));
    }

    /// <summary>ドラッグ中の範囲（モニターの左上からの実ピクセル、モニターの中に収めたもの）。</summary>
    private PixelRect CurrentRect()
    {
        var p = CursorPosition();
        var b = _monitor.Bounds;
        int x1 = Math.Clamp(_start.X - b.X, 0, b.Width);
        int y1 = Math.Clamp(_start.Y - b.Y, 0, b.Height);
        int x2 = Math.Clamp(p.X - b.X, 0, b.Width);
        int y2 = Math.Clamp(p.Y - b.Y, 0, b.Height);
        return RegionMath.FromPoints(x1, y1, x2, y2);
    }

    private void UpdateVisuals(PixelRect? selection)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var full = new RectangleGeometry(new Rect(0, 0, w, h));

        Canvas.SetLeft(_hint, Math.Max(0, (w - _hint.ActualWidth) / 2));
        Canvas.SetTop(_hint, Math.Max(0, h * 0.12));

        if (selection == null || selection.Value.IsEmpty)
        {
            _dim.Data = full;
            _frame.Visibility = Visibility.Collapsed;
            _label.Visibility = Visibility.Collapsed;
            return;
        }

        // 実ピクセル → この画面の中の位置（WPF の単位）
        var s = selection.Value;
        var b = _monitor.Bounds;
        Point topLeft, bottomRight;
        try
        {
            topLeft = PointFromScreen(new Point(b.X + s.X, b.Y + s.Y));
            bottomRight = PointFromScreen(new Point(b.X + s.Right, b.Y + s.Bottom));
        }
        catch (InvalidOperationException)
        {
            return;
        }
        var rect = new Rect(topLeft, bottomRight);
        _dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(rect));
        _frame.Visibility = Visibility.Visible;
        _frame.Width = Math.Max(1, rect.Width);
        _frame.Height = Math.Max(1, rect.Height);
        Canvas.SetLeft(_frame, rect.X);
        Canvas.SetTop(_frame, rect.Y);

        _labelText.Text = $"{s.Width & ~1} × {s.Height & ~1}";
        _label.Visibility = Visibility.Visible;
        Canvas.SetLeft(_label, Math.Max(0, rect.X));
        Canvas.SetTop(_label, rect.Y >= 30 ? rect.Y - 28 : rect.Y + 6);
    }

    private void Finish(PixelRect? region)
    {
        if (_done) return;
        _done = true;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Completed?.Invoke(this, region);
    }
}
