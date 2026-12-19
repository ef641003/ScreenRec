using System.Runtime.InteropServices;

namespace ScreenRec.Core.Audio;

/// <summary>
/// AudioTimeline の音声を、実時間に合わせて FFmpeg のパイプへ書き出す。
/// 「T0 から now 秒たったら、now × サンプルレート 個のフレームを書き終えている」状態を保つので、
/// FFmpeg 側ではサンプルの通し番号がそのまま時刻になる。
/// </summary>
public sealed class AudioPipeWriter
{
    private readonly AudioTimeline _timeline;
    private readonly Func<double> _elapsedSeconds;
    private readonly long _shiftFrames;
    private readonly ILog _log;
    private readonly string _name;
    private readonly double _latencySeconds;
    private double _stopAtSeconds = double.NaN;

    /// <summary>停止の指示を受けてから、遅れて届く音を待つ時間（秒）。</summary>
    public const double StopGraceSeconds = 0.1;

    public long FramesWritten { get; private set; }

    /// <param name="latencySeconds">取り込みの遅れを吸収するための余裕。届くのが遅れた音を待つ時間。</param>
    /// <param name="offsetSeconds">音ズレの補正。正の値で音声を遅らせる。</param>
    public AudioPipeWriter(AudioTimeline timeline, Func<double> elapsedSeconds, double latencySeconds, double offsetSeconds, ILog log, string name)
    {
        _timeline = timeline;
        _elapsedSeconds = elapsedSeconds;
        _latencySeconds = latencySeconds;
        _shiftFrames = (long)Math.Round(offsetSeconds * timeline.SampleRate);
        _log = log;
        _name = name;
    }

    /// <summary>
    /// 録画を止める時刻（T0 からの秒）を伝える。遅れて届く音を少し待ったあと、その時刻ぶんまで書いて Run を終える。
    /// これで音声の長さが映像とそろう。
    /// </summary>
    public void RequestStopAt(double elapsedSeconds) => Volatile.Write(ref _stopAtSeconds, elapsedSeconds);

    /// <summary>パイプが閉じられるか、取り消されるまで書き続ける（呼び出したスレッドを使う）。</summary>
    public void Run(Stream pipe, CancellationToken ct)
    {
        int rate = _timeline.SampleRate;
        int channels = _timeline.Channels;
        int chunkFrames = Math.Max(256, rate / 20); // 50ms ずつ
        float[] buf = new float[chunkFrames * channels];
        long written = 0;

        try
        {
            if (_shiftFrames > 0)
            {
                // 音声を遅らせる: 先頭に無音を足す
                long remaining = _shiftFrames;
                Array.Clear(buf);
                while (remaining > 0 && !ct.IsCancellationRequested)
                {
                    int n = (int)Math.Min(chunkFrames, remaining);
                    pipe.Write(MemoryMarshal.AsBytes(buf.AsSpan(0, n * channels)));
                    remaining -= n;
                    written += n;
                }
            }
            else if (_shiftFrames < 0)
            {
                // 音声を進める: 先頭を読み捨てる
                _timeline.Discard(-_shiftFrames);
            }

            // 音声を遅らせる設定のときは、先頭に足した無音のぶんだけ先に進んでいる。目標に負の補正だけを入れておけば、
            // 「経過時間ぶんより多くは書かない」状態を保てる
            long negativeShift = Math.Min(0, _shiftFrames);
            while (!ct.IsCancellationRequested)
            {
                double now = _elapsedSeconds();
                double stopAt = Volatile.Read(ref _stopAtSeconds);
                bool final = !double.IsNaN(stopAt) && now >= stopAt + StopGraceSeconds;
                long target = final
                    ? (long)Math.Floor(stopAt * rate) + negativeShift
                    : (long)Math.Floor((Math.Min(now, double.IsNaN(stopAt) ? now : stopAt) - _latencySeconds) * rate) + negativeShift;
                while (written < target && !ct.IsCancellationRequested)
                {
                    int n = (int)Math.Min(chunkFrames, target - written);
                    var span = buf.AsSpan(0, n * channels);
                    _timeline.Read(span);
                    pipe.Write(MemoryMarshal.AsBytes(span));
                    written += n;
                    FramesWritten = written;
                }
                if (final) break;
                Thread.Sleep(5);
            }
            pipe.Flush();
        }
        catch (IOException)
        {
            // FFmpeg が先に終わってパイプが閉じた。通常の終わり方
        }
        catch (ObjectDisposedException)
        {
            // 停止処理でパイプを閉じた
        }
        catch (Exception ex)
        {
            _log.Error($"音声の書き出しで失敗しました（{_name}）", ex);
        }
        finally
        {
            FramesWritten = written;
        }
    }
}
