using System.Globalization;
using ScreenRec.Core;
using ScreenRec.Core.Ffmpeg;
using ScreenRec.Core.Recording;

namespace ScreenRec.Tests;

public static class ModelTests
{
    [Test]
    public static void Rect_Intersect_And_EvenSize()
    {
        var a = new PixelRect(0, 0, 100, 100);
        var b = new PixelRect(50, 60, 100, 100);
        Check.Equal(new PixelRect(50, 60, 50, 40), a.Intersect(b));
        Check.True(a.Intersect(new PixelRect(200, 200, 10, 10)).IsEmpty);
        Check.Equal(new PixelRect(3, 5, 800, 600), new PixelRect(3, 5, 801, 601).ToEvenSize());
        Check.True(a.Contains(99, 99));
        Check.False(a.Contains(100, 99));
    }

    [Test]
    public static void Region_Normalize_ClampsIntoMonitor()
    {
        // はみ出した範囲はモニター内に収まり、幅と高さは偶数になる
        var r = RegionMath.Normalize(new PixelRect(1800, 1000, 301, 201), 1920, 1080);
        Check.True(r.Right <= 1920 && r.Bottom <= 1080, r.ToString());
        Check.Equal(0, r.Width % 2);
        Check.Equal(0, r.Height % 2);
        Check.True(r.Width >= RegionMath.MinSize && r.Height >= RegionMath.MinSize);

        // 小さすぎる範囲は最小サイズまで広げる
        var tiny = RegionMath.Normalize(new PixelRect(10, 10, 5, 5), 1920, 1080);
        Check.Equal(RegionMath.MinSize, tiny.Width);
        Check.Equal(RegionMath.MinSize, tiny.Height);

        // 負の座標は 0 に寄せる
        var neg = RegionMath.Normalize(new PixelRect(-50, -20, 400, 300), 1920, 1080);
        Check.Equal(0, neg.X);
        Check.Equal(0, neg.Y);
    }

    [Test]
    public static void Region_FromPoints_AnyDragDirection()
    {
        Check.Equal(new PixelRect(10, 20, 90, 60), RegionMath.FromPoints(100, 80, 10, 20));
        Check.Equal(new PixelRect(10, 20, 90, 60), RegionMath.FromPoints(10, 20, 100, 80));
    }

    [Test]
    public static void Profiles_HaveExpectedValues()
    {
        Check.Equal(4, RecordingProfile.BuiltIn.Count);
        Check.Equal(60, RecordingProfile.Find("smooth")!.Fps);
        Check.Equal(15, RecordingProfile.Find("long")!.Fps);
        Check.Equal(OutputSizeLimit.Fit1080, RecordingProfile.Find("long")!.SizeLimit);
        Check.Equal(QualityLevel.High, RecordingProfile.Find("clip")!.Quality);
        Check.True(RecordingProfile.Find("nope") == null);
    }

    [Test]
    public static void FileNames_MakeUnique_And_Format()
    {
        string dir = Path.Combine(Path.GetTempPath(), "screenrec_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string p = Path.Combine(dir, "rec.mp4");
            Check.Equal(p, FileNames.MakeUnique(p));
            File.WriteAllText(p, "x");
            Check.Equal(Path.Combine(dir, "rec_2.mp4"), FileNames.MakeUnique(p));
            File.WriteAllText(Path.Combine(dir, "rec_2.mp4"), "x");
            Check.Equal(Path.Combine(dir, "rec_3.mp4"), FileNames.MakeUnique(p));
            Check.Equal(Path.Combine(dir, "rec_clip.gif"), FileNames.WithSuffix(p, "clip", ".gif"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
        Check.Equal("rec_20261219_110005", FileNames.NewRecordingBaseName(new DateTime(2026, 12, 19, 11, 0, 5)));
        Check.Equal("01:05", Formatters.Duration(TimeSpan.FromSeconds(65)));
        Check.Equal("1:01:01", Formatters.Duration(TimeSpan.FromSeconds(3661)));
        Check.Equal("1.5 MB", Formatters.Bytes(1024 * 1024 * 3 / 2));
    }
}

public static class SettingsTests
{
    [Test]
    public static void Defaults_AreUsable()
    {
        var s = new AppSettings();
        s.Normalize();
        Check.Equal(30, s.Fps);
        Check.True(s.RecordSystemAudio);
        Check.False(s.RecordMicrophone);
        Check.True(s.SaveFolder.EndsWith("ScreenRec", StringComparison.Ordinal), s.SaveFolder);
        Check.Equal("Ctrl+Alt+R", s.Hotkey);
    }

    [Test]
    public static void Json_RoundTrip_KeepsValues()
    {
        var s = new AppSettings { Fps = 60, Quality = QualityLevel.High, RecordMicrophone = true, MicrophoneDeviceId = "{abc}", AudioOffsetMs = -40, Hotkey = "Ctrl+Shift+F9", SaveFolder = "X" };
        s.ApplyProfile(RecordingProfile.Find("long")!);
        var back = AppSettings.FromJson(s.ToJson());
        Check.Equal(15, back.Fps);
        Check.Equal("long", back.ProfileId);
        Check.Equal(QualityLevel.Light, back.Quality);
        Check.Equal(OutputSizeLimit.Fit1080, back.SizeLimit);
        Check.True(back.RecordMicrophone);
        Check.Equal("{abc}", back.MicrophoneDeviceId);
        Check.Equal(-40, back.AudioOffsetMs);
        Check.Equal("Ctrl+Shift+F9", back.Hotkey);
        Check.Contains("\"Quality\": \"Light\"", s.ToJson());
    }

    [Test]
    public static void BrokenValues_AreRepaired()
    {
        var s = AppSettings.FromJson("{\"Fps\": 7, \"SystemVolume\": 99, \"AudioOffsetMs\": 99999, \"ProfileId\": \"zzz\", \"Hotkey\": \"\"}");
        Check.Equal(30, s.Fps);
        Check.Equal(2.0, s.SystemVolume);
        Check.Equal(2000, s.AudioOffsetMs);
        Check.Equal("standard", s.ProfileId);
        Check.Equal("Ctrl+Alt+R", s.Hotkey);
    }

    [Test]
    public static void Load_BrokenFile_FallsBackToDefaults_And_SaveWorks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "screenrec_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ this is not json");
            var s = AppSettings.Load(path);
            Check.Equal(30, s.Fps);
            s.Fps = 60;
            s.Save(path);
            Check.Equal(60, AppSettings.Load(path).Fps);
            var paths = AppPaths.Resolve(dir);
            Check.Equal(Path.Combine(dir, "data"), paths.DataDir);
            Check.True(Directory.Exists(paths.DataDir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public static class HotkeyTests
{
    [Test]
    public static void Parse_And_Format()
    {
        Check.True(HotkeyGesture.TryParse("Ctrl+Alt+R", out var g));
        Check.Equal(0x52u, g!.VirtualKey);
        Check.Equal(0x3u, g.Modifiers); // Alt(1) + Ctrl(2)
        Check.Equal("Ctrl+Alt+R", g.ToString());

        Check.True(HotkeyGesture.TryParse(" control + shift + f9 ", out var f9));
        Check.Equal(0x78u, f9!.VirtualKey);
        Check.Equal("Ctrl+Shift+F9", f9.ToString());

        Check.True(HotkeyGesture.TryParse("F10", out var f10));
        Check.Equal("F10", f10!.ToString());

        Check.True(HotkeyGesture.TryParse("Win+Shift+PrintScreen", out var ps));
        Check.Equal(0x2Cu, ps!.VirtualKey);
    }

    [Test]
    public static void Parse_RejectsUnusable()
    {
        Check.False(HotkeyGesture.TryParse("", out _));
        Check.False(HotkeyGesture.TryParse("R", out _), "文字キー単独は不可");
        Check.False(HotkeyGesture.TryParse("Ctrl+Alt", out _), "キーが無い");
        Check.False(HotkeyGesture.TryParse("Ctrl+A+B", out _), "キーが 2 つ");
        Check.False(HotkeyGesture.TryParse("Ctrl+F99", out _));
        Check.True(HotkeyGesture.FromVirtualKey(true, false, false, false, 0x41) != null);
        Check.True(HotkeyGesture.FromVirtualKey(false, false, false, false, 0x41) == null);
        Check.True(HotkeyGesture.FromVirtualKey(true, false, false, false, 0x10) == null, "Shift キー自体は不可");
    }
}

public static class FfmpegParsingTests
{
    [Test]
    public static void Progress_Block_IsParsed()
    {
        var p = new ProgressParser();
        ProgressSnapshot? snap = null;
        foreach (string line in new[] { "frame=120", "fps=30.01", "bitrate= 812.3kbits/s", "total_size=409600", "out_time_us=4000000", "dup_frames=3", "drop_frames=1", "speed=1.01x", "progress=continue" })
            snap = p.Feed(line) ?? snap;
        Check.True(snap != null);
        Check.Equal(120L, snap!.Frame);
        Check.InRange(snap.Fps, 30.0, 30.02);
        Check.Equal(409600L, snap.TotalSize);
        Check.InRange(snap.OutTimeSeconds, 3.999, 4.001);
        Check.Equal(3L, snap.DupFrames);
        Check.Equal(1L, snap.DropFrames);
        Check.InRange(snap.Speed, 1.0, 1.02);
        Check.False(snap.End);
        Check.True(p.Feed("progress=end")!.End);
        Check.True(p.Feed("garbage without equals") == null);
        Check.True(p.Feed(null) == null);
    }

    [Test]
    public static void Encoders_And_Words_AreParsed()
    {
        string text = " V....D libx264              libx264 H.264 / AVC\n V....D h264_nvenc           NVIDIA NVENC H.264 encoder (codec h264)\n A....D aac                  AAC (Advanced Audio Coding)\n ------\n";
        var set = FfmpegCapabilities.ParseEncoders(text);
        Check.True(set.Contains("libx264"));
        Check.True(set.Contains("h264_nvenc"));
        Check.True(set.Contains("aac"));
        Check.False(set.Contains("H.264"));
        Check.True(FfmpegCapabilities.HasWord(" ... ddagrab           |->V       Grab Windows Desktop images", "ddagrab"));
        Check.False(FfmpegCapabilities.HasWord(" ... xddagrabx", "ddagrab"));
        Check.Equal("ffmpeg version 9.1", FfmpegCapabilities.FirstLine("ffmpeg version 9.1\nbuilt with gcc"));
    }

    [Test]
    public static void Ffprobe_Json_IsParsed()
    {
        const string json = """
        {"streams":[
          {"index":0,"codec_name":"h264","codec_type":"video","width":1920,"height":1080,"pix_fmt":"yuv420p","r_frame_rate":"60/1","avg_frame_rate":"60000/1001","start_time":"0.000000","duration":"12.500000","nb_frames":"750"},
          {"index":1,"codec_name":"aac","codec_type":"audio","sample_rate":"48000","channels":2,"start_time":"0.000000","duration":"12.480000"}],
         "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"12.500000","size":"3456789"}}
        """;
        var info = Ffprobe.Parse(json);
        Check.Equal(1920, info.Video!.Width);
        Check.Equal(1080, info.Video.Height);
        Check.InRange(info.Video.AvgFps, 59.93, 59.95);
        Check.Equal(60.0, info.Video.RFps);
        Check.Equal(750L, info.Video.FrameCount!.Value);
        Check.Equal(48000, info.Audio!.SampleRate);
        Check.Equal(2, info.Audio.Channels);
        Check.InRange(info.DurationSeconds, 12.49, 12.51);
        Check.Equal(3456789L, info.SizeBytes);
        Check.Equal(0.0, Ffprobe.Rate("0/0"));
    }
}

public static class CommandBuilderTests
{
    private static MonitorInfo Monitor(int adapter = 0, int output = 0, int x = 0, int y = 0, int w = 1920, int h = 1080) => new()
    {
        Handle = 65537, DeviceName = @"\\.\DISPLAY1", Bounds = new PixelRect(x, y, w, h), IsPrimary = true, AdapterIndex = adapter, OutputIndex = output,
    };

    private static RecordPlan Plan(CaptureBackend backend, CaptureTarget target, VideoEncoderKind encoder = VideoEncoderKind.X264, int fps = 30,
        bool cursor = true, OutputSizeLimit limit = OutputSizeLimit.Source, bool gfxDup = false, QualityLevel quality = QualityLevel.Standard) => new()
    {
        Backend = backend,
        Target = target,
        Fps = fps,
        CaptureCursor = cursor,
        Encoder = new EncoderChoice(encoder, 0),
        Quality = quality,
        SizeLimit = limit,
        EpochT0 = 1797650000.123456,
        OutputPath = "out.recording.mp4",
        GfxDupFrames = gfxDup,
    };

    private static string Graph(List<string> args) => args[args.IndexOf("-filter_complex") + 1];

    [Test]
    public static void DdaGrab_Monitor_UsesAdapterAndOutput()
    {
        var args = RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, CaptureTarget.ForMonitor(Monitor(adapter: 1, output: 2)), VideoEncoderKind.Nvenc, fps: 60));
        Check.HasSequence(args, "-init_hw_device", "d3d11va=cap:1");
        Check.HasSequence(args, "-filter_hw_device", "cap");
        string g = Graph(args);
        Check.Contains("ddagrab=output_idx=2:framerate=60:draw_mouse=1,setpts=", g);
        Check.NotContains("video_size", g);
        Check.Contains(",hwdownload,format=bgra,fps=60:start_time=0,", g);
        Check.Contains("format=nv12[v]", g);
        Check.HasSequence(args, "-map", "[v]");
        Check.False(args.Contains("[a]"), "映像用の指定に音声が混ざっている");
        Check.False(args.Contains("-c:a"), "映像用の指定に音声が混ざっている");
        Check.HasSequence(args, "-c:v", "h264_nvenc");
        Check.HasSequence(args, "-bf", "0", "-g", "120");
        Check.HasSequence(args, "-f", "mp4", "-movflags", "+frag_keyframe+delay_moov+default_base_moof", "-flush_packets", "1", "out.recording.mp4");
        Check.Equal("out.recording.mp4", args[^1]);
    }

    [Test]
    public static void DdaGrab_Region_AddsSizeAndOffset()
    {
        var target = CaptureTarget.ForRegion(Monitor(), new PixelRect(100, 50, 801, 601));
        string g = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, cursor: false)));
        Check.Contains("ddagrab=output_idx=0:framerate=30:draw_mouse=0:video_size=800x600:offset_x=100:offset_y=50,", g);
    }

    [Test]
    public static void DdaGrab_Window_FallsBackToWindowRectOnItsMonitor()
    {
        // 2 枚目のモニター（x=1920 から）に載っているウィンドウ
        var mon = Monitor(adapter: 1, output: 0, x: 1920);
        var win = new WindowInfo { Handle = 0x12345, Title = "メモ帳", Bounds = new PixelRect(2000, 100, 801, 601) };
        string g = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, CaptureTarget.ForWindow(win, mon))));
        Check.Contains(":video_size=800x600:offset_x=80:offset_y=100,", g);
    }

    [Test]
    public static void GfxCapture_Window_UsesHandle()
    {
        var win = new WindowInfo { Handle = 123456, Title = "x", Bounds = new PixelRect(0, 0, 640, 480) };
        var args = RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.GfxCapture, CaptureTarget.ForWindow(win, Monitor()), cursor: false, gfxDup: true));
        Check.HasSequence(args, "-init_hw_device", "d3d11va=cap");
        string g = Graph(args);
        Check.Contains("gfxcapture=hwnd=123456:max_framerate=30:capture_cursor=0:width=-2:height=-2:resize_mode=scale_aspect:dup_frames=1,setpts=", g);
        Check.Contains(",hwdownload,format=bgra,", g);
    }

    [Test]
    public static void GfxCapture_Region_UsesCrops()
    {
        var target = CaptureTarget.ForRegion(Monitor(), new PixelRect(100, 50, 800, 600));
        string g = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.GfxCapture, target)));
        Check.Contains("gfxcapture=hmonitor=65537:max_framerate=30:capture_cursor=1:width=-2:height=-2:crop_left=100:crop_top=50:crop_right=1020:crop_bottom=430,", g);
        Check.NotContains("dup_frames", g);
    }

    [Test]
    public static void GdiGrab_Monitor_UsesVirtualDesktopOffsets()
    {
        var mon = Monitor(x: -1920, y: 0);
        var args = RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.GdiGrab, CaptureTarget.ForMonitor(mon)));
        Check.HasSequence(args, "-f", "gdigrab");
        Check.HasSequence(args, "-offset_x", "-1920", "-offset_y", "0", "-video_size", "1920x1080", "-i", "desktop");
        string g = Graph(args);
        // gdigrab のフレームには取り込んだ瞬間の時刻が付いているので、それをそのまま使う
        Check.True(args.Contains("-copyts"), "-copyts が無い");
        Check.True(g.StartsWith("[0:v]setpts='(T-1797650000.123456)/TB',fps=30:start_time=0,", StringComparison.Ordinal), g);
        Check.NotContains("hwdownload", g);
        Check.False(args.Contains("-init_hw_device"));
        Check.Contains("format=yuv420p[v]", g);
    }

    [Test]
    public static void Audio_OneInput_IsResampledToStereo48k()
    {
        var args = RecordCommandBuilder.BuildAudio(new[] { new AudioPipeInput(@"\\.\pipe\a0", 44100, 1) }, "out.recording.m4a");
        Check.HasSequence(args, "-f", "f32le", "-ar", "44100", "-ch_layout", "mono", "-i", @"\\.\pipe\a0");
        Check.HasSequence(args, "-filter_complex", "[0:a]aresample=48000,pan=stereo|c0=c0|c1=c0[a]");
        Check.HasSequence(args, "-map", "[a]", "-c:a", "aac", "-b:a", "160k", "-ar", "48000", "-ac", "2");
        Check.HasSequence(args, "-f", "mp4", "-movflags", "+delay_moov+default_base_moof", "-frag_duration", "1000000", "-flush_packets", "1", "out.recording.m4a");
        Check.False(args.Contains("-c:v"), "音声用の指定に映像が混ざっている");
    }

    [Test]
    public static void Audio_TwoInputs_AreMixed()
    {
        var args = RecordCommandBuilder.BuildAudio(new[] { new AudioPipeInput("p0", 48000, 2), new AudioPipeInput("p1", 48000, 6) }, "o.m4a");
        Check.HasSequence(args, "-ch_layout", "stereo", "-i", "p0");
        Check.HasSequence(args, "-ch_layout", "5.1", "-i", "p1");
        string g = args[args.IndexOf("-filter_complex") + 1];
        Check.Contains("[0:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a0];", g);
        Check.Contains("[1:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a1];", g);
        Check.True(g.EndsWith("[a0][a1]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.95:level=0[a]", StringComparison.Ordinal), g);
        Check.Equal("7c", RecordCommandBuilder.ChannelLayout(7));
        Check.Equal("7.1", RecordCommandBuilder.ChannelLayout(8));
        Check.Throws<ArgumentException>(() => RecordCommandBuilder.BuildAudio(Array.Empty<AudioPipeInput>(), "o"));
        var three = new[] { new AudioPipeInput("a", 48000, 2), new AudioPipeInput("b", 48000, 2), new AudioPipeInput("c", 48000, 2) };
        Check.Throws<ArgumentException>(() => RecordCommandBuilder.BuildAudio(three, "o"));
    }

    [Test]
    public static void NoInputThreadQueueOption_ForFfmpeg9()
    {
        // FFmpeg 9 は入力に付けた -thread_queue_size をエラーにする（録画がまったく始まらなくなる）
        var mon = CaptureTarget.ForMonitor(Monitor());
        foreach (var backend in new[] { CaptureBackend.DdaGrab, CaptureBackend.GfxCapture, CaptureBackend.GdiGrab, CaptureBackend.X11Grab, CaptureBackend.TestSrc })
            Check.False(RecordCommandBuilder.BuildVideo(Plan(backend, mon)).Contains("-thread_queue_size"), backend.ToString());
        var audio = RecordCommandBuilder.BuildAudio(new[] { new AudioPipeInput("p0", 48000, 2), new AudioPipeInput("p1", 44100, 1) }, "o.m4a");
        Check.False(audio.Contains("-thread_queue_size"), "音声");
    }

    [Test]
    public static void SetPts_UsesInvariantNumberFormat()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // 小数点がカンマの文化圏でも崩れないこと
            string g = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, CaptureTarget.ForMonitor(Monitor()))));
            Check.Contains("setpts='(T+st(1,if(eq(N,0),time(0)-1797650000.123456-T,if(lt(T-STARTT,2),min(ld(1),time(0)-1797650000.123456-T),ld(1)))))/TB'", g);
            string gdi = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.GdiGrab, CaptureTarget.ForMonitor(Monitor()))));
            Check.Contains("setpts='(T-1797650000.123456)/TB'", gdi);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Test]
    public static void SizeLimit_And_Quality_ChangeArgs()
    {
        var target = CaptureTarget.ForMonitor(Monitor());
        string g1080 = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, limit: OutputSizeLimit.Fit1080)));
        Check.Contains("scale=w='min(iw,1920)':h='min(ih,1080)':force_original_aspect_ratio=decrease:force_divisible_by=2", g1080);
        string g720 = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, limit: OutputSizeLimit.Fit720)));
        Check.Contains("min(iw,1280)", g720);
        string gsrc = Graph(RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target)));
        Check.Contains(",scale=out_color_matrix=bt709:out_range=tv,format=", gsrc);

        var light = RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, VideoEncoderKind.Nvenc, quality: QualityLevel.Light));
        Check.HasSequence(light, "-cq", "28");
        var high = RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, VideoEncoderKind.X264, fps: 60, quality: QualityLevel.High));
        Check.HasSequence(high, "-preset", "superfast", "-crf", "19");
        var amf = EncoderSpecs.BuildArgs(new EncoderChoice(VideoEncoderKind.Amf, 0), QualityLevel.Standard, 30);
        Check.HasSequence(amf, "-rc", "cqp", "-qp_i", "24", "-qp_p", "26", "-qp_b", "28");
        var amfMin = EncoderSpecs.BuildArgs(new EncoderChoice(VideoEncoderKind.Amf, 2), QualityLevel.Standard, 30);
        Check.Equal(6, amfMin.Count); // -c:v h264_amf -bf 0 -g 60
    }

    [Test]
    public static void InvalidPlans_AreRejected()
    {
        var target = CaptureTarget.ForMonitor(Monitor());
        Check.Throws<ArgumentException>(() => RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.DdaGrab, target, VideoEncoderKind.Auto)));
        Check.Throws<ArgumentException>(() => RecordCommandBuilder.BuildVideo(Plan(CaptureBackend.Auto, target)));
    }

    [Test]
    public static void Backends_AutoOrder_And_Candidates()
    {
        var caps = new FfmpegCapabilities { HasDdaGrab = true, HasGfxCapture = true, HasGdiGrab = true };
        var mon = Monitor();
        var win = new WindowInfo { Handle = 1, Title = "w", Bounds = new PixelRect(0, 0, 100, 100) };
        var forMonitor = RecordingSession.AutoBackends(CaptureTarget.ForMonitor(mon), caps, windows: true);
        Check.Equal("DdaGrab,GfxCapture,GdiGrab", string.Join(",", forMonitor));
        var forWindow = RecordingSession.AutoBackends(CaptureTarget.ForWindow(win, mon), caps, windows: true);
        Check.Equal("GfxCapture,DdaGrab,GdiGrab", string.Join(",", forWindow));
        var noGfx = RecordingSession.AutoBackends(CaptureTarget.ForWindow(win, mon), new FfmpegCapabilities { HasDdaGrab = true, HasGdiGrab = true }, windows: true);
        Check.Equal("DdaGrab,GdiGrab", string.Join(",", noGfx));

        var encoders = new[] { new EncoderChoice(VideoEncoderKind.Nvenc, 0), new EncoderChoice(VideoEncoderKind.Amf, 1), new EncoderChoice(VideoEncoderKind.X264, 0) };
        var cands = RecordingSession.BuildCandidates(forMonitor, encoders);
        Check.Equal(6, cands.Count);
        Check.Equal(CaptureBackend.DdaGrab, cands[0].Backend);
        Check.Equal(VideoEncoderKind.Nvenc, cands[0].Encoder.Kind);
        Check.Equal(CaptureBackend.DdaGrab, cands[1].Backend);
        Check.Equal(VideoEncoderKind.X264, cands[1].Encoder.Kind);
        var onlyX264 = RecordingSession.BuildCandidates(forMonitor, new[] { new EncoderChoice(VideoEncoderKind.X264, 0) });
        Check.Equal(3, onlyX264.Count);
        Check.Equal(0, RecordingSession.BuildCandidates(forMonitor, Array.Empty<EncoderChoice>()).Count);
    }

    [Test]
    public static void Export_Commands()
    {
        var remux = ExportCommandBuilder.Remux("in.recording.mp4", null, "out.mp4");
        Check.HasSequence(remux, "-i", "in.recording.mp4", "-map", "0", "-c", "copy", "-movflags", "+faststart", "out.mp4");
        var merge = ExportCommandBuilder.Remux("v.recording.mp4", "a.recording.m4a", "out.mp4");
        Check.HasSequence(merge, "-i", "v.recording.mp4", "-i", "a.recording.m4a", "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-movflags", "+faststart", "out.mp4");
        Check.Equal("x.recording.m4a", FileNames.AudioTempFor("x.recording.mp4"));

        var copy = ExportCommandBuilder.Build(new ExportRequest { Kind = ExportKind.TrimCopy, InputPath = "a.mp4", OutputPath = "b.mp4", StartSeconds = 1.5, EndSeconds = 4 });
        Check.HasSequence(copy, "-ss", "1.500", "-t", "2.500", "-i", "a.mp4");
        Check.HasSequence(copy, "-c", "copy");

        var exact = ExportCommandBuilder.Build(new ExportRequest { Kind = ExportKind.TrimAccurate, InputPath = "a.mp4", OutputPath = "b.mp4", StartSeconds = 0, EndSeconds = 3 });
        Check.HasSequence(exact, "-c:v", "libx264", "-preset", "fast", "-crf", "18");
        Check.HasSequence(exact, "-map", "0:a?");

        var light = ExportCommandBuilder.Build(new ExportRequest { Kind = ExportKind.LightMp4, InputPath = "a.mp4", OutputPath = "b.mp4", StartSeconds = 0, EndSeconds = 3, MaxWidth = 1280, Fps = 30 });
        Check.HasSequence(light, "-vf", "fps=30,scale=w='min(iw,1280)':h=-2:flags=lanczos");

        var gif = ExportCommandBuilder.Build(new ExportRequest { Kind = ExportKind.Gif, InputPath = "a.mp4", OutputPath = "b.gif", StartSeconds = 2, EndSeconds = 5, MaxWidth = 640, Fps = 15 });
        string graph = gif[gif.IndexOf("-filter_complex") + 1];
        Check.Contains("fps=15,scale=w='min(iw,640)':h=-1:flags=lanczos,split[s0][s1]", graph);
        Check.Contains("palettegen=stats_mode=diff", graph);
        Check.HasSequence(gif, "-loop", "0", "b.gif");

        Check.Throws<ArgumentException>(() => ExportCommandBuilder.Build(new ExportRequest { Kind = ExportKind.Gif, InputPath = "a", OutputPath = "b", StartSeconds = 5, EndSeconds = 5 }));
    }
}
