using System.Globalization;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 曲线文本格式帮助器：<c>"x,y;x,y"</c>（x/y 为 0..1 归一化值，x 严格递增）。
///
/// 该格式同时用于调色页曲线编辑器、curves 节点参数与自动工作流映射，
/// 集中在这里避免 UI / 引擎各写一套解析规则。空字符串表示恒等曲线。
/// </summary>
public static class CurveText
{
    /// <summary>默认恒等曲线文本。</summary>
    public const string IdentityText = "0,0;1,1";

    /// <summary>解析曲线文本；格式非法时返回 false 并给出面向用户的错误说明。</summary>
    public static bool TryParse(string? text, out Curve curve, out string? error)
    {
        curve = Curve.Identity;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        string[] segments = text.Trim().Split(';');
        if (segments.Length < Curve.MinPoints)
        {
            error = $"曲线至少需要 {Curve.MinPoints} 个控制点（当前 {segments.Length} 段）。";
            return false;
        }

        var points = new List<CurvePoint>(segments.Length);
        for (int index = 0; index < segments.Length; index++)
        {
            string segment = segments[index].Trim();
            if (segment.Length == 0)
            {
                error = $"第 {index + 1} 段为空；格式应为 x,y;x,y。";
                return false;
            }

            string[] parts = segment.Split(',');
            if (parts.Length != 2)
            {
                error = $"第 {index + 1} 段“{segment}”应为 x,y 两个数字。";
                return false;
            }

            if (!TryParseValue(parts[0], out float x) || !TryParseValue(parts[1], out float y))
            {
                error = $"第 {index + 1} 段“{segment}”包含非法数字（需要 0..1 的有限小数）。";
                return false;
            }

            if (x < 0f || x > 1f || y < 0f || y > 1f)
            {
                error = $"第 {index + 1} 段“{segment}”的 x/y 必须位于 0..1。";
                return false;
            }

            points.Add(new CurvePoint(x, y));
        }

        try
        {
            curve = Curve.Create(points);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>解析曲线文本；非法时抛出 <see cref="ArgumentException"/>（消息可直接展示）。</summary>
    public static Curve ParseOrIdentity(string? text)
    {
        if (!TryParse(text, out Curve curve, out string? error))
        {
            throw new ArgumentException(error ?? "曲线格式错误。", nameof(text));
        }

        return curve;
    }

    /// <summary>文本是否表示恒等曲线（空文本视为恒等；非法文本返回 false）。</summary>
    public static bool IsIdentity(string? text)
    {
        return TryParse(text, out Curve curve, out _) && curve.IsIdentity();
    }

    /// <summary>把控制点序列化为规范文本（最多 3 位小数，InvariantCulture）。</summary>
    public static string Format(IEnumerable<CurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        return string.Join(';', points.Select(static point =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{point.X:0.###},{point.Y:0.###}")));
    }

    private static bool TryParseValue(string raw, out float value)
    {
        return float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               float.IsFinite(value);
    }
}
