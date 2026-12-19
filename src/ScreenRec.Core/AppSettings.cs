using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenRec.Core;

/// <summary>アプリが使うフォルダーの場所。設定とログは、できるだけ exe と同じフォルダーの data に置く。</summary>
public sealed class AppPaths
{
    public string BaseDir { get; }
    public string DataDir { get; }
    public string LogDir => Path.Combine(DataDir, "logs");
    public string SettingsFile => Path.Combine(DataDir, "settings.json");

    private AppPaths(string baseDir, string dataDir)
    {
        BaseDir = baseDir;
        DataDir = dataDir;
    }

    public static AppPaths Resolve(string baseDir)
    {
        string portable = Path.Combine(baseDir, "data");
        if (TryPrepare(portable)) return new AppPaths(baseDir, portable);

        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenRec");
        TryPrepare(local);
        return new AppPaths(baseDir, local);
    }

    private static bool TryPrepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string DefaultSaveFolder()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(videos, "ScreenRec");
    }
}

public sealed class AppSettings
{
    public int Version { get; set; } = 1;

    // 保存
    public string SaveFolder { get; set; } = "";

    // 録画プリセット（ProfileId が custom のときは下の 3 つを個別に指定）
    public string ProfileId { get; set; } = "standard";
    public int Fps { get; set; } = 30;
    public QualityLevel Quality { get; set; } = QualityLevel.Standard;
    public OutputSizeLimit SizeLimit { get; set; } = OutputSizeLimit.Source;
    public VideoEncoderKind Encoder { get; set; } = VideoEncoderKind.Auto;
    public bool CaptureCursor { get; set; } = true;

    // 音声
    public bool RecordSystemAudio { get; set; } = true;
    public bool RecordMicrophone { get; set; } = false;
    public string MicrophoneDeviceId { get; set; } = "";
    public double SystemVolume { get; set; } = 1.0;
    public double MicrophoneVolume { get; set; } = 1.0;
    /// <summary>音ズレの補正値（ミリ秒）。正の値で音声を遅らせる。</summary>
    public int AudioOffsetMs { get; set; } = 0;

    // 録画対象（前回の選択）
    public CaptureKind LastCaptureKind { get; set; } = CaptureKind.Monitor;
    public string LastMonitorDeviceName { get; set; } = "";
    /// <summary>範囲指定で選んだ範囲があるモニター。範囲の位置はそのモニターの左上からの距離。</summary>
    public string RegionMonitorDeviceName { get; set; } = "";
    public int RegionX { get; set; }
    public int RegionY { get; set; }
    public int RegionWidth { get; set; }
    public int RegionHeight { get; set; }

    // 操作
    public string Hotkey { get; set; } = "Ctrl+Alt+R";
    public bool HideWindowOnRecord { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool TrayHintShown { get; set; } = false;

    // ウィンドウ位置
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>値を使える範囲に収める。壊れた設定ファイルでも起動できるようにする。</summary>
    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(SaveFolder)) SaveFolder = AppPaths.DefaultSaveFolder();
        if (Fps != 15 && Fps != 30 && Fps != 60) Fps = 30;
        if (!Enum.IsDefined(Quality)) Quality = QualityLevel.Standard;
        if (!Enum.IsDefined(SizeLimit)) SizeLimit = OutputSizeLimit.Source;
        if (!Enum.IsDefined(Encoder)) Encoder = VideoEncoderKind.Auto;
        if (!Enum.IsDefined(LastCaptureKind)) LastCaptureKind = CaptureKind.Monitor;
        SystemVolume = ClampVolume(SystemVolume);
        MicrophoneVolume = ClampVolume(MicrophoneVolume);
        AudioOffsetMs = Math.Clamp(AudioOffsetMs, -2000, 2000);
        if (string.IsNullOrWhiteSpace(Hotkey)) Hotkey = "Ctrl+Alt+R";
        if (ProfileId != RecordingProfile.CustomId && RecordingProfile.Find(ProfileId) == null) ProfileId = "standard";
        MicrophoneDeviceId ??= "";
        LastMonitorDeviceName ??= "";
        RegionMonitorDeviceName ??= "";
    }

    private static double ClampVolume(double v) => double.IsFinite(v) ? Math.Clamp(v, 0.0, 2.0) : 1.0;

    /// <summary>プリセットを選んだときに、フレームレート・画質・出力サイズをそろえる。</summary>
    public void ApplyProfile(RecordingProfile p)
    {
        ProfileId = p.Id;
        Fps = p.Fps;
        Quality = p.Quality;
        SizeLimit = p.SizeLimit;
    }

    public static AppSettings Load(string path, ILog? log = null)
    {
        AppSettings s;
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            else
            {
                s = new AppSettings();
            }
        }
        catch (Exception ex)
        {
            log?.Error("設定ファイルを読めなかったため、初期値で起動します: " + path, ex);
            s = new AppSettings();
        }
        s.Normalize();
        return s;
    }

    public void Save(string path, ILog? log = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log?.Error("設定ファイルを保存できませんでした: " + path, ex);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static AppSettings FromJson(string json)
    {
        var s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        s.Normalize();
        return s;
    }
}
