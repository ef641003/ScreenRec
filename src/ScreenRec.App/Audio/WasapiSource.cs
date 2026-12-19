using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenRec.Core;
using ScreenRec.Core.Audio;

namespace ScreenRec.App.Audio;

/// <summary>音声機器の一覧に出す 1 件。</summary>
public sealed record AudioDeviceItem(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// WASAPI で音声を取り込む。PC の音（再生機器のループバック）とマイクの両方に使う。
/// 各パケットには機器側の取り込み時刻（QPC）が付いてくるので、それをそのまま録画の時刻合わせに使う。
/// 既定の機器が切り替わったり、機器が外れたりしたら、自動で開き直す。
/// </summary>
public sealed class WasapiSource : IAudioCaptureSource
{
    private const int DeviceInvalidated = unchecked((int)0x88890004);

    private readonly bool _loopback;
    private readonly string? _deviceId;
    private readonly ILog _log;
    private Thread? _thread;
    private volatile bool _running;
    private float[] _buffer = new float[4800 * 2];
    private bool _formatWarned;

    public string Name { get; }
    public AudioFormat Format { get; }
    /// <summary>いま取り込んでいる機器の名前。</summary>
    public string DeviceName { get; private set; } = "";
    public event AudioPacketHandler? PacketAvailable;

    /// <summary>機器を開けなかったら例外を投げる（呼び出し側で「機器なし」として扱う）。</summary>
    public WasapiSource(string name, bool loopback, string? deviceId, ILog log)
    {
        Name = name;
        _loopback = loopback;
        _deviceId = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        _log = log;

        using var enumerator = new MMDeviceEnumerator();
        using var device = OpenDevice(enumerator) ?? throw new InvalidOperationException(loopback ? "再生機器が見つかりません" : "マイクが見つかりません");
        using var client = device.AudioClient;
        var mix = client.MixFormat;
        Format = new AudioFormat(mix.SampleRate, mix.Channels);
        DeviceName = SafeName(device);
        _log.Info($"音声機器（{Name}）: {DeviceName} / {Describe(mix)}");
    }

    public static bool HasDefaultDevice(bool loopback)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return loopback
                ? enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>使えるマイクの一覧。</summary>
    public static List<AudioDeviceItem> ListMicrophones(ILog log)
    {
        var list = new List<AudioDeviceItem>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    list.Add(new AudioDeviceItem(d.ID, SafeName(d)));
                }
                finally
                {
                    d.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            log.Error("マイクの一覧を取得できませんでした", ex);
        }
        return list;
    }

    /// <summary>既定の再生機器の名前（無ければ null）。</summary>
    public static string? DefaultRenderDeviceName()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) return null;
            using var d = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return SafeName(d);
        }
        catch
        {
            return null;
        }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "WASAPI " + Name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        var t = _thread;
        _thread = null;
        if (t != null && t != Thread.CurrentThread)
        {
            try { t.Join(2000); } catch { /* 無視 */ }
        }
    }

    public void Dispose() => Stop();

    private MMDevice? OpenDevice(MMDeviceEnumerator enumerator)
    {
        if (_deviceId != null)
        {
            try
            {
                var d = enumerator.GetDevice(_deviceId);
                if (d.State == DeviceState.Active) return d;
                d.Dispose();
            }
            catch
            {
                // 指定の機器が無い → 既定の機器へ
            }
        }
        var flow = _loopback ? DataFlow.Render : DataFlow.Capture;
        var role = _loopback ? Role.Multimedia : Role.Console;
        return enumerator.HasDefaultAudioEndpoint(flow, role) ? enumerator.GetDefaultAudioEndpoint(flow, role) : null;
    }

    private string? CurrentDefaultId(MMDeviceEnumerator enumerator)
    {
        try
        {
            var flow = _loopback ? DataFlow.Render : DataFlow.Capture;
            var role = _loopback ? Role.Multimedia : Role.Console;
            if (!enumerator.HasDefaultAudioEndpoint(flow, role)) return null;
            using var d = enumerator.GetDefaultAudioEndpoint(flow, role);
            return d.ID;
        }
        catch
        {
            return null;
        }
    }

    private void Run()
    {
        int failures = 0;
        while (_running)
        {
            try
            {
                CaptureUntilChange();
                failures = 0;
            }
            catch (Exception ex)
            {
                failures++;
                if (ex.HResult == DeviceInvalidated) _log.Warn($"音声機器（{Name}）が外れたか、設定が変わりました。開き直します");
                else if (failures <= 3) _log.Error($"音声の取り込みで問題が起きました（{Name}）。開き直します", ex);
            }
            // 開き直すまで少し待つ（機器の切り替え直後は開けないことがある）
            for (int i = 0; i < Math.Min(10, 2 + failures * 2) && _running; i++) Thread.Sleep(100);
        }
    }

    /// <summary>機器を開いて取り込み続ける。既定の機器が切り替わったら戻る（呼び出し側が開き直す）。</summary>
    private void CaptureUntilChange()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = OpenDevice(enumerator);
        if (device == null)
        {
            // 機器が無い間は何も送らない（録画側は無音で埋める）
            for (int i = 0; i < 10 && _running; i++) Thread.Sleep(100);
            return;
        }

        string openedId = device.ID;
        bool followDefault = _deviceId == null || !string.Equals(openedId, _deviceId, StringComparison.OrdinalIgnoreCase);
        using var client = device.AudioClient;
        var mix = client.MixFormat;
        var std = mix.AsStandardWaveFormat();
        DeviceName = SafeName(device);

        if (mix.SampleRate != Format.SampleRate)
        {
            if (!_formatWarned)
            {
                _formatWarned = true;
                _log.Warn($"音声機器（{Name}）が {DeviceName} に切り替わりましたが、形式が違うため取り込めません（{Describe(mix)}、録画開始時は {Format}）");
            }
            WaitForDefaultChange(enumerator, openedId, followDefault);
            return;
        }

        bool isFloat = std.Encoding == WaveFormatEncoding.IeeeFloat && std.BitsPerSample == 32;
        bool isPcm = std.Encoding == WaveFormatEncoding.Pcm && (std.BitsPerSample == 16 || std.BitsPerSample == 24 || std.BitsPerSample == 32);
        if (!isFloat && !isPcm) throw new NotSupportedException("対応していない音声形式です: " + Describe(mix));

        var flags = _loopback ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None;
        client.Initialize(AudioClientShareMode.Shared, flags, 2_000_000 /* 200ms */, 0, mix, Guid.Empty);
        var capture = client.AudioCaptureClient;
        int deviceChannels = mix.Channels;
        int bytesPerSample = std.BitsPerSample / 8;
        _log.Info($"音声の取り込みを開始（{Name}）: {DeviceName} / {Describe(mix)} / バッファ {client.BufferSize} フレーム");

        client.Start();
        try
        {
            long lastCheck = Stopwatch.GetTimestamp();
            while (_running)
            {
                Thread.Sleep(8);
                Drain(capture, deviceChannels, bytesPerSample, isFloat);

                long now = Stopwatch.GetTimestamp();
                if (followDefault && now - lastCheck > Stopwatch.Frequency)
                {
                    lastCheck = now;
                    string? current = CurrentDefaultId(enumerator);
                    if (current != null && !string.Equals(current, openedId, StringComparison.OrdinalIgnoreCase))
                    {
                        _log.Info($"既定の音声機器が切り替わりました（{Name}）。開き直します");
                        return;
                    }
                }
            }
        }
        finally
        {
            try { client.Stop(); } catch { /* 機器が外れている */ }
        }
    }

    private void WaitForDefaultChange(MMDeviceEnumerator enumerator, string openedId, bool followDefault)
    {
        while (_running)
        {
            for (int i = 0; i < 10 && _running; i++) Thread.Sleep(100);
            if (!followDefault) continue;
            string? current = CurrentDefaultId(enumerator);
            if (current != null && !string.Equals(current, openedId, StringComparison.OrdinalIgnoreCase)) return;
        }
    }

    private unsafe void Drain(AudioCaptureClient capture, int deviceChannels, int bytesPerSample, bool isFloat)
    {
        int outChannels = Format.Channels;
        while (_running && capture.GetNextPacketSize() > 0)
        {
            IntPtr data = capture.GetBuffer(out int frames, out AudioClientBufferFlags bufferFlags, out _, out long qpc100ns);
            long nowTs = Stopwatch.GetTimestamp();
            try
            {
                if (frames <= 0) continue;
                int needed = frames * outChannels;
                if (_buffer.Length < needed) _buffer = new float[needed];
                var dest = _buffer.AsSpan(0, needed);

                if ((bufferFlags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero)
                {
                    dest.Clear();
                }
                else if (isFloat && deviceChannels == outChannels)
                {
                    new ReadOnlySpan<float>((void*)data, needed).CopyTo(dest);
                }
                else
                {
                    Convert((byte*)data, frames, deviceChannels, bytesPerSample, isFloat, dest, outChannels);
                }

                PacketAvailable?.Invoke(dest, PacketEndTimestamp(qpc100ns, frames, bufferFlags, nowTs));
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }
        }
    }

    /// <summary>
    /// パケットの最後のサンプルが取り込まれた時刻（Stopwatch の値）。
    /// 機器側の時刻（QPC、100ns 単位）が使えるならそれを使い、おかしな値なら受け取った時刻で代用する。
    /// </summary>
    private long PacketEndTimestamp(long qpc100ns, int frames, AudioClientBufferFlags bufferFlags, long nowTs)
    {
        if (qpc100ns <= 0 || (bufferFlags & AudioClientBufferFlags.TimestampError) != 0) return nowTs;
        double endSeconds = qpc100ns / 10_000_000.0 + frames / (double)Format.SampleRate;
        long ts = (long)(endSeconds * Stopwatch.Frequency);
        long ahead = ts - nowTs;
        // 未来の時刻や、2 秒以上前の時刻は信用しない
        if (ahead > Stopwatch.Frequency / 100 || ahead < -2 * Stopwatch.Frequency) return nowTs;
        return Math.Min(ts, nowTs);
    }

    private static unsafe void Convert(byte* src, int frames, int srcChannels, int bytesPerSample, bool isFloat, Span<float> dest, int destChannels)
    {
        int copyChannels = Math.Min(srcChannels, destChannels);
        for (int f = 0; f < frames; f++)
        {
            byte* frame = src + (long)f * srcChannels * bytesPerSample;
            int o = f * destChannels;
            for (int c = 0; c < copyChannels; c++) dest[o + c] = ReadSample(frame + c * bytesPerSample, bytesPerSample, isFloat);
            // 機器のチャンネルが足りないぶんは、最後のチャンネルの音で埋める（モノラル → ステレオなど）
            for (int c = copyChannels; c < destChannels; c++) dest[o + c] = dest[o + copyChannels - 1];
        }
    }

    private static unsafe float ReadSample(byte* p, int bytesPerSample, bool isFloat)
    {
        if (isFloat) return *(float*)p;
        switch (bytesPerSample)
        {
            case 2:
                return *(short*)p / 32768f;
            case 3:
                return ((p[0] | (p[1] << 8) | ((sbyte)p[2] << 16))) / 8388608f;
            default:
                return *(int*)p / 2147483648f;
        }
    }

    private static string SafeName(MMDevice d)
    {
        try { return d.FriendlyName; }
        catch { return "(名前を取得できない機器)"; }
    }

    private static string Describe(WaveFormat f)
    {
        var std = f.AsStandardWaveFormat();
        return $"{f.SampleRate}Hz {f.Channels}ch {std.BitsPerSample}bit {(std.Encoding == WaveFormatEncoding.IeeeFloat ? "float" : std.Encoding.ToString())}";
    }
}
