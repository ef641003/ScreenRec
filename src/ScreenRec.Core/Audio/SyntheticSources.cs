using System.Diagnostics;

namespace ScreenRec.Core.Audio;

/// <summary>
/// 試験用の合成音。実機の取り込みと同じく 10ms ごとに実時間で音声を届ける。
/// BeepOnUtcSeconds を有効にすると、UTC の毎秒ちょうどから 100ms だけ鳴る（音ズレの測定用）。
/// </summary>
public sealed class ToneSource : IAudioCaptureSource
{
    private readonly double _frequency;
    private readonly bool _beepOnUtcSeconds;
    private readonly double _driftPpm;
    private readonly int _jitterMs;
    private readonly float _amplitude;
    private Thread? _thread;
    private volatile bool _running;

    public string Name { get; }
    public AudioFormat Format { get; }
    public event AudioPacketHandler? PacketAvailable;

    /// <param name="driftPpm">機器の時計のずれ（正なら実時間より速くサンプルが出てくる）。</param>
    /// <param name="jitterMs">届く時刻のばらつき（最大値）。</param>
    public ToneSource(string name, AudioFormat format, double frequency = 1000, bool beepOnUtcSeconds = false, double driftPpm = 0, int jitterMs = 0, float amplitude = 0.5f)
    {
        Name = name;
        Format = format;
        _frequency = frequency;
        _beepOnUtcSeconds = beepOnUtcSeconds;
        _driftPpm = driftPpm;
        _jitterMs = jitterMs;
        _amplitude = amplitude;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ToneSource " + Name };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(1000);
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Loop()
    {
        int rate = Format.SampleRate;
        int channels = Format.Channels;
        int packetFrames = rate / 100;
        float[] buf = new float[packetFrames * channels];
        var sw = Stopwatch.StartNew();
        DateTime startUtc = DateTime.UtcNow;
        var random = new Random(12345);
        long produced = 0;
        double phase = 0;
        double phaseStep = 2 * Math.PI * _frequency / rate;
        double deviceRate = rate * (1.0 + _driftPpm / 1_000_000.0);

        while (_running)
        {
            // 機器の時計で見て、いまの時刻までに出ているはずのフレーム数
            long due = (long)(sw.Elapsed.TotalSeconds * deviceRate);
            if (due - produced < packetFrames)
            {
                Thread.Sleep(1);
                continue;
            }
            if (_jitterMs > 0) Thread.Sleep(random.Next(0, _jitterMs + 1));

            while (_running && due - produced >= packetFrames)
            {
                // このかたまりが本当に鳴っていた時刻（届くのが遅れても中身の時刻は変わらない）
                DateTime packetEndUtc = startUtc.AddSeconds((produced + packetFrames) / deviceRate);
                for (int i = 0; i < packetFrames; i++)
                {
                    float v;
                    if (_beepOnUtcSeconds)
                    {
                        double secondsAgo = (packetFrames - 1 - i) / deviceRate;
                        DateTime t = packetEndUtc.AddSeconds(-secondsAgo);
                        double frac = t.Millisecond / 1000.0 + t.Microsecond / 1_000_000.0;
                        v = frac < 0.1 ? (float)(Math.Sin(phase) * _amplitude) : 0f;
                    }
                    else
                    {
                        v = (float)(Math.Sin(phase) * _amplitude);
                    }
                    phase += phaseStep;
                    if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
                    for (int c = 0; c < channels; c++) buf[i * channels + c] = v;
                }
                produced += packetFrames;
                PacketAvailable?.Invoke(buf, Stopwatch.GetTimestamp());
            }
        }
    }
}

/// <summary>何も音を出さない取り込み元（機器が無い環境で、無音の音声トラックを付けるとき用）。</summary>
public sealed class SilentSource : IAudioCaptureSource
{
    public string Name { get; }
    public AudioFormat Format { get; }
#pragma warning disable CS0067 // 仕様上イベントは持つが、発火しない
    public event AudioPacketHandler? PacketAvailable;
#pragma warning restore CS0067

    public SilentSource(string name, AudioFormat format)
    {
        Name = name;
        Format = format;
    }

    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}
