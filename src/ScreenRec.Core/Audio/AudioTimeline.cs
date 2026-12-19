namespace ScreenRec.Core.Audio;

public readonly record struct AudioFormat(int SampleRate, int Channels)
{
    public override string ToString() => $"{SampleRate}Hz {Channels}ch";
}

/// <summary>取り込んだ音声のひとかたまり。samples は 32bit 浮動小数のインターリーブ、timestamp は Stopwatch.GetTimestamp() の値。</summary>
public delegate void AudioPacketHandler(ReadOnlySpan<float> interleaved, long stopwatchTimestamp);

/// <summary>音声の取り込み元（PC の音、マイク、試験用の合成音）。形式は生存期間中変わらない。</summary>
public interface IAudioCaptureSource : IDisposable
{
    string Name { get; }
    AudioFormat Format { get; }
    event AudioPacketHandler? PacketAvailable;
    void Start();
    void Stop();
}

public sealed record AudioTimelineStats(long Packets, long Reanchors, long ZeroFilledFrames, long InsertedSilenceFrames, long DroppedFrames, long AdjustedFrames, long OverflowFrames)
{
    public override string ToString() =>
        $"packets={Packets} reanchors={Reanchors} zeroFilled={ZeroFilledFrames} inserted={InsertedSilenceFrames} dropped={DroppedFrames} adjusted={AdjustedFrames} overflow={OverflowFrames}";
}

/// <summary>
/// 取り込んだ音声を「録画開始（T0）からのフレーム番号」に並べるための入れ物。
/// 書き込み側は届いた時刻を添えて音声を入れ、読み出し側は先頭から順に必要な数だけ取り出す。
/// 音が届いていない区間は無音で埋める。機器の時計のずれは 1 回に 1 フレームずつ、聞こえない形で直す。
/// </summary>
public sealed class AudioTimeline
{
    /// <summary>これ以上音が途切れたら、届いた時刻を基準に並べ直す。</summary>
    public const double ReanchorGapSeconds = 0.4;
    /// <summary>ずれの測定をまとめる間隔。</summary>
    public const double WindowSeconds = 1.0;
    /// <summary>これを超えるずれは、少しずつではなく一度に直す。</summary>
    public const double HardThresholdSeconds = 0.1;
    /// <summary>これを超えるずれは、少しずつ直す。</summary>
    public const double SoftThresholdSeconds = 0.003;
    /// <summary>並べ始めてからこの時間だけ様子を見て、最初の位置を合わせ直す。</summary>
    public const double SettleSeconds = 0.1;

    private readonly object _gate = new();
    private readonly int _rate;
    private readonly int _channels;
    private readonly float[] _buf;
    private readonly int _capacityFrames;
    private int _head;          // 最も古いフレームの位置（フレーム単位）
    private int _count;         // 入っているフレーム数
    private long _fifoStart;    // 最も古いフレームの番号（T0 からの通し番号）
    private long _emitted;      // 次に読み出すフレームの番号

    private bool _anchored;
    private bool _settling;
    private double _anchorTime;
    private double _lastArrival;
    private double _winStart;
    private double _winMin = double.MaxValue;
    private long _pendingAdjust; // 正: 足す、負: 捨てる

    private float _peak;
    private long _packets, _reanchors, _zeroFilled, _inserted, _dropped, _adjusted, _overflow;

    public AudioTimeline(int sampleRate, int channels, double capacitySeconds = 10.0)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        _rate = sampleRate;
        _channels = channels;
        _capacityFrames = Math.Max(sampleRate, (int)(sampleRate * capacitySeconds));
        _buf = new float[(long)_capacityFrames * channels];
    }

    public int SampleRate => _rate;
    public int Channels => _channels;

    public long EmittedFrames
    {
        get { lock (_gate) return _emitted; }
    }

    public int BufferedFrames
    {
        get { lock (_gate) return _count; }
    }

    public AudioTimelineStats GetStats()
    {
        lock (_gate) return new AudioTimelineStats(_packets, _reanchors, _zeroFilled, _inserted, _dropped, _adjusted, _overflow);
    }

    /// <summary>前回の呼び出し以降の最大振幅（0〜1 程度）を返して、記録を消す。レベル表示用。</summary>
    public float TakePeak()
    {
        lock (_gate)
        {
            float p = _peak;
            _peak = 0;
            return p;
        }
    }

    /// <summary>音声のかたまりを入れる。arrivalSeconds は T0 からの経過秒（このかたまりが届いた時刻）。</summary>
    public void Write(ReadOnlySpan<float> interleaved, double arrivalSeconds, float gain = 1f)
    {
        int n = interleaved.Length / _channels;
        if (n <= 0) return;

        lock (_gate)
        {
            _packets++;
            double nowFrames = arrivalSeconds * _rate;

            bool reanchor = !_anchored || arrivalSeconds - _lastArrival > ReanchorGapSeconds;
            _lastArrival = arrivalSeconds;
            if (reanchor)
            {
                long start = (long)Math.Round(nowFrames) - n;
                long end = _fifoStart + _count;
                if (start < end) start = end;
                if (start < _emitted) start = _emitted;
                if (_count == 0) _fifoStart = start;
                else if (start > end) AppendSilence(start - end);
                if (_anchored) _reanchors++;
                _anchored = true;
                _settling = true;
                _anchorTime = arrivalSeconds;
                _winMin = double.MaxValue;
                _winStart = arrivalSeconds;
                _pendingAdjust = 0;
            }

            // 読み出し側が先へ進んでしまっていたら（音が遅れて届いた）、読み出し位置から続ける
            if (_count == 0 && _emitted > _fifoStart) _fifoStart = _emitted;

            // ずれの補正。かたまりを 1〜4 フレームだけ伸び縮みさせて並べる（補間するので音は途切れない）
            int step = n >= 16 ? AdjustStep(_pendingAdjust) : 0;
            if (step != 0)
            {
                int delta = _pendingAdjust > 0 ? step : -step;
                AppendStretched(interleaved, n, n + delta, gain);
                _pendingAdjust -= delta;
                _adjusted += step;
            }
            else
            {
                AppendFrames(interleaved[..(n * _channels)], gain);
            }

            // 「届いた時刻」と「並べた位置の末尾」の差。0 が理想、正なら並びが遅れている
            double lead = nowFrames - (_fifoStart + _count);
            if (lead < _winMin) _winMin = lead;
            if (_settling)
            {
                if (arrivalSeconds - _anchorTime >= SettleSeconds)
                {
                    // 最初のかたまりは遅れて届いていることが多い。少し様子を見て、いちばん早く届いたものに位置を合わせる。
                    // この時点ではまだ読み出しが追いついていないので、並び全体をずらすだけで済む
                    long shifted = _fifoStart + (long)Math.Round(_winMin);
                    _fifoStart = Math.Max(shifted, _emitted);
                    _settling = false;
                    _winMin = double.MaxValue;
                    _winStart = arrivalSeconds;
                }
            }
            else if (arrivalSeconds - _winStart >= WindowSeconds)
            {
                double m = _winMin;
                double hard = HardThresholdSeconds * _rate;
                double soft = SoftThresholdSeconds * _rate;
                if (m > hard)
                {
                    long add = (long)m;
                    AppendSilence(add);
                    _inserted += add;
                    _pendingAdjust = 0;
                }
                else if (m < -hard)
                {
                    long drop = Math.Min((long)(-m), _count);
                    DropNewest((int)drop);
                    _dropped += drop;
                    _pendingAdjust = 0;
                }
                else if (Math.Abs(m) > soft)
                {
                    _pendingAdjust = (long)(m * 0.5);
                }
                _winMin = double.MaxValue;
                _winStart = arrivalSeconds;
            }
        }
    }

    /// <summary>先頭から順に dest を埋める。音が無い区間は 0 で埋める（必ず全部埋まる）。</summary>
    public void Read(Span<float> dest)
    {
        int frames = dest.Length / _channels;
        if (frames <= 0) return;

        lock (_gate)
        {
            int pos = 0;
            if (_count > 0)
            {
                long gap = _fifoStart - _emitted;
                if (gap > 0)
                {
                    int z = (int)Math.Min(frames, gap);
                    dest[..(z * _channels)].Clear();
                    pos = z;
                }
                int take = Math.Min(frames - pos, _count);
                if (take > 0)
                {
                    CopyOut(dest.Slice(pos * _channels, take * _channels), take);
                    pos += take;
                }
            }
            if (pos < frames)
            {
                dest[(pos * _channels)..(frames * _channels)].Clear();
                if (_anchored) _zeroFilled += frames - pos;
            }
            _emitted += frames;
        }
    }

    /// <summary>先頭から frames ぶんを読み捨てる（音声を前へずらす補正用）。</summary>
    public void Discard(long frames)
    {
        if (frames <= 0) return;
        lock (_gate)
        {
            long target = _emitted + frames;
            if (_count > 0)
            {
                long available = _fifoStart + _count - target;
                if (available <= 0)
                {
                    _count = 0;
                    _head = 0;
                    _fifoStart = target;
                }
                else if (target > _fifoStart)
                {
                    int skip = (int)(target - _fifoStart);
                    _head = (_head + skip) % _capacityFrames;
                    _count -= skip;
                    _fifoStart = target;
                }
            }
            _emitted = target;
        }
    }

    private int AdjustStep(long pending)
    {
        long a = Math.Abs(pending);
        if (a == 0) return 0;
        int step = a >= _rate / 25 ? 4 : a >= _rate / 100 ? 2 : 1; // 40ms 以上、10ms 以上、それ未満
        return (int)Math.Min(step, a);
    }

    private void AppendFrames(ReadOnlySpan<float> src, float gain)
    {
        int n = src.Length / _channels;
        if (n > _capacityFrames)
        {
            // 容量より大きいかたまりは、新しい側だけ残す
            int skip = n - _capacityFrames;
            src = src[(skip * _channels)..];
            _overflow += skip;
            _fifoStart += _count + skip;
            _count = 0;
            _head = 0;
            n = _capacityFrames;
        }
        int free = _capacityFrames - _count;
        if (n > free)
        {
            int drop = n - free;
            _head = (_head + drop) % _capacityFrames;
            _count -= drop;
            _fifoStart += drop;
            _overflow += drop;
        }

        int tail = (_head + _count) % _capacityFrames;
        int first = Math.Min(n, _capacityFrames - tail);
        float peak = _peak;
        CopyIn(src[..(first * _channels)], tail, gain, ref peak);
        if (first < n) CopyIn(src[(first * _channels)..], 0, gain, ref peak);
        _peak = peak;
        _count += n;
    }

    private void CopyIn(ReadOnlySpan<float> src, int frameIndex, float gain, ref float peak)
    {
        var dst = _buf.AsSpan(frameIndex * _channels, src.Length);
        if (gain == 1f)
        {
            src.CopyTo(dst);
            for (int i = 0; i < src.Length; i++)
            {
                float a = Math.Abs(src[i]);
                if (a > peak) peak = a;
            }
        }
        else
        {
            for (int i = 0; i < src.Length; i++)
            {
                float v = src[i] * gain;
                dst[i] = v;
                float a = Math.Abs(v);
                if (a > peak) peak = a;
            }
        }
    }

    private void CopyOut(Span<float> dest, int frames)
    {
        int first = Math.Min(frames, _capacityFrames - _head);
        _buf.AsSpan(_head * _channels, first * _channels).CopyTo(dest);
        if (first < frames)
            _buf.AsSpan(0, (frames - first) * _channels).CopyTo(dest[(first * _channels)..]);
        _head = (_head + frames) % _capacityFrames;
        _count -= frames;
        _fifoStart += frames;
        if (_count == 0) _head = 0;
    }

    private void AppendSilence(long frames)
    {
        if (frames <= 0) return;
        if (_count == 0)
        {
            _fifoStart += frames;
            return;
        }
        long free = _capacityFrames - _count;
        if (frames >= free)
        {
            // 入りきらないほど長い無音: 古い音は読み出しに間に合わないので捨て、位置だけ進める
            _overflow += _count;
            _fifoStart += _count + frames;
            _count = 0;
            _head = 0;
            return;
        }
        int n = (int)frames;
        int tail = (_head + _count) % _capacityFrames;
        int first = Math.Min(n, _capacityFrames - tail);
        _buf.AsSpan(tail * _channels, first * _channels).Clear();
        if (first < n) _buf.AsSpan(0, (n - first) * _channels).Clear();
        _count += n;
    }

    /// <summary>n フレームのかたまりを outFrames フレームに伸び縮みさせて入れる（直線補間。両端の値は変えない）。</summary>
    private void AppendStretched(ReadOnlySpan<float> src, int n, int outFrames, float gain)
    {
        float[] tmp = System.Buffers.ArrayPool<float>.Shared.Rent(outFrames * _channels);
        try
        {
            double ratio = (double)(n - 1) / (outFrames - 1);
            for (int i = 0; i < outFrames; i++)
            {
                double pos = i * ratio;
                int i0 = (int)pos;
                if (i0 > n - 1) i0 = n - 1;
                int i1 = Math.Min(i0 + 1, n - 1);
                float frac = (float)(pos - i0);
                for (int c = 0; c < _channels; c++)
                {
                    float a = src[i0 * _channels + c];
                    float b = src[i1 * _channels + c];
                    tmp[i * _channels + c] = a + (b - a) * frac;
                }
            }
            AppendFrames(tmp.AsSpan(0, outFrames * _channels), gain);
        }
        finally
        {
            System.Buffers.ArrayPool<float>.Shared.Return(tmp);
        }
    }

    private void DropNewest(int frames)
    {
        if (frames <= 0) return;
        _count -= Math.Min(frames, _count);
        if (_count == 0) _head = 0;
    }
}
