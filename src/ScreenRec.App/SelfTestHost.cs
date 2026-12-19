using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenRec.App.Audio;
using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Platform.Windows;

namespace ScreenRec.App;

/// <summary>動作チェックを、このアプリの部品（画面の一覧・WASAPI）につないで実行する。</summary>
internal static class SelfTestHost
{
    /// <summary>直近のチェック結果を書いたファイル。</summary>
    public static string? LastReportPath { get; private set; }

    public static async Task<SelfTestReport> RunAsync(Window targetWindow, string? microphoneId, Action<string> progress, CancellationToken ct)
    {
        var paths = App.Paths;
        var log = App.Log;
        SelfTestReport report;

        var tools = FfmpegLocator.Find(AppContext.BaseDirectory);
        if (tools == null)
        {
            report = new SelfTestReport();
            report.Items.Add(new SelfTestItem("FFmpeg", SelfTestStatus.Failed, "FFmpeg が見つかりません。アプリのフォルダーにある ffmpeg フォルダーを確認してください"));
        }
        else
        {
            var monitors = MonitorEnumerator.GetMonitors(log);
            IntPtr hwnd = new WindowInteropHelper(targetWindow).Handle;
            WindowInfo? window = null;
            if (hwnd != IntPtr.Zero)
            {
                window = new WindowInfo
                {
                    Handle = hwnd.ToInt64(),
                    Title = targetWindow.Title,
                    ProcessName = "ScreenRec",
                    ProcessId = Environment.ProcessId,
                    Bounds = WindowEnumerator.GetVisibleBounds(hwnd),
                };
            }

            Func<IAudioCaptureSource?>? systemFactory = null;
            if (WasapiSource.HasDefaultDevice(true)) systemFactory = () => new WasapiSource("PC の音", true, null, log);
            Func<IAudioCaptureSource?>? micFactory = null;
            if (WasapiSource.HasDefaultDevice(false)) micFactory = () => new WasapiSource("マイク", false, microphoneId, log);

            // 音ズレの測定: メインの画面の左上に、毎秒光る小さな画面を出す
            Func<SyncTarget?> syncFactory = () =>
            {
                var primary = monitors.Find(m => m.IsPrimary) ?? (monitors.Count > 0 ? monitors[0] : null);
                if (primary == null || primary.Bounds.Width < 480 || primary.Bounds.Height < 360) return null;
                var region = new PixelRect(40, 40, 320, 240);
                SyncFlasherWindow? flasher = null;
                targetWindow.Dispatcher.Invoke(() =>
                {
                    flasher = new SyncFlasherWindow(region.Offset(primary.Bounds.X, primary.Bounds.Y));
                    flasher.Show();
                    flasher.StartFlashing();
                });
                return new SyncTarget
                {
                    Monitor = primary,
                    Region = region,
                    OnDispose = () => targetWindow.Dispatcher.Invoke(() =>
                    {
                        flasher?.StopFlashing();
                        flasher?.Close();
                    }),
                };
            };

            var options = new SelfTestOptions
            {
                Tools = tools,
                WorkDir = Path.Combine(paths.DataDir, "selfcheck"),
                LogDir = paths.LogDir,
                Monitors = monitors,
                Window = window,
                SystemAudioFactory = systemFactory,
                MicrophoneFactory = micFactory,
                SyncTargetFactory = syncFactory,
                Progress = progress,
                AppVersion = App.VersionText,
            };
            report = await Task.Run(() => SelfTest.RunAsync(options, log, ct));
            report.Environment.Add("PC の音の機器: " + (WasapiSource.DefaultRenderDeviceName() ?? "なし"));
            report.Environment.Add("チェック用の録画: " + options.WorkDir);
        }

        try
        {
            Directory.CreateDirectory(paths.LogDir);
            string file = Path.Combine(paths.LogDir, $"selfcheck_{report.StartedAt:yyyyMMdd_HHmmss}.txt");
            File.WriteAllText(file, report.ToText(), new UTF8Encoding(true));
            LastReportPath = file;
        }
        catch (Exception ex)
        {
            log.Error("動作チェックの結果を保存できませんでした", ex);
        }
        return report;
    }

    /// <summary>「ScreenRec.exe --selftest [--out フォルダー]」で起動されたとき。結果をファイルに書いて終了コードを返す（0 = 問題なし）。</summary>
    public static async Task<int> RunFromCommandLineAsync(string[] args)
    {
        string? outDir = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase)) outDir = args[i + 1];
        }

        var text = new TextBlock
        {
            Text = "動作チェックを準備しています…",
            Margin = new Thickness(20),
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var window = new Window
        {
            Title = "ScreenRec 動作チェック",
            Width = 560,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)),
            Content = text,
            Topmost = true,
        };
        window.Show();
        await Task.Delay(800);

        var report = await RunAsync(window, null, t => window.Dispatcher.BeginInvoke(new Action(() => text.Text = "動作チェック中…\n" + t)), CancellationToken.None);

        if (!string.IsNullOrEmpty(outDir))
        {
            try
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "selfcheck.txt"), report.ToText(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                App.Log.Error("動作チェックの結果を書き出せませんでした: " + outDir, ex);
            }
        }
        window.Close();
        return report.Passed ? 0 : 1;
    }
}
