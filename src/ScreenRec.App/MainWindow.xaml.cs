using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenRec.App.Audio;
using ScreenRec.Core;
using ScreenRec.Core.Audio;
using ScreenRec.Core.Diagnostics;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Platform.Windows;
using ScreenRec.Core.Recording;

namespace ScreenRec.App;

public partial class MainWindow : Window
{
    /// <summary>一覧（コンボボックス）に入れる 1 件。</summary>
    private sealed class Choice<T>
    {
        public Choice(T value, string label)
        {
            Value = value;
            Label = label;
        }

        public T Value { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }

    private static readonly Brush NormalText = new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51));
    private static readonly Brush ErrorText = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
    private static readonly Brush RecordIdle = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
    private static readonly Brush RecordActive = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));

    private readonly AppPaths _paths = App.Paths;
    private readonly ILog _log = App.Log;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer;

    private FfmpegTools? _tools;
    private FfmpegCapabilities? _caps;
    private IReadOnlyList<EncoderChoice> _encoders = Array.Empty<EncoderChoice>();
    private List<MonitorInfo> _monitors = new();

    private RecordingSession? _session;
    private readonly List<IAudioCaptureSource> _sessionSources = new();
    private int _systemSourceIndex = -1;
    private int _micSourceIndex = -1;
    private volatile RecordingStats? _lastStats;

    private bool _ready;
    private bool _loading;
    private bool _busy;
    private bool _closeAfterStop;
    private bool _closeConfirmed;
    private string? _lastFile;
    private uint _activateMessage;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load(_paths.SettingsFile, _log);
        _settings.Normalize();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += OnTimerTick;

        VersionText.Text = "バージョン " + App.VersionText;
        // 画面の作業領域より縦に大きくならないようにする（入りきらないぶんはスクロール）
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height);
        RestoreWindowPosition();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;

        RecordButton.Click += OnRecordClick;
        MonitorRadio.Checked += OnTargetKindChanged;
        WindowRadio.Checked += OnTargetKindChanged;
        RegionRadio.Checked += OnTargetKindChanged;
        WindowCombo.DropDownOpened += (_, _) => RefreshWindows();
        RefreshWindowsButton.Click += (_, _) => RefreshWindows();
        SelectRegionButton.Click += OnSelectRegionClick;
        SystemAudioCheck.Checked += (_, _) => UpdateUiState();
        SystemAudioCheck.Unchecked += (_, _) => UpdateUiState();
        MicCheck.Checked += (_, _) => UpdateUiState();
        MicCheck.Unchecked += (_, _) => UpdateUiState();
        ProfileCombo.SelectionChanged += OnProfileChanged;
        FpsCombo.SelectionChanged += OnDetailChanged;
        QualityCombo.SelectionChanged += OnDetailChanged;
        SizeCombo.SelectionChanged += OnDetailChanged;
        ChangeFolderButton.Click += OnChangeFolderClick;
        OpenFolderButton.Click += (_, _) => OpenFolder(_settings.SaveFolder);
        PlayLastButton.Click += OnPlayLastClick;
        ShowLastButton.Click += OnShowLastClick;
        SelfTestButton.Click += OnSelfTestClick;
    }

    private bool IsRecording => _session != null;

    // ------------------------------------------------------------------ 起動

    private void RestoreWindowPosition()
    {
        double left = _settings.WindowLeft, top = _settings.WindowTop;
        if (double.IsNaN(left) || double.IsNaN(top)) return;
        // 画面の外（外したモニターの位置など）なら中央に出す
        bool visible = left >= SystemParameters.VirtualScreenLeft - 20
                       && top >= SystemParameters.VirtualScreenTop - 20
                       && left <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 200
                       && top <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 200;
        if (!visible) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left;
        Top = top;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            _activateMessage = NativeMethods.RegisterWindowMessage(App.ActivateMessageName);
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(WndProc);
        }
        catch (Exception ex)
        {
            _log.Error("ウィンドウの初期化で問題", ex);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_activateMessage != 0 && (uint)msg == _activateMessage)
        {
            BringToFront();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            PopulateFixedLists();
            RefreshMonitors();
            RefreshWindows();
            RefreshMicrophones();
            ApplySettingsToUi();
        }
        catch (Exception ex)
        {
            _log.Error("画面の準備で問題", ex);
        }
        finally
        {
            _loading = false;
        }
        UpdateUiState();
        await InitializeEngineAsync();
    }

    private async Task InitializeEngineAsync()
    {
        SetStatus("準備しています…（録画エンジンを確認中）");
        try
        {
            _tools = FfmpegLocator.Find(AppContext.BaseDirectory);
            if (_tools == null)
            {
                SetStatus("FFmpeg が見つかりません。アプリのフォルダーにある ffmpeg フォルダーごと置いてください。", true);
                return;
            }
            var tools = _tools;
            _caps = await Task.Run(() => FfmpegCapabilities.ProbeAsync(tools.FfmpegPath, _log));
            var caps = _caps;
            _encoders = await Task.Run(() => EncoderProbe.ProbeAsync(tools.FfmpegPath, caps, _log));
        }
        catch (Exception ex)
        {
            _log.Error("録画エンジンの確認で問題", ex);
            SetStatus("録画エンジンを確認できませんでした: " + ex.Message, true);
            return;
        }

        if (_encoders.Count == 0)
        {
            SetStatus("使えるエンコーダーが見つかりません。「動作チェック」で詳しい内容を確認できます。", true);
            return;
        }

        _loading = true;
        try
        {
            PopulateEncoders();
        }
        finally
        {
            _loading = false;
        }
        _ready = true;
        SetStatus("待機中");
        UpdateUiState();
        await CheckLeftoversAsync();
    }

    /// <summary>前回、録画の途中でアプリや PC が止まっていたら、残っているところまでを救い出す。</summary>
    private async Task CheckLeftoversAsync()
    {
        if (_tools == null) return;
        List<string> leftovers;
        try
        {
            leftovers = RecordingFinisher.FindLeftovers(_settings.SaveFolder);
        }
        catch
        {
            return;
        }
        if (leftovers.Count == 0) return;

        var answer = MessageBox.Show(this,
            $"前回の録画が途中で終わっています（{leftovers.Count} 件）。\n残っているところまでを MP4 として保存しますか？\n\n「いいえ」を選ぶと、ファイルはそのまま残します。",
            "ScreenRec", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        _busy = true;
        UpdateUiState();
        int ok = 0;
        try
        {
            foreach (string file in leftovers)
            {
                SetStatus("復旧しています… " + Path.GetFileName(file));
                var tools = _tools;
                var result = await Task.Run(() => RecordingFinisher.RecoverAsync(tools, file, _log));
                if (result.Success)
                {
                    ok++;
                    _lastFile = result.OutputPath;
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error("復旧で問題", ex);
        }
        finally
        {
            _busy = false;
        }
        SetStatus(ok == leftovers.Count ? $"{ok} 件を復旧しました" : $"{leftovers.Count} 件のうち {ok} 件を復旧しました", ok != leftovers.Count);
        UpdateLastFile();
        UpdateUiState();
    }

    // ------------------------------------------------------------------ 一覧

    private void PopulateFixedLists()
    {
        ProfileCombo.Items.Clear();
        foreach (var p in RecordingProfile.BuiltIn) ProfileCombo.Items.Add(new Choice<string>(p.Id, p.DisplayName));
        ProfileCombo.Items.Add(new Choice<string>(RecordingProfile.CustomId, "カスタム"));

        FpsCombo.Items.Clear();
        FpsCombo.Items.Add(new Choice<int>(15, "15 コマ/秒（軽い）"));
        FpsCombo.Items.Add(new Choice<int>(30, "30 コマ/秒（標準）"));
        FpsCombo.Items.Add(new Choice<int>(60, "60 コマ/秒（なめらか）"));

        QualityCombo.Items.Clear();
        QualityCombo.Items.Add(new Choice<QualityLevel>(QualityLevel.High, "高画質"));
        QualityCombo.Items.Add(new Choice<QualityLevel>(QualityLevel.Standard, "標準"));
        QualityCombo.Items.Add(new Choice<QualityLevel>(QualityLevel.Light, "軽量"));

        SizeCombo.Items.Clear();
        SizeCombo.Items.Add(new Choice<OutputSizeLimit>(OutputSizeLimit.Source, "そのまま"));
        SizeCombo.Items.Add(new Choice<OutputSizeLimit>(OutputSizeLimit.Fit1080, "1080p に収める"));
        SizeCombo.Items.Add(new Choice<OutputSizeLimit>(OutputSizeLimit.Fit720, "720p に収める"));

        EncoderCombo.Items.Clear();
        EncoderCombo.Items.Add(new Choice<VideoEncoderKind>(VideoEncoderKind.Auto, "自動"));
        EncoderCombo.SelectedIndex = 0;
    }

    private void PopulateEncoders()
    {
        EncoderCombo.Items.Clear();
        EncoderCombo.Items.Add(new Choice<VideoEncoderKind>(VideoEncoderKind.Auto, $"自動（{_encoders[0].DisplayName}）"));
        foreach (var enc in _encoders) EncoderCombo.Items.Add(new Choice<VideoEncoderKind>(enc.Kind, enc.DisplayName));
        if (!Select(EncoderCombo, (VideoEncoderKind k) => k == _settings.Encoder)) EncoderCombo.SelectedIndex = 0;
    }

    private void RefreshMonitors()
    {
        string? keep = Selected<MonitorInfo>(MonitorCombo)?.DeviceName ?? _settings.LastMonitorDeviceName;
        _monitors = MonitorEnumerator.GetMonitors(_log);
        MonitorCombo.Items.Clear();
        foreach (var m in _monitors) MonitorCombo.Items.Add(new Choice<MonitorInfo>(m, m.DisplayLabel));
        if (!Select(MonitorCombo, (MonitorInfo m) => m.DeviceName == keep) && MonitorCombo.Items.Count > 0) MonitorCombo.SelectedIndex = 0;
    }

    private void RefreshWindows()
    {
        try
        {
            long keep = Selected<WindowInfo>(WindowCombo)?.Handle ?? 0;
            var windows = WindowEnumerator.GetWindows(Environment.ProcessId);
            WindowCombo.Items.Clear();
            foreach (var w in windows) WindowCombo.Items.Add(new Choice<WindowInfo>(w, w.IsMinimized ? w.DisplayLabel + "（最小化中）" : w.DisplayLabel));
            if (!Select(WindowCombo, (WindowInfo w) => w.Handle == keep) && WindowCombo.Items.Count > 0) WindowCombo.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            _log.Error("ウィンドウの一覧を取得できませんでした", ex);
        }
    }

    private void RefreshMicrophones()
    {
        MicCombo.Items.Clear();
        MicCombo.Items.Add(new Choice<string>("", "既定のマイク"));
        foreach (var d in WasapiSource.ListMicrophones(_log)) MicCombo.Items.Add(new Choice<string>(d.Id, d.Name));
        if (!Select(MicCombo, (string id) => id == _settings.MicrophoneDeviceId)) MicCombo.SelectedIndex = 0;
        SystemDeviceText.Text = WasapiSource.DefaultRenderDeviceName() ?? "再生機器が見つかりません";
    }

    private static T? Selected<T>(ComboBox combo) where T : class => (combo.SelectedItem as Choice<T>)?.Value;

    private static bool Select<T>(ComboBox combo, Func<T, bool> match)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is Choice<T> c && match(c.Value))
            {
                combo.SelectedIndex = i;
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ 設定 ⇔ 画面

    private void ApplySettingsToUi()
    {
        switch (_settings.LastCaptureKind)
        {
            case CaptureKind.Window:
                WindowRadio.IsChecked = true;
                break;
            case CaptureKind.Region:
                RegionRadio.IsChecked = true;
                break;
            default:
                MonitorRadio.IsChecked = true;
                break;
        }

        SystemAudioCheck.IsChecked = _settings.RecordSystemAudio;
        MicCheck.IsChecked = _settings.RecordMicrophone;
        CursorCheck.IsChecked = _settings.CaptureCursor;
        HideSelfCheck.IsChecked = _settings.HideWindowOnRecord;
        FolderText.Text = _settings.SaveFolder;

        Select(FpsCombo, (int f) => f == _settings.Fps);
        Select(QualityCombo, (QualityLevel q) => q == _settings.Quality);
        Select(SizeCombo, (OutputSizeLimit s) => s == _settings.SizeLimit);
        Select(ProfileCombo, (string id) => id == _settings.ProfileId);
        UpdateProfileDescription();
        UpdateRegionText();
    }

    private void SaveSettingsFromUi()
    {
        _settings.LastCaptureKind = WindowRadio.IsChecked == true ? CaptureKind.Window : RegionRadio.IsChecked == true ? CaptureKind.Region : CaptureKind.Monitor;
        var monitor = Selected<MonitorInfo>(MonitorCombo);
        if (monitor != null) _settings.LastMonitorDeviceName = monitor.DeviceName;
        _settings.RecordSystemAudio = SystemAudioCheck.IsChecked == true;
        _settings.RecordMicrophone = MicCheck.IsChecked == true;
        if (MicCombo.SelectedItem is Choice<string> mic) _settings.MicrophoneDeviceId = mic.Value;
        _settings.CaptureCursor = CursorCheck.IsChecked == true;
        _settings.HideWindowOnRecord = HideSelfCheck.IsChecked == true;
        if (FpsCombo.SelectedItem is Choice<int> fps) _settings.Fps = fps.Value;
        if (QualityCombo.SelectedItem is Choice<QualityLevel> quality) _settings.Quality = quality.Value;
        if (SizeCombo.SelectedItem is Choice<OutputSizeLimit> size) _settings.SizeLimit = size.Value;
        if (ProfileCombo.SelectedItem is Choice<string> profile) _settings.ProfileId = profile.Value;
        if (EncoderCombo.SelectedItem is Choice<VideoEncoderKind> encoder) _settings.Encoder = encoder.Value;
        if (WindowState == WindowState.Normal && !double.IsNaN(Left) && !double.IsNaN(Top))
        {
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
        }
        _settings.Normalize();
    }

    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ProfileCombo.SelectedItem is not Choice<string> choice) return;
        var profile = RecordingProfile.Find(choice.Value);
        if (profile != null)
        {
            _loading = true;
            try
            {
                Select(FpsCombo, (int f) => f == profile.Fps);
                Select(QualityCombo, (QualityLevel q) => q == profile.Quality);
                Select(SizeCombo, (OutputSizeLimit s) => s == profile.SizeLimit);
            }
            finally
            {
                _loading = false;
            }
        }
        UpdateProfileDescription();
    }

    /// <summary>詳しい設定を手で変えたら、同じ内容のプリセットがあればそれを、無ければ「カスタム」を選んだ状態にする。</summary>
    private void OnDetailChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (FpsCombo.SelectedItem is not Choice<int> fps || QualityCombo.SelectedItem is not Choice<QualityLevel> quality || SizeCombo.SelectedItem is not Choice<OutputSizeLimit> size) return;
        var match = RecordingProfile.BuiltIn.FirstOrDefault(p => p.Fps == fps.Value && p.Quality == quality.Value && p.SizeLimit == size.Value);
        string id = match?.Id ?? RecordingProfile.CustomId;
        _loading = true;
        try
        {
            Select(ProfileCombo, (string x) => x == id);
        }
        finally
        {
            _loading = false;
        }
        UpdateProfileDescription();
    }

    private void UpdateProfileDescription()
    {
        string? id = (ProfileCombo.SelectedItem as Choice<string>)?.Value;
        ProfileDescription.Text = RecordingProfile.Find(id)?.Description ?? "「詳しい設定」で選んだ内容で録画します";
    }

    private void UpdateRegionText()
    {
        if (_settings.RegionWidth >= RegionMath.MinSize && _settings.RegionHeight >= RegionMath.MinSize)
        {
            var monitor = FindRegionMonitor();
            string where = monitor != null && _monitors.Count > 1 ? $"画面 {monitor.Index + 1} の " : "";
            RegionText.Text = $"{where}{_settings.RegionWidth} × {_settings.RegionHeight}（左上 {_settings.RegionX}, {_settings.RegionY}）";
        }
        else
        {
            RegionText.Text = "まだ選んでいません";
        }
    }

    private MonitorInfo? FindRegionMonitor() =>
        _monitors.FirstOrDefault(m => m.DeviceName == _settings.RegionMonitorDeviceName)
        ?? _monitors.FirstOrDefault(m => m.IsPrimary)
        ?? _monitors.FirstOrDefault();

    // ------------------------------------------------------------------ 画面の状態

    private void OnTargetKindChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (WindowRadio.IsChecked == true) RefreshWindows();
        UpdateUiState();
    }

    private void UpdateUiState()
    {
        bool editable = !IsRecording && !_busy;
        MonitorRadio.IsEnabled = editable;
        WindowRadio.IsEnabled = editable;
        RegionRadio.IsEnabled = editable;
        MonitorCombo.IsEnabled = editable && MonitorRadio.IsChecked == true;
        WindowCombo.IsEnabled = editable && WindowRadio.IsChecked == true;
        RefreshWindowsButton.IsEnabled = editable && WindowRadio.IsChecked == true;
        SelectRegionButton.IsEnabled = editable && RegionRadio.IsChecked == true;
        SystemAudioCheck.IsEnabled = editable;
        MicCheck.IsEnabled = editable;
        MicCombo.IsEnabled = editable && MicCheck.IsChecked == true;
        ProfileCombo.IsEnabled = editable;
        FpsCombo.IsEnabled = editable;
        QualityCombo.IsEnabled = editable;
        SizeCombo.IsEnabled = editable;
        EncoderCombo.IsEnabled = editable;
        CursorCheck.IsEnabled = editable;
        HideSelfCheck.IsEnabled = editable;
        ChangeFolderButton.IsEnabled = editable;
        SelfTestButton.IsEnabled = editable && _tools != null;

        RecordButton.IsEnabled = _ready && !_busy;
        RecordButton.Content = IsRecording ? "■ 録画を停止" : "● 録画を開始";
        RecordButton.Background = IsRecording ? RecordActive : RecordIdle;
        if (!IsRecording)
        {
            SystemLevel.Value = 0;
            MicLevel.Value = 0;
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = error ? ErrorText : NormalText;
    }

    private void UpdateLastFile()
    {
        if (_lastFile != null && File.Exists(_lastFile))
        {
            LastFileText.Text = "直前の録画: " + Path.GetFileName(_lastFile);
            LastPanel.Visibility = Visibility.Visible;
        }
        else
        {
            LastPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowError(string message)
    {
        MessageBox.Show(this, message, "ScreenRec", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ------------------------------------------------------------------ 範囲の選択・保存先

    private async void OnSelectRegionClick(object sender, RoutedEventArgs e)
    {
        if (_busy || IsRecording) return;
        _busy = true;
        UpdateUiState();
        try
        {
            RefreshMonitors();
            // 自分の画面が邪魔にならないよう、選んでいる間は隠す
            Hide();
            await Task.Delay(200);
            var picked = await RegionSelectWindow.SelectAsync(_monitors);
            if (picked != null)
            {
                _settings.RegionMonitorDeviceName = picked.Value.Monitor.DeviceName;
                _settings.RegionX = picked.Value.Region.X;
                _settings.RegionY = picked.Value.Region.Y;
                _settings.RegionWidth = picked.Value.Region.Width;
                _settings.RegionHeight = picked.Value.Region.Height;
                _log.Info($"範囲を選択: {picked.Value.Monitor.DeviceName} {picked.Value.Region}");
            }
        }
        catch (Exception ex)
        {
            _log.Error("範囲の選択で問題", ex);
        }
        finally
        {
            _busy = false;
            Show();
            Activate();
            UpdateRegionText();
            UpdateUiState();
        }
    }

    private void OnChangeFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog { Title = "録画の保存先を選んでください" };
            if (Directory.Exists(_settings.SaveFolder)) dialog.InitialDirectory = _settings.SaveFolder;
            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _settings.SaveFolder = dialog.FolderName;
                FolderText.Text = _settings.SaveFolder;
            }
        }
        catch (Exception ex)
        {
            _log.Error("保存先の選択で問題", ex);
            ShowError("保存先を選べませんでした: " + ex.Message);
        }
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder }, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            _log.Error("フォルダーを開けませんでした: " + folder, ex);
            ShowError("フォルダーを開けませんでした: " + ex.Message);
        }
    }

    private void OnPlayLastClick(object sender, RoutedEventArgs e)
    {
        if (_lastFile == null || !File.Exists(_lastFile)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_lastFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("再生を始められませんでした", ex);
            ShowError("再生を始められませんでした: " + ex.Message);
        }
    }

    private void OnShowLastClick(object sender, RoutedEventArgs e)
    {
        if (_lastFile == null || !File.Exists(_lastFile)) return;
        try
        {
            Process.Start("explorer.exe", "/select,\"" + _lastFile + "\"");
        }
        catch (Exception ex)
        {
            _log.Error("フォルダーを開けませんでした", ex);
        }
    }

    // ------------------------------------------------------------------ 録画

    private async void OnRecordClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (IsRecording) await StopRecordingAsync();
        else await StartRecordingAsync();
    }

    private CaptureTarget? BuildTarget(out string error)
    {
        error = "";
        RefreshMonitorsKeepingSelection();
        if (_monitors.Count == 0)
        {
            error = "画面が見つかりません。";
            return null;
        }

        if (WindowRadio.IsChecked == true)
        {
            var picked = Selected<WindowInfo>(WindowCombo);
            if (picked == null)
            {
                error = "録画するウィンドウを選んでください。";
                return null;
            }
            var current = WindowEnumerator.GetWindows(Environment.ProcessId).FirstOrDefault(w => w.Handle == picked.Handle);
            if (current == null)
            {
                error = "選んだウィンドウが見つかりません。「更新」を押して選び直してください。";
                return null;
            }
            if (current.IsMinimized)
            {
                error = "最小化されているウィンドウは録画できません。ウィンドウを表示してから開始してください。";
                return null;
            }
            return CaptureTarget.ForWindow(current, MonitorEnumerator.FindForWindow(_monitors, current.Handle));
        }

        if (RegionRadio.IsChecked == true)
        {
            var monitor = FindRegionMonitor();
            if (monitor == null || _settings.RegionWidth < RegionMath.MinSize || _settings.RegionHeight < RegionMath.MinSize)
            {
                error = "録画する範囲を選んでください（「範囲を選ぶ…」）。";
                return null;
            }
            var region = RegionMath.Normalize(new PixelRect(_settings.RegionX, _settings.RegionY, _settings.RegionWidth, _settings.RegionHeight), monitor.Bounds.Width, monitor.Bounds.Height);
            return CaptureTarget.ForRegion(monitor, region);
        }

        var selected = Selected<MonitorInfo>(MonitorCombo) ?? _monitors[0];
        return CaptureTarget.ForMonitor(selected);
    }

    private void RefreshMonitorsKeepingSelection()
    {
        bool was = _loading;
        _loading = true;
        try
        {
            RefreshMonitors();
        }
        catch (Exception ex)
        {
            _log.Error("画面の一覧を取得できませんでした", ex);
        }
        finally
        {
            _loading = was;
        }
    }

    private IReadOnlyList<EncoderChoice> OrderedEncoders()
    {
        var kind = _settings.Encoder;
        if (kind == VideoEncoderKind.Auto) return _encoders;
        var chosen = _encoders.FirstOrDefault(x => x.Kind == kind);
        if (chosen == null) return _encoders;
        return new[] { chosen }.Concat(_encoders.Where(x => x.Kind != kind)).ToList();
    }

    private async Task StartRecordingAsync()
    {
        if (_tools == null || _caps == null || _encoders.Count == 0) return;
        SaveSettingsFromUi();
        var target = BuildTarget(out string targetError);
        if (target == null)
        {
            ShowError(targetError);
            return;
        }

        _busy = true;
        UpdateUiState();
        SetStatus("録画を準備しています…");

        var sources = new List<IAudioCaptureSource>();
        var gains = new List<float>();
        var notes = new List<string>();
        _systemSourceIndex = -1;
        _micSourceIndex = -1;
        bool excluded = false;
        try
        {
            if (_settings.RecordSystemAudio)
            {
                try
                {
                    sources.Add(new WasapiSource("PC の音", true, null, _log));
                    gains.Add((float)_settings.SystemVolume);
                    _systemSourceIndex = sources.Count - 1;
                }
                catch (Exception ex)
                {
                    _log.Error("PC の音を取り込めません", ex);
                    notes.Add("PC の音は取り込めませんでした");
                }
            }
            if (_settings.RecordMicrophone)
            {
                try
                {
                    sources.Add(new WasapiSource("マイク", false, _settings.MicrophoneDeviceId, _log));
                    gains.Add((float)_settings.MicrophoneVolume);
                    _micSourceIndex = sources.Count - 1;
                }
                catch (Exception ex)
                {
                    _log.Error("マイクを取り込めません", ex);
                    notes.Add("マイクは取り込めませんでした");
                }
            }

            var request = new RecordingRequest
            {
                Tools = _tools,
                Caps = _caps,
                Target = target,
                Encoders = OrderedEncoders(),
                Fps = _settings.Fps,
                Quality = _settings.Quality,
                SizeLimit = _settings.SizeLimit,
                CaptureCursor = _settings.CaptureCursor,
                AudioSources = sources,
                AudioGains = gains,
                AudioOffsetMs = _settings.AudioOffsetMs,
                OutputFolder = _settings.SaveFolder,
                LogDir = _paths.LogDir,
            };
            var session = new RecordingSession(request, _log);
            session.StatsUpdated += stats => _lastStats = stats;
            session.Finished += result => Dispatcher.BeginInvoke(new Action(() => CompleteRecording(session, result)));

            if (_settings.HideWindowOnRecord) excluded = SetExcludedFromCapture(true);
            _lastStats = null;
            await Task.Run(() => session.StartAsync());

            _sessionSources.Clear();
            _sessionSources.AddRange(sources);
            _session = session;
            _timer.Start();
            string how = $"{SelfTest.BackendName(session.ActiveBackend)} / {session.ActiveEncoder?.DisplayName}";
            SetStatus("録画中（" + how + "）" + (notes.Count > 0 ? "　※ " + string.Join("、", notes) : ""), notes.Count > 0);
            _settings.Save(_paths.SettingsFile, _log);
        }
        catch (Exception ex)
        {
            foreach (var s in sources)
            {
                try { s.Dispose(); } catch { /* 無視 */ }
            }
            if (excluded) SetExcludedFromCapture(false);
            _log.Error("録画を開始できませんでした", ex);
            SetStatus("録画を開始できませんでした", true);
            string detail = ex is RecordingStartException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            ShowError("録画を開始できませんでした。\n\n" + detail + "\n\n「動作チェック」で、どの方法なら録画できるかを確かめられます。");
        }
        finally
        {
            _busy = false;
            UpdateUiState();
        }
    }

    private async Task StopRecordingAsync()
    {
        var session = _session;
        if (session == null) return;
        _busy = true;
        UpdateUiState();
        SetStatus("保存しています…");
        try
        {
            // 結果は Finished の通知（CompleteRecording）で受け取る
            await session.StopAsync();
        }
        catch (Exception ex)
        {
            _log.Error("録画の停止で問題", ex);
        }
    }

    /// <summary>録画が終わったとき（自分で止めたときも、自動で止まったときも）に 1 回だけ通る。</summary>
    private void CompleteRecording(RecordingSession session, RecordingResult result)
    {
        if (!ReferenceEquals(_session, session)) return;
        _timer.Stop();
        _session = null;
        foreach (var s in _sessionSources)
        {
            try { s.Dispose(); } catch { /* 無視 */ }
        }
        _sessionSources.Clear();
        SetExcludedFromCapture(false);
        _busy = false;

        string reason = result.Reason switch
        {
            StopReason.SourceEnded => "録画していた画面やウィンドウが無くなったため、録画を終了しました。",
            StopReason.DiskFull => "保存先の空き容量が少なくなったため、録画を終了しました。",
            StopReason.FfmpegFailed => "録画の処理が止まったため、録画を終了しました。",
            _ => "",
        };

        if (result.Success && result.FilePath != null)
        {
            _lastFile = result.FilePath;
            string size = result.Info != null ? Formatters.Bytes(result.Info.SizeBytes) : "";
            string length = result.Info != null ? Formatters.Duration(TimeSpan.FromSeconds(result.Info.DurationSeconds)) : Formatters.Duration(result.Elapsed);
            string text = $"保存しました: {Path.GetFileName(result.FilePath)}（{length}、{size}）";
            if (result.Warnings.Count > 0) text += "\n注意: " + string.Join(" / ", result.Warnings);
            if (reason.Length > 0) text = reason + "\n" + text;
            SetStatus(text, result.Warnings.Count > 0 || reason.Length > 0);
        }
        else
        {
            SetStatus("録画を保存できませんでした", true);
            string detail = result.Message;
            if (result.TempPath != null) detail += "\n\n録画中のファイルは残してあります:\n" + result.TempPath + "\n次に起動したときに復旧を試せます。";
            ShowError((reason.Length > 0 ? reason + "\n\n" : "") + "録画を保存できませんでした。\n\n" + detail);
        }

        UpdateLastFile();
        UpdateUiState();
        if (_closeAfterStop)
        {
            _closeConfirmed = true;
            Close();
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var session = _session;
        if (session == null) return;
        TimeText.Text = Formatters.Duration(session.Elapsed);
        var stats = _lastStats;
        if (stats != null)
        {
            string drop = stats.DropFrames > 0 ? $"　コマ落ち {stats.DropFrames}" : "";
            SizeText.Text = $"{Formatters.Bytes(stats.SizeBytes)}　{stats.Fps:0} コマ/秒{drop}";
        }
        float[] peaks = session.TakeAudioPeaks();
        SystemLevel.Value = _systemSourceIndex >= 0 && _systemSourceIndex < peaks.Length ? Meter(peaks[_systemSourceIndex]) : 0;
        MicLevel.Value = _micSourceIndex >= 0 && _micSourceIndex < peaks.Length ? Meter(peaks[_micSourceIndex]) : 0;
    }

    /// <summary>音量（0〜1）を、メーターの長さ（−60dB を 0、0dB を 1）に直す。</summary>
    private static double Meter(float peak)
    {
        if (peak <= 0.001f) return 0;
        double db = 20 * Math.Log10(peak);
        return Math.Clamp((db + 60) / 60, 0, 1);
    }

    /// <summary>このアプリの画面を、録画やスクリーンショットに映らないようにする（Windows 10 2004 以降）。</summary>
    private bool SetExcludedFromCapture(bool exclude)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return false;
            return NativeMethods.SetWindowDisplayAffinity(hwnd, exclude ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);
        }
        catch (Exception ex)
        {
            _log.Error("画面を録画から外す設定で問題", ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ 動作チェック

    private async void OnSelfTestClick(object sender, RoutedEventArgs e)
    {
        if (_busy || IsRecording) return;
        var answer = MessageBox.Show(this,
            "短い録画を 20 本ほど行って、この PC で正しく録画できるかと、音ズレの大きさを確かめます（3 分ほどかかります）。\n\nチェック中は画面と音が録画されます。途中、画面の左上に点滅する小さな画面が出ます。チェック用のファイルは、次のチェックのときに消します。\n\n始めますか？",
            "動作チェック", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (answer != MessageBoxResult.OK) return;

        _busy = true;
        UpdateUiState();
        try
        {
            string? micId = (MicCombo.SelectedItem as Choice<string>)?.Value;
            var report = await SelfTestHost.RunAsync(this, micId,
                text => Dispatcher.BeginInvoke(new Action(() => SetStatus("動作チェック中… " + text))), CancellationToken.None);
            SetStatus("動作チェック: " + report.Summary, !report.Passed);
            var window = new ReportWindow("動作チェックの結果", report.ToText(), SelfTestHost.LastReportPath) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            _log.Error("動作チェックで問題", ex);
            SetStatus("動作チェックを最後まで実行できませんでした: " + ex.Message, true);
        }
        finally
        {
            _busy = false;
            UpdateUiState();
        }
    }

    // ------------------------------------------------------------------ 終了

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_closeConfirmed)
        {
            if (IsRecording)
            {
                e.Cancel = true;
                if (_busy) return;
                var answer = MessageBox.Show(this, "録画中です。録画を止めて保存してから終了しますか？", "ScreenRec", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
                _closeAfterStop = true;
                await StopRecordingAsync();
                return;
            }
            if (_busy)
            {
                // 準備中・保存中・動作チェック中は閉じない
                e.Cancel = true;
                return;
            }
        }

        try
        {
            SaveSettingsFromUi();
            _settings.Save(_paths.SettingsFile, _log);
        }
        catch (Exception ex)
        {
            _log.Error("設定を保存できませんでした", ex);
        }
    }
}
