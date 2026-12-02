using System.Globalization;

namespace LumaCraft.Studio.Services;

/// <summary>显示格式化工具（字节、速度、时长），全应用保持一致。</summary>
public static class FormatUtil
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "未知";
        }

        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double value = bytes;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit == 1 ? "0.#" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond <= 0)
        {
            return "—";
        }

        return FormatBytes((long)bytesPerSecond) + "/s";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{(int)duration.TotalMinutes} 分 {duration.Seconds} 秒";
        }

        return $"{duration.TotalSeconds:0.0} 秒";
    }
}
