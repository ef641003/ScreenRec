using System.Text;

namespace ScreenRec.Core.Ffmpeg;

/// <summary>FFmpeg に渡す音声入力（アプリが書き込むパイプ）。形式は 32bit 浮動小数のインターリーブ。</summary>
public sealed record AudioPipeInput(string PipePath, int SampleRate, int Channels);

/// <summary>1 回の録画で FFmpeg に何をさせるかの指定。</summary>
public sealed class RecordPlan
{
    public required CaptureBackend Backend { get; init; }
    public required CaptureTarget Target { get; init; }
    public required int Fps { get; init; }
    public bool CaptureCursor { get; init; } = true;
    public required EncoderChoice Encoder { get; init; }
    public QualityLevel Quality { get; init; } = QualityLevel.Standard;
    public OutputSizeLimit SizeLimit { get; init; } = OutputSizeLimit.Source;

    /// <summary>映像と音声の共通の時刻の原点（UNIX 時刻、秒）。</summary>
    public required double EpochT0 { get; init; }

    /// <summary>録画中に書き込む一時ファイル（断片化 MP4）。</summary>
    public required string OutputPath { get; init; }

    public bool GfxDupFrames { get; init; }

    // 試験用
    public string X11Display { get; init; } = ":99";
    public int TestSrcWidth { get; init; } = 640;
    public int TestSrcHeight { get; init; } = 360;
}

/// <summary>
/// 録画用の FFmpeg の指定を組み立てる。
/// 映像と音声は別々の FFmpeg で書く。1 つの FFmpeg にまとめると、音声が少し遅れて届くだけで映像の取り込みが待たされ、
/// コマ落ちの原因になるため。どちらも同じ時刻の原点（T0）から時刻を付けるので、停止後にそのまま 1 本にまとめられる。
/// </summary>
public static class RecordCommandBuilder
{
    private static List<string> Head() => new()
    {
        "-hide_banner", "-y", "-nostats", "-loglevel", "info",
        "-progress", "pipe:1", "-stats_period", "0.5",
    };

    /// <summary>映像を録る FFmpeg の指定。</summary>
    public static List<string> BuildVideo(RecordPlan p)
    {
        if (p.Fps <= 0) throw new ArgumentException("フレームレートが不正です", nameof(p));
        if (p.Encoder.Kind == VideoEncoderKind.Auto) throw new ArgumentException("エンコーダーが決まっていません", nameof(p));

        var a = Head();
        bool hwSource = p.Backend is CaptureBackend.DdaGrab or CaptureBackend.GfxCapture;
        // gdigrab と x11grab は、取り込んだ瞬間の時刻（UNIX 時刻）をフレームに付ける。-copyts でその値をそのまま受け取る
        bool wallClockStamped = p.Backend is CaptureBackend.GdiGrab or CaptureBackend.X11Grab;
        if (wallClockStamped) a.Add("-copyts");

        if (p.Backend == CaptureBackend.DdaGrab)
        {
            int adapter = p.Target.Monitor?.AdapterIndex ?? -1;
            a.Add("-init_hw_device");
            a.Add(adapter >= 0 ? $"d3d11va=cap:{Inv.I(adapter)}" : "d3d11va=cap");
            a.Add("-filter_hw_device");
            a.Add("cap");
        }
        else if (p.Backend == CaptureBackend.GfxCapture)
        {
            a.Add("-init_hw_device");
            a.Add("d3d11va=cap");
            a.Add("-filter_hw_device");
            a.Add("cap");
        }

        // 映像の入口
        string videoHead;
        switch (p.Backend)
        {
            case CaptureBackend.DdaGrab:
                videoHead = DdaGrabSource(p) + ",";
                break;
            case CaptureBackend.GfxCapture:
                videoHead = GfxCaptureSource(p) + ",";
                break;
            case CaptureBackend.GdiGrab:
            {
                var r = AbsoluteRect(p.Target);
                a.AddRange(new[]
                {
                    "-f", "gdigrab", "-thread_queue_size", "64", "-framerate", Inv.I(p.Fps),
                    "-draw_mouse", p.CaptureCursor ? "1" : "0",
                    "-offset_x", Inv.I(r.X), "-offset_y", Inv.I(r.Y),
                    "-video_size", $"{Inv.I(r.Width)}x{Inv.I(r.Height)}",
                    "-i", "desktop",
                });
                videoHead = "[0:v]";
                break;
            }
            case CaptureBackend.X11Grab:
            {
                var r = AbsoluteRect(p.Target);
                a.AddRange(new[]
                {
                    "-f", "x11grab", "-thread_queue_size", "64", "-framerate", Inv.I(p.Fps),
                    "-draw_mouse", p.CaptureCursor ? "1" : "0",
                    "-video_size", $"{Inv.I(r.Width)}x{Inv.I(r.Height)}",
                    "-i", $"{p.X11Display}+{Inv.I(r.X)},{Inv.I(r.Y)}",
                });
                videoHead = "[0:v]";
                break;
            }
            case CaptureBackend.TestSrc:
                a.AddRange(new[]
                {
                    "-re", "-f", "lavfi",
                    "-i", $"testsrc2=size={Inv.I(p.TestSrcWidth)}x{Inv.I(p.TestSrcHeight)}:rate={Inv.I(p.Fps)}",
                });
                videoHead = "[0:v]";
                break;
            default:
                throw new ArgumentException("取り込み方法が決まっていません: " + p.Backend, nameof(p));
        }

        string pix = EncoderSpecs.PixelFormat(p.Encoder.Kind);
        var chain = new StringBuilder();
        chain.Append(videoHead);
        chain.Append(wallClockStamped ? SetPtsFromWallClock(p.EpochT0) : SetPtsFilter(p.EpochT0));
        if (hwSource) chain.Append(",hwdownload,format=bgra");
        // start_time=0: 1 枚目が届くまでの間を 1 枚目の複製で埋め、映像を音声と同じ時刻 0 から始める
        chain.Append(",fps=").Append(Inv.I(p.Fps)).Append(":start_time=0");
        chain.Append(",crop=w='trunc(iw/2)*2':h='trunc(ih/2)*2':x=0:y=0");
        chain.Append(',').Append(ScaleFilter(p.SizeLimit));
        chain.Append(",format=").Append(pix).Append("[v]");

        a.Add("-filter_complex");
        a.Add(chain.ToString());
        a.Add("-map");
        a.Add("[v]");
        a.AddRange(EncoderSpecs.BuildArgs(p.Encoder, p.Quality, p.Fps));
        a.AddRange(new[] { "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv" });

        // 断片化 MP4: キーフレーム（2 秒）ごとに確定してディスクへ書くので、途中で落ちても直前までが残る
        a.AddRange(new[] { "-f", "mp4", "-movflags", "+frag_keyframe+delay_moov+default_base_moof", "-flush_packets", "1", p.OutputPath });
        return a;
    }

    /// <summary>音声を録る FFmpeg の指定。入力はアプリが書き込むパイプ（1 本か 2 本）。</summary>
    public static List<string> BuildAudio(IReadOnlyList<AudioPipeInput> inputs, string outputPath)
    {
        if (inputs.Count == 0) throw new ArgumentException("音声入力がありません", nameof(inputs));
        if (inputs.Count > 2) throw new ArgumentException("音声入力は 2 本までです", nameof(inputs));

        var a = Head();
        var graph = new List<string>();
        for (int i = 0; i < inputs.Count; i++)
        {
            var ai = inputs[i];
            a.AddRange(new[]
            {
                "-thread_queue_size", "1024", "-probesize", "32", "-analyzeduration", "0",
                "-f", "f32le", "-ar", Inv.I(ai.SampleRate), "-ch_layout", ChannelLayout(ai.Channels),
                "-i", ai.PipePath,
            });
            string label = inputs.Count == 1 ? "a" : $"a{i}";
            // モノラル（マイクに多い）は左右に同じ音量で入れる。既定の変換だと 3dB 小さくなる
            string toStereo = ai.Channels == 1 ? "pan=stereo|c0=c0|c1=c0" : "aformat=sample_fmts=fltp:channel_layouts=stereo";
            graph.Add($"[{i}:a]aresample=48000,{toStereo}[{label}]");
        }
        if (inputs.Count == 2)
            graph.Add("[a0][a1]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.95:level=0[a]");

        a.Add("-filter_complex");
        a.Add(string.Join(";", graph));
        a.AddRange(new[] { "-map", "[a]", "-c:a", "aac", "-b:a", "160k", "-ar", "48000", "-ac", "2" });
        // 1 秒ごとに確定してディスクへ書く
        a.AddRange(new[] { "-f", "mp4", "-movflags", "+delay_moov+default_base_moof", "-frag_duration", "1000000", "-flush_packets", "1", outputPath });
        return a;
    }

    /// <summary>
    /// 映像の時刻を「T0 からの経過秒」にそろえるフィルター。
    /// 各フレームの「いまの時刻 − 取り込み側の時刻」を最初の 2 秒間だけ測り、その最小値をずれとして使う。
    /// 起動直後はフレームが FFmpeg の中で待たされて遅れて届くが、最小値を取ればその遅れに引きずられない。
    /// 3 秒目以降は取り込み側の高精度な時刻にそのずれを足すだけなので、処理が混んでも時刻は狂わない。
    /// </summary>
    internal static string SetPtsFilter(double epochT0)
    {
        string c = Inv.Fixed(epochT0, 6);
        return $"setpts='(T+st(1,if(eq(N,0),time(0)-{c}-T,if(lt(T-STARTT,2),min(ld(1),time(0)-{c}-T),ld(1)))))/TB'";
    }

    /// <summary>フレームに UNIX 時刻が付いている取り込み方法用。取り込んだ瞬間の時刻から T0 を引くだけで済む。</summary>
    internal static string SetPtsFromWallClock(double epochT0) => $"setpts='(T-{Inv.Fixed(epochT0, 6)})/TB'";

    internal static string ScaleFilter(OutputSizeLimit limit)
    {
        const string color = "out_color_matrix=bt709:out_range=tv";
        return limit switch
        {
            OutputSizeLimit.Fit1080 => $"scale=w='min(iw,1920)':h='min(ih,1080)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:{color}",
            OutputSizeLimit.Fit720 => $"scale=w='min(iw,1280)':h='min(ih,720)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:{color}",
            _ => $"scale={color}",
        };
    }

    internal static string ChannelLayout(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        6 => "5.1",
        8 => "7.1",
        _ => Inv.I(channels) + "c",
    };

    private static string DdaGrabSource(RecordPlan p)
    {
        var mon = p.Target.Monitor ?? throw new ArgumentException("ddagrab にはモニターの指定が必要です", nameof(p));
        int output = mon.OutputIndex >= 0 ? mon.OutputIndex : mon.Index;
        var sb = new StringBuilder("ddagrab=");
        sb.Append("output_idx=").Append(Inv.I(output));
        sb.Append(":framerate=").Append(Inv.I(p.Fps));
        sb.Append(":draw_mouse=").Append(p.CaptureCursor ? '1' : '0');
        if (RegionInMonitor(p.Target) is { } r)
        {
            sb.Append(":video_size=").Append(Inv.I(r.Width)).Append('x').Append(Inv.I(r.Height));
            sb.Append(":offset_x=").Append(Inv.I(r.X));
            sb.Append(":offset_y=").Append(Inv.I(r.Y));
        }
        return sb.ToString();
    }

    private static string GfxCaptureSource(RecordPlan p)
    {
        var sb = new StringBuilder("gfxcapture=");
        if (p.Target.Kind == CaptureKind.Window)
        {
            var win = p.Target.Window ?? throw new ArgumentException("ウィンドウの指定がありません", nameof(p));
            sb.Append("hwnd=").Append(Inv.I(win.Handle));
            sb.Append(":max_framerate=").Append(Inv.I(p.Fps));
            sb.Append(":capture_cursor=").Append(p.CaptureCursor ? '1' : '0');
            sb.Append(":width=-2:height=-2:resize_mode=scale_aspect");
        }
        else
        {
            var mon = p.Target.Monitor ?? throw new ArgumentException("gfxcapture にはモニターの指定が必要です", nameof(p));
            sb.Append("hmonitor=").Append(Inv.I(mon.Handle));
            sb.Append(":max_framerate=").Append(Inv.I(p.Fps));
            sb.Append(":capture_cursor=").Append(p.CaptureCursor ? '1' : '0');
            sb.Append(":width=-2:height=-2");
            if (RegionInMonitor(p.Target) is { } r)
            {
                sb.Append(":crop_left=").Append(Inv.I(r.X));
                sb.Append(":crop_top=").Append(Inv.I(r.Y));
                sb.Append(":crop_right=").Append(Inv.I(Math.Max(0, mon.Bounds.Width - r.Right)));
                sb.Append(":crop_bottom=").Append(Inv.I(Math.Max(0, mon.Bounds.Height - r.Bottom)));
            }
        }
        if (p.GfxDupFrames) sb.Append(":dup_frames=1");
        return sb.ToString();
    }

    /// <summary>モニターの左上を原点にした取り込み範囲。モニター全体なら null。</summary>
    internal static PixelRect? RegionInMonitor(CaptureTarget t)
    {
        switch (t.Kind)
        {
            case CaptureKind.Region:
                return t.Region;
            case CaptureKind.Window:
            {
                if (t.Window == null || t.Monitor == null) return null;
                var inter = t.Window.Bounds.Intersect(t.Monitor.Bounds);
                if (inter.IsEmpty) return null;
                var rel = inter.Offset(-t.Monitor.Bounds.X, -t.Monitor.Bounds.Y);
                return RegionMath.Normalize(rel, t.Monitor.Bounds.Width, t.Monitor.Bounds.Height);
            }
            default:
                return null;
        }
    }

    /// <summary>仮想デスクトップ座標での取り込み範囲（gdigrab・x11grab 用）。</summary>
    internal static PixelRect AbsoluteRect(CaptureTarget t)
    {
        switch (t.Kind)
        {
            case CaptureKind.Monitor:
            {
                var mon = t.Monitor ?? throw new ArgumentException("モニターの指定がありません", nameof(t));
                return mon.Bounds.ToEvenSize();
            }
            case CaptureKind.Region:
            {
                var mon = t.Monitor ?? throw new ArgumentException("モニターの指定がありません", nameof(t));
                return t.Region.Offset(mon.Bounds.X, mon.Bounds.Y).ToEvenSize();
            }
            case CaptureKind.Window:
            {
                var win = t.Window ?? throw new ArgumentException("ウィンドウの指定がありません", nameof(t));
                var r = win.Bounds;
                if (t.Monitor != null)
                {
                    var inter = r.Intersect(t.Monitor.Bounds);
                    if (!inter.IsEmpty) r = inter;
                }
                return r.ToEvenSize();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(t), t.Kind, null);
        }
    }
}
