namespace ScreenRec.Core.Ffmpeg;

/// <summary>FFmpeg の -progress 出力 1 回ぶんの値。</summary>
public sealed record ProgressSnapshot(long Frame, double Fps, long TotalSize, double OutTimeSeconds, long DupFrames, long DropFrames, double Speed, bool End);

/// <summary>「key=value」の行を読み、progress= の行が来たらひとまとまりとして返す。</summary>
public sealed class ProgressParser
{
    private long _frame;
    private double _fps;
    private long _totalSize;
    private double _outTime;
    private long _dup;
    private long _drop;
    private double _speed;

    public ProgressSnapshot? Feed(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        int eq = line.IndexOf('=');
        if (eq <= 0) return null;
        string key = line[..eq].Trim();
        string value = line[(eq + 1)..].Trim();

        switch (key)
        {
            case "frame":
                if (Inv.TryLong(value, out long f)) _frame = f;
                break;
            case "fps":
                if (Inv.TryDouble(value, out double fps)) _fps = fps;
                break;
            case "total_size":
                if (Inv.TryLong(value, out long size)) _totalSize = size;
                break;
            case "out_time_us":
            case "out_time_ms": // 古い版では名前が ms でも中身はマイクロ秒
                if (Inv.TryLong(value, out long us)) _outTime = us / 1_000_000.0;
                break;
            case "dup_frames":
                if (Inv.TryLong(value, out long dup)) _dup = dup;
                break;
            case "drop_frames":
                if (Inv.TryLong(value, out long drop)) _drop = drop;
                break;
            case "speed":
                if (value.EndsWith('x') && Inv.TryDouble(value[..^1], out double sp)) _speed = sp;
                break;
            case "progress":
                return new ProgressSnapshot(_frame, _fps, _totalSize, _outTime, _dup, _drop, _speed, value == "end");
        }
        return null;
    }
}
