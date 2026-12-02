using System.Globalization;

namespace LumaCraft.Core.Ffmpeg;

/// <summary>
/// FFmpeg <c>-progress pipe:1</c> 的一次进度快照。
/// <see cref="Percent"/> 在未知总时长时为 null；<see cref="IsCompleted"/> 对应 <c>progress=end</c>。
/// </summary>
public sealed record FfmpegProgressSnapshot(
    long? Frame,
    double? Fps,
    TimeSpan? OutTime,
    long? TotalSizeBytes,
    double? Speed,
    double? Percent,
    bool IsCompleted);

/// <summary>
/// 解析 FFmpeg <c>-progress pipe:1</c> 的 key=value 行。
/// 官方字段包括 frame / fps / out_time_us / out_time_ms / out_time / total_size / speed / progress；
/// 其中 out_time_ms 实际也是微秒（历史字段名），这里按微秒处理并优先使用 out_time_us。
/// </summary>
public sealed class FfmpegProgressParser
{
    private readonly double? _durationSeconds;
    private long? _frame;
    private double? _fps;
    private TimeSpan? _outTime;
    private long? _totalSizeBytes;
    private double? _speed;
    private bool _completed;

    /// <param name="durationSeconds">已知输出总时长时用于计算百分比；null/非正数表示未知。</param>
    public FfmpegProgressParser(double? durationSeconds = null)
    {
        if (durationSeconds is > 0 && double.IsFinite(durationSeconds.Value))
        {
            _durationSeconds = durationSeconds;
        }
    }

    /// <summary>最近一次解析到的快照。</summary>
    public FfmpegProgressSnapshot Snapshot => Build();

    /// <summary>
    /// 解析一行进度输出。返回非 null 表示到达一个进度块边界（progress=continue/end），
    /// 调用方可据此节流上报；其它字段行返回 null。
    /// </summary>
    public FfmpegProgressSnapshot? FeedLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        ReadOnlySpan<char> span = line.AsSpan().Trim();
        int equals = span.IndexOf('=');
        if (equals <= 0)
        {
            return null;
        }

        string key = span[..equals].Trim().ToString();
        string value = span[(equals + 1)..].Trim().ToString();

        switch (key)
        {
            case "frame":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long frame))
                {
                    _frame = frame;
                }

                break;
            case "fps":
                if (TryParseDouble(value, out double fps))
                {
                    _fps = fps;
                }

                break;
            case "out_time_us":
            case "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long micros))
                {
                    _outTime = TimeSpan.FromMilliseconds(micros / 1000.0);
                }

                break;
            case "out_time":
                if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan parsedTime) &&
                    parsedTime >= TimeSpan.Zero)
                {
                    _outTime = parsedTime;
                }

                break;
            case "total_size":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long size))
                {
                    _totalSizeBytes = size;
                }

                break;
            case "speed":
                if (TryParseDouble(value.TrimEnd('x', 'X'), out double speed))
                {
                    _speed = speed;
                }

                break;
            case "progress":
                _completed = string.Equals(value, "end", StringComparison.OrdinalIgnoreCase);
                return Build();
        }

        return null;
    }

    private FfmpegProgressSnapshot Build()
    {
        double? percent = null;
        if (_completed)
        {
            percent = 1;
        }
        else if (_durationSeconds is > 0 && _outTime is { } outTime)
        {
            percent = Math.Clamp(outTime.TotalSeconds / _durationSeconds.Value, 0, 1);
        }

        return new FfmpegProgressSnapshot(
            _frame, _fps, _outTime, _totalSizeBytes, _speed, percent, _completed);
    }

    private static bool TryParseDouble(string value, out double result)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
               double.IsFinite(result);
    }
}
