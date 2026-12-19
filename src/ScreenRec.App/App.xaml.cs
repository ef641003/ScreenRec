using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ScreenRec.Core;
using ScreenRec.Core.Platform.Windows;

namespace ScreenRec.App;

public partial class App : Application
{
    /// <summary>2 つ目を起動したときに、すでに動いているほうの画面を前に出すための合図。</summary>
    public const string ActivateMessageName = "ScreenRec.Activate.6f1c2b7e";
    private const string MutexName = "ScreenRec.SingleInstance.6f1c2b7e";

    private Mutex? _mutex;

    public static AppPaths Paths { get; private set; } = null!;
    public static ILog Log { get; private set; } = NullLog.Instance;
    public static string VersionText { get; } = ReadVersion();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Paths = AppPaths.Resolve(AppContext.BaseDirectory);
            Directory.CreateDirectory(Paths.LogDir);
            LogFiles.Prune(Paths.LogDir, "app_*.log", 10);
            LogFiles.Prune(Paths.LogDir, "ffmpeg_*.log", 40);
            LogFiles.Prune(Paths.LogDir, "selfcheck_*.txt", 10);
            Log = new FileLog(Path.Combine(Paths.LogDir, $"app_{DateTime.Now:yyyyMMdd_HHmmss}.log"));
        }
        catch
        {
            // ログを書けなくても起動は続ける
            Paths ??= AppPaths.Resolve(Path.GetTempPath());
        }

        try
        {
            // 録画の開始・停止が重なっても待たされないよう、スレッドプールに余裕を持たせる
            ThreadPool.GetMinThreads(out int workers, out int io);
            ThreadPool.SetMinThreads(Math.Max(workers, 16), Math.Max(io, 16));
        }
        catch { /* 無視 */ }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("画面の処理で予期しない問題", args.Exception);
            args.Handled = true;
            MessageBox.Show("予期しない問題が起きました。\n" + args.Exception.Message + "\n\n詳しい内容はログに残しました。", "ScreenRec", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("予期しない問題（未処理の例外）", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("予期しない問題（タスク）", args.Exception);
            args.SetObserved();
        };

        Log.Info($"ScreenRec {VersionText} を起動 / {Environment.OSVersion} / {AppContext.BaseDirectory} / 引数: {string.Join(" ", e.Args)}");

        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            int code = 2;
            try
            {
                code = await SelfTestHost.RunFromCommandLineAsync(e.Args);
            }
            catch (Exception ex)
            {
                Log.Error("動作チェック（コマンドライン）で問題", ex);
            }
            Shutdown(code);
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // すでに起動している → そちらを前に出して終了
            try
            {
                uint msg = NativeMethods.RegisterWindowMessage(ActivateMessageName);
                NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
            }
            catch { /* 無視 */ }
            _mutex.Dispose();
            _mutex = null;
            Shutdown(0);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("ScreenRec を終了");
        try
        {
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { /* 無視 */ }
        (Log as IDisposable)?.Dispose();
        base.OnExit(e);
    }

    private static string ReadVersion()
    {
        var asm = typeof(App).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info!;
        var v = asm.GetName().Version;
        return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
