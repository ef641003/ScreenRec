using System.Runtime.InteropServices;
using ScreenRec.Core;
using ScreenRec.Core.Audio;

namespace ScreenRec.Tests;

/// <summary>
/// 音声の時刻合わせ（AudioTimeline）を、仮想の時計で確かめる試験。
/// 取り込んだサンプルの値に「機器側の通し番号 + 1」を入れておき、読み出した位置と比べて、どれだけずれて並んだかを測る。
/// </summary>
public static class AudioTimelineTests
{
    private const int Rate = 48000;
    private const int Packet = 480; // 10ms

    private sealed class Sim
    {
        public readonly AudioTimeline Timeline = new(Rate, 1);
        public readonly List<float> Output = new();
        private long _captured;
        private readonly double _readerLatency;

        public Sim(double readerLatency = 0.15) => _readerLatency = readerLatency;

        public long Captured => _captured;

        public void Deliver(double arrival, int frames = Packet)
        {
            var buf = new float[frames];
            for (int i = 0; i < frames; i++) buf[i] = _captured + i + 1;
            _captured += frames;
            Timeline.Write(buf, arrival);
        }

        /// <summary>書き出し役と同じく「now - 余裕」の位置まで読み出す。</summary>
        public void ReadUntil(double now)
        {
            long target = (long)Math.Floor((now - _readerLatency) * Rate);
            int need = (int)(target - Output.Count);
            if (need <= 0) return;
            var buf = new float[need];
            Timeline.Read(buf);
            Output.AddRange(buf);
        }

        /// <summary>
        /// 出力の中で、値が飛んでいる箇所の数。無音との境目は数えない。
        /// ずれの補正中は 1 かたまりを 1% 以内で伸び縮みさせるので、増え方が 1 からわずかに外れるのは正常。
        /// </summary>
        public int CountDiscontinuities(int from = 0)
        {
            int count = 0;
            for (int i = Math.Max(1, from); i < Output.Count; i++)
            {
                float a = Output[i - 1], b = Output[i];
                if (a > 0 && b > 0 && Math.Abs(b - a - 1f) > 0.05f) count++;
            }
            return count;
        }

        public int CountZerosBetween(int from, int to)
        {
            int count = 0;
            for (int i = from; i < Math.Min(to, Output.Count); i++)
                if (Output[i] == 0) count++;
            return count;
        }
    }

    [Test]
    public static void Steady_Stream_IsPlacedExactly()
    {
        var sim = new Sim();
        for (int p = 0; p < 500; p++)
        {
            double t = (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        sim.ReadUntil(5.3);
        // 機器の k 番目のサンプルが、ちょうど k 番目の位置に並ぶ
        for (int j = 0; j < 240000 - Packet; j++)
            if (sim.Output[j] != j + 1) Check.Fail($"位置 {j} の値が {sim.Output[j]}（期待 {j + 1}）");
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.Reanchors);
        Check.Equal(0L, stats.AdjustedFrames);
        Check.Equal(0L, stats.DroppedFrames);
        Check.Equal(0L, stats.InsertedSilenceFrames);
        Check.Equal(0, sim.CountDiscontinuities());
    }

    [Test]
    public static void Jitter_DoesNotBreakContinuity()
    {
        var sim = new Sim();
        var random = new Random(7);
        for (int p = 0; p < 2000; p++) // 20 秒
        {
            double ideal = (p + 1) * 0.01;
            double t = ideal + random.NextDouble() * 0.008;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.Reanchors);
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
        Check.Equal(0L, stats.InsertedSilenceFrames, stats.ToString());
        Check.Equal(0, sim.CountZerosBetween(Rate, sim.Output.Count), "途中に無音が入っている");
        // 補正は補間で行うので、音の飛びは 1 つも無い
        Check.Equal(0, sim.CountDiscontinuities(), stats.ToString());
        // 最後の 1 秒の並びは、理想の位置から 4ms 以内
        for (int j = sim.Output.Count - Rate; j < sim.Output.Count; j += 997)
        {
            double err = (j - (sim.Output[j] - 1)) / Rate;
            Check.InRange(err, -0.004, 0.009, $"位置 {j}");
        }
    }

    [Test]
    public static void Silence_Gap_IsFilledWithZeros_And_AudioResumesAtRightTime()
    {
        var sim = new Sim();
        double t = 0;
        for (int p = 0; p < 100; p++) // 1 秒ぶん
        {
            t = (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        // 2 秒間、何も届かない（PC で何も鳴っていない）。読み出しは進む
        for (int k = 1; k <= 200; k++) sim.ReadUntil(1.0 + k * 0.01);
        // 3.00 秒から再開
        for (int p = 0; p < 100; p++)
        {
            t = 3.0 + (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        sim.ReadUntil(4.5);

        Check.Equal(1L, sim.Timeline.GetStats().Reanchors);
        // 1 秒ぶんの音 → 無音 → 3.00 秒の位置から続き
        Check.Equal((float)Rate, sim.Output[Rate - 1]);
        Check.Equal(2 * Rate, sim.CountZerosBetween(Rate, 3 * Rate));
        Check.Equal((float)(Rate + 1), sim.Output[3 * Rate]);
        Check.Equal(0, sim.CountDiscontinuities());
    }

    [Test]
    public static void Clock_Drift_Fast_IsCorrectedGradually()
    {
        // 機器の時計が 500ppm 速い: 60 秒で 30ms ぶん多くサンプルが出てくる
        var sim = new Sim();
        const double ppm = 500;
        double period = 0.01 / (1 + ppm / 1e6);
        int packets = (int)(60.0 / period);
        for (int p = 0; p < packets; p++)
        {
            double t = (p + 1) * period;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.Reanchors, stats.ToString());
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
        Check.Equal(0L, stats.InsertedSilenceFrames, stats.ToString());
        // 30ms（1440 フレーム）前後を 1 フレームずつ間引いている
        Check.InRange(stats.AdjustedFrames, 900, 2000, stats.ToString());
        // 並びの末尾は、実時間から 6ms 以内に保たれている
        double lead = packets * period * Rate - (sim.Timeline.EmittedFrames + sim.Timeline.BufferedFrames);
        Check.InRange(lead / Rate, -0.006, 0.006, "末尾のずれ（秒）");
    }

    [Test]
    public static void Clock_Drift_Slow_IsCorrectedGradually()
    {
        var sim = new Sim();
        const double ppm = -500;
        double period = 0.01 / (1 + ppm / 1e6);
        int packets = (int)(60.0 / period);
        for (int p = 0; p < packets; p++)
        {
            double t = (p + 1) * period;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
        Check.Equal(0L, stats.InsertedSilenceFrames, stats.ToString());
        Check.InRange(stats.AdjustedFrames, 900, 2000, stats.ToString());
        double lead = packets * period * Rate - (sim.Timeline.EmittedFrames + sim.Timeline.BufferedFrames);
        Check.InRange(lead / Rate, -0.006, 0.006, "末尾のずれ（秒）");
        Check.Equal(0, sim.CountZerosBetween(Rate, sim.Output.Count), "途中に無音が入っている");
    }

    [Test]
    public static void Burst_After_ShortStall_KeepsAllAudio()
    {
        var sim = new Sim();
        double t = 0;
        for (int p = 0; p < 100; p++)
        {
            t = (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        // 80ms 止まってから、たまっていた 8 個が一度に届く
        for (int k = 1; k <= 8; k++) sim.ReadUntil(1.0 + k * 0.01);
        for (int k = 0; k < 8; k++) sim.Deliver(1.0805);
        for (int p = 0; p < 300; p++)
        {
            t = 1.08 + (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.Reanchors, stats.ToString());
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
        Check.Equal(0L, stats.InsertedSilenceFrames, stats.ToString());
        Check.Equal(0L, stats.ZeroFilledFrames, stats.ToString());
        Check.Equal(0, sim.CountDiscontinuities());
        Check.Equal(0, sim.CountZerosBetween(1, sim.Output.Count));
    }

    [Test]
    public static void Late_Audio_ContinuesFromReaderPosition_And_Recovers()
    {
        // 余裕が 50ms しかないのに 120ms 止まる → 読み出しが追い越す。その後も壊れずに続き、ずれは少しずつ戻る
        var sim = new Sim(readerLatency: 0.05);
        double t = 0;
        for (int p = 0; p < 100; p++)
        {
            t = (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        for (int k = 1; k <= 12; k++) sim.ReadUntil(1.0 + k * 0.01);
        for (int k = 0; k < 12; k++) sim.Deliver(1.1205);
        for (int p = 0; p < 3000; p++) // 30 秒
        {
            t = 1.12 + (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        var stats = sim.Timeline.GetStats();
        Check.True(stats.ZeroFilledFrames > 0, "追い越しが起きていない");
        Check.Equal(0L, stats.Reanchors, stats.ToString());
        double lead = t * Rate - (sim.Timeline.EmittedFrames + sim.Timeline.BufferedFrames);
        Check.InRange(lead / Rate, -0.006, 0.006, "30 秒後のずれ（秒） " + stats);
        Check.Equal(sim.Output.Count, (int)sim.Timeline.EmittedFrames);
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
    }

    [Test]
    public static void First_Packet_Delayed_IsRealignedWithoutTouchingSamples()
    {
        // 最初のかたまりだけ 8ms 遅れて届く（よくある状況）。様子見のあと、並び全体が正しい位置へ戻る
        var sim = new Sim();
        sim.Deliver(0.018);
        for (int p = 1; p < 300; p++)
        {
            double t = (p + 1) * 0.01;
            sim.Deliver(t);
            sim.ReadUntil(t);
        }
        sim.ReadUntil(3.3);
        var stats = sim.Timeline.GetStats();
        Check.Equal(0L, stats.AdjustedFrames, stats.ToString());
        Check.Equal(0L, stats.DroppedFrames, stats.ToString());
        for (int j = 0; j < 100000; j += 331)
            if (sim.Output[j] != j + 1) Check.Fail($"位置 {j} の値が {sim.Output[j]}（期待 {j + 1}）");
    }

    [Test]
    public static void Drift_Correction_IsSmooth_ForARealWaveform()
    {
        // 1kHz の正弦波を 300ppm ずれた機器から 30 秒取り込む。補正が入っても波形に段差（クリック）ができないこと
        const int rate = 16000;
        var tl = new AudioTimeline(rate, 1);
        const double ppm = 300;
        double period = 0.01 / (1 + ppm / 1e6);
        int packets = (int)(30.0 / period);
        var output = new List<float>();
        var buf = new float[160];
        long n = 0;
        for (int p = 0; p < packets; p++)
        {
            for (int i = 0; i < buf.Length; i++, n++) buf[i] = (float)Math.Sin(2 * Math.PI * 1000 * n / rate);
            double t = (p + 1) * period;
            tl.Write(buf, t);
            long target = (long)Math.Floor((t - 0.15) * rate);
            int need = (int)(target - output.Count);
            if (need > 0)
            {
                var o = new float[need];
                tl.Read(o);
                output.AddRange(o);
            }
        }
        Check.True(tl.GetStats().AdjustedFrames > 50, "補正が働いていない: " + tl.GetStats());
        // 1kHz・16kHz サンプリングの正弦波は、隣り合うサンプルの差が最大でも 2*sin(π/16)=0.39。段差があればこれを超える
        double maxStep = 0;
        for (int i = rate; i < output.Count; i++) maxStep = Math.Max(maxStep, Math.Abs(output[i] - output[i - 1]));
        Check.InRange(maxStep, 0.3, 0.41, "隣り合うサンプルの差の最大値");
    }

    [Test]
    public static void First_Packet_Late_LeavesSilenceBefore()
    {
        var sim = new Sim();
        for (int p = 0; p < 100; p++)
        {
            double t = 0.5 + (p + 1) * 0.01;
            sim.ReadUntil(t - 0.005);
            sim.Deliver(t);
        }
        sim.ReadUntil(1.8);
        // 0.5 秒までは無音、そこから音
        Check.Equal(24000, sim.CountZerosBetween(0, 24000));
        Check.Equal(1f, sim.Output[24000]);
        Check.Equal(0, sim.CountDiscontinuities());
    }

    [Test]
    public static void Stereo_Gain_Peak_And_Discard()
    {
        var tl = new AudioTimeline(Rate, 2);
        var data = new float[2000];
        for (int i = 0; i < 1000; i++)
        {
            data[i * 2] = 0.4f;
            data[i * 2 + 1] = -0.8f;
        }
        tl.Write(data, 1000.0 / Rate, gain: 0.5f);
        Check.InRange(tl.TakePeak(), 0.399, 0.401);
        Check.Equal(0f, tl.TakePeak());

        tl.Discard(100);
        Check.Equal(100L, tl.EmittedFrames);
        var outBuf = new float[1800 + 200];
        tl.Read(outBuf);
        Check.InRange(outBuf[0], 0.199, 0.201);
        Check.InRange(outBuf[1], -0.401, -0.399);
        Check.InRange(outBuf[1798], 0.199, 0.201);
        Check.Equal(0f, outBuf[1800]); // 900 フレームぶんを過ぎたら無音
        Check.Equal(1100L, tl.EmittedFrames);
    }

    [Test]
    public static void Overflow_DropsOldest_WithoutCrash()
    {
        var tl = new AudioTimeline(Rate, 1, capacitySeconds: 1.0);
        var buf = new float[Packet];
        for (int p = 0; p < 300; p++) // 3 秒ぶんを読まずに入れる
        {
            for (int i = 0; i < Packet; i++) buf[i] = p * Packet + i + 1;
            tl.Write(buf, (p + 1) * 0.01);
        }
        var stats = tl.GetStats();
        Check.True(stats.OverflowFrames >= 2 * Rate - Packet, stats.ToString());
        Check.True(tl.BufferedFrames <= Rate);
        var all = new float[3 * Rate];
        tl.Read(all);
        Check.Equal(3f * Rate, all[^1]); // 最新の音は残っている
        Check.Equal(0f, all[0]);         // 古い音は捨てられ、無音になっている
    }
}

public static class AudioPipeWriterTests
{
    private sealed class CountingStream : Stream
    {
        public readonly MemoryStream Data = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Data.Length;
        public override long Position { get => Data.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { lock (Data) Data.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { lock (Data) Data.Write(buffer); }
        public float[] Snapshot()
        {
            lock (Data) return MemoryMarshal.Cast<byte, float>(Data.ToArray().AsSpan()).ToArray();
        }
    }

    private static float[] RunWriter(double offsetSeconds, out long framesWritten, double stopAt = double.NaN)
    {
        const int rate = 8000;
        var tl = new AudioTimeline(rate, 1);
        var data = new float[rate]; // 1 秒ぶん: 値は通し番号 + 1
        for (int i = 0; i < data.Length; i++) data[i] = i + 1;
        tl.Write(data, 1.0);

        double now = 0;
        var writer = new AudioPipeWriter(tl, () => Volatile.Read(ref now), latencySeconds: 0.1, offsetSeconds: offsetSeconds, NullLog.Instance, "test");
        var stream = new CountingStream();
        using var cts = new CancellationTokenSource();
        var thread = new Thread(() => writer.Run(stream, cts.Token));
        thread.Start();
        Volatile.Write(ref now, 0.6); // 0.6 秒たった → 余裕の 0.1 秒を引いた 0.5 秒ぶんまで書かれているはず
        Thread.Sleep(150);
        if (!double.IsNaN(stopAt))
        {
            writer.RequestStopAt(stopAt);
            Thread.Sleep(100);
            Check.True(thread.IsAlive, "遅れて届く音を待たずに終わっている");
            Volatile.Write(ref now, stopAt + AudioPipeWriter.StopGraceSeconds + 0.01);
            Check.True(thread.Join(2000), "停止の指示のあと Run が終わらない");
        }
        else
        {
            cts.Cancel();
            thread.Join(2000);
        }
        framesWritten = writer.FramesWritten;
        return stream.Snapshot();
    }

    [Test]
    public static void Writes_ExactlyElapsedMinusLatency()
    {
        float[] written = RunWriter(0, out long frames);
        Check.Equal(4000L, frames);
        Check.Equal(4000, written.Length);
        Check.Equal(1f, written[0]);
        Check.Equal(4000f, written[3999]);
    }

    [Test]
    public static void PositiveOffset_DelaysAudio_WithLeadingSilence()
    {
        float[] written = RunWriter(0.05, out long frames); // 50ms = 400 フレーム遅らせる
        // 先頭に無音 400 フレーム、そのあと取り込んだ音。書いた総量は経過時間ぶん（0.5 秒 = 4000）を超えない
        Check.Equal(4000L, frames);
        Check.Equal(0f, written[0]);
        Check.Equal(0f, written[399]);
        Check.Equal(1f, written[400]);
        Check.Equal(3600f, written[3999]);
    }

    [Test]
    public static void NegativeOffset_AdvancesAudio_BySkipping()
    {
        float[] written = RunWriter(-0.05, out long frames); // 50ms 進める
        Check.Equal(3600L, frames);
        Check.Equal(401f, written[0]);
        Check.Equal(4000f, written[3599]);
    }

    [Test]
    public static void StopAt_WritesExactlyUpToStopTime_ThenEnds()
    {
        // 0.7 秒で停止 → 余裕ぶんを待たずに 0.7 秒ぶん（5600 フレーム）ちょうどで終わる
        float[] written = RunWriter(0, out long frames, stopAt: 0.7);
        Check.Equal(5600L, frames);
        Check.Equal(5600f, written[5599]);
    }

    [Test]
    public static void StopAt_WithOffsets_KeepsAudioWithinTheRecording()
    {
        // 遅らせる設定: 全体の長さは停止時刻ぶん（5600）。最後の 400 フレームは録画の外になるので書かない
        float[] delayed = RunWriter(0.05, out long delayedFrames, stopAt: 0.7);
        Check.Equal(5600L, delayedFrames);
        Check.Equal(5200f, delayed[5599]);
        // 進める設定: 先の音は無いので、進めたぶんだけ短い
        float[] advanced = RunWriter(-0.05, out long advancedFrames, stopAt: 0.7);
        Check.Equal(5200L, advancedFrames);
        Check.Equal(5600f, advanced[5199]);
    }
}
