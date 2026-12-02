using System.Collections.ObjectModel;
using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>曲线控制点，x/y 均为 0..1 归一化值。</summary>
public readonly record struct CurvePoint(float X, float Y);

/// <summary>
/// 单条曲线：控制点 → 单调三次插值（Fritsch–Carlson）。
///
/// 为什么用单调插值而不是普通 Catmull-Rom：普通样条会在相邻控制点之间产生“回勾”，
/// 导致亮度反转；单调插值保证每个区间内结果平滑且不过冲，便于用户预测调色效果。
/// 对象不可变、线程安全；像素批量处理前先生成 256 项查找表。
/// </summary>
public sealed class Curve
{
    public const int MinPoints = 2;
    public const int MaxPoints = 64;

    private readonly float[] _xs;
    private readonly float[] _ys;
    private readonly float[] _tangents;
    private readonly Lazy<bool> _identity;

    private Curve(float[] xs, float[] ys, float[] tangents)
    {
        _xs = xs;
        _ys = ys;
        _tangents = tangents;
        _identity = new Lazy<bool>(ComputeIdentity, isThreadSafe: true);
        var points = new CurvePoint[xs.Length];
        for (int i = 0; i < xs.Length; i++)
        {
            points[i] = new CurvePoint(xs[i], ys[i]);
        }

        ControlPoints = Array.AsReadOnly(points);
    }

    /// <summary>恒等曲线 y = x。</summary>
    public static Curve Identity { get; } = new(
        [0f, 1f],
        [0f, 1f],
        ComputeTangents([0f, 1f], [0f, 1f]));

    /// <summary>控制点副本，供 UI 绘制与配方序列化。</summary>
    public IReadOnlyList<CurvePoint> ControlPoints { get; }

    /// <summary>
    /// 校验并创建曲线。规则：至少 2 个点、最多 64 个；x/y 为 0..1 的有限数；x 严格递增。
    /// </summary>
    public static Curve Create(IEnumerable<CurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        CurvePoint[] array = points.ToArray();
        if (array.Length < MinPoints)
        {
            throw new ArgumentException($"曲线至少需要 {MinPoints} 个控制点。", nameof(points));
        }

        if (array.Length > MaxPoints)
        {
            throw new ArgumentException($"曲线控制点不能超过 {MaxPoints} 个。", nameof(points));
        }

        var xs = new float[array.Length];
        var ys = new float[array.Length];
        float previous = -1f;
        for (int i = 0; i < array.Length; i++)
        {
            CurvePoint point = array[i];
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
            {
                throw new ArgumentException($"第 {i + 1} 个控制点包含非有限数值。", nameof(points));
            }

            if (point.X is < 0f or > 1f || point.Y is < 0f or > 1f)
            {
                throw new ArgumentException($"第 {i + 1} 个控制点 x/y 必须位于 0..1。", nameof(points));
            }

            if (point.X <= previous)
            {
                throw new ArgumentException($"控制点 x 必须严格递增（第 {i + 1} 个点）。", nameof(points));
            }

            previous = point.X;
            xs[i] = point.X;
            ys[i] = point.Y;
        }

        return new Curve(xs, ys, ComputeTangents(xs, ys));
    }

    public static Curve Create(params CurvePoint[] points) => Create((IEnumerable<CurvePoint>)points);

    /// <summary>便捷构造：<c>(x, y)</c> 元组。</summary>
    public static Curve FromPairs(params (float X, float Y)[] points)
    {
        ArgumentNullException.ThrowIfNull(points);
        return Create(points.Select(static p => new CurvePoint(p.X, p.Y)));
    }

    /// <summary>采样曲线；范围外按端点钳制，NaN 按 0 处理。</summary>
    public float Sample(float x)
    {
        float t = float.IsNaN(x) ? 0f : x;
        if (t <= _xs[0])
        {
            return _ys[0];
        }

        if (t >= _xs[^1])
        {
            return _ys[^1];
        }

        // 控制点通常不超过 32 个，二分查找足够且能避免线性扫描退化
        int low = 0;
        int high = _xs.Length - 1;
        while (high - low > 1)
        {
            int mid = (low + high) >> 1;
            if (_xs[mid] <= t)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        float h = _xs[high] - _xs[low];
        if (h <= 1e-6f)
        {
            return _ys[low];
        }

        float u = (t - _xs[low]) / h;
        float u2 = u * u;
        float u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;
        float value = h00 * _ys[low] + h10 * h * _tangents[low] +
                      h01 * _ys[high] + h11 * h * _tangents[high];
        return ColorMath.Clamp01(value);
    }

    /// <summary>生成查找表（线性索引 0..size-1 → 采样值）。</summary>
    public float[] BuildLut(int size = 256)
    {
        if (size is < 2 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "曲线查找表尺寸必须在 2..4096。");
        }

        var lut = new float[size];
        float denominator = size - 1;
        for (int i = 0; i < size; i++)
        {
            lut[i] = Sample(i / denominator);
        }

        return lut;
    }

    /// <summary>是否近似恒等（65 个采样点误差 &lt; 1e-4）。</summary>
    public bool IsIdentity()
    {
        return _identity.Value;
    }

    private bool ComputeIdentity()
    {
        const int samples = 65;
        for (int i = 0; i < samples; i++)
        {
            float x = i / (samples - 1f);
            if (MathF.Abs(Sample(x) - x) > 1e-4f)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Fritsch–Carlson 单调切线：先取相邻斜率平均，再限制切线长度，保证段内不过冲。</summary>
    private static float[] ComputeTangents(float[] xs, float[] ys)
    {
        int n = xs.Length;
        var tangents = new float[n];
        var slopes = new float[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            slopes[i] = (ys[i + 1] - ys[i]) / (xs[i + 1] - xs[i]);
        }

        tangents[0] = slopes[0];
        tangents[^1] = slopes[^1];
        for (int i = 1; i < n - 1; i++)
        {
            tangents[i] = slopes[i - 1] * slopes[i] <= 0f
                ? 0f
                : (slopes[i - 1] + slopes[i]) / 2f;
        }

        for (int i = 0; i < n - 1; i++)
        {
            if (slopes[i] == 0f)
            {
                tangents[i] = 0f;
                tangents[i + 1] = 0f;
                continue;
            }

            float a = tangents[i] / slopes[i];
            float b = tangents[i + 1] / slopes[i];
            float sum = a * a + b * b;
            if (sum > 9f)
            {
                float scale = 3f / MathF.Sqrt(sum);
                tangents[i] = scale * a * slopes[i];
                tangents[i + 1] = scale * b * slopes[i];
            }
        }

        return tangents;
    }
}

/// <summary>
/// RGB + 亮度曲线集合。先逐通道应用 RGB 曲线，再按亮度曲线调整整体明暗，
/// 这样亮度曲线不会破坏色相（近似处理，非色彩管理管线）。
/// </summary>
public sealed record CurveSet
{
    public static CurveSet Identity { get; } = new();

    public Curve? Luma { get; init; }

    public Curve? Red { get; init; }

    public Curve? Green { get; init; }

    public Curve? Blue { get; init; }

    public bool IsIdentity()
    {
        return (Luma?.IsIdentity() ?? true) &&
               (Red?.IsIdentity() ?? true) &&
               (Green?.IsIdentity() ?? true) &&
               (Blue?.IsIdentity() ?? true);
    }

    public CurveLuts BuildLuts(int size = 256)
    {
        return new CurveLuts(
            (Luma ?? Curve.Identity).BuildLut(size),
            (Red ?? Curve.Identity).BuildLut(size),
            (Green ?? Curve.Identity).BuildLut(size),
            (Blue ?? Curve.Identity).BuildLut(size));
    }
}

/// <summary>预构建的曲线查找表；批量处理时复用，避免每像素重复采样曲线。</summary>
public sealed class CurveLuts
{
    private readonly float[] _luma;
    private readonly float[] _red;
    private readonly float[] _green;
    private readonly float[] _blue;

    internal CurveLuts(float[] luma, float[] red, float[] green, float[] blue)
    {
        _luma = luma;
        _red = red;
        _green = green;
        _blue = blue;
    }

    public int Size => _luma.Length;

    /// <summary>对 RGB 依次应用通道曲线与亮度曲线，结果写入 output[0..2]。</summary>
    public void ApplyToRgb(float r, float g, float b, Span<float> output)
    {
        if (output.Length < 3)
        {
            throw new ArgumentException("输出缓冲至少需要 3 个元素。", nameof(output));
        }

        float rr = Sample(_red, r);
        float gg = Sample(_green, g);
        float bb = Sample(_blue, b);

        float oldLuma = ColorMath.Luma(rr, gg, bb);
        float newLuma = Sample(_luma, oldLuma);
        float delta = newLuma - oldLuma;
        if (MathF.Abs(delta) > 1e-6f)
        {
            if (oldLuma > 1e-4f)
            {
                float factor = newLuma / oldLuma;
                rr *= factor;
                gg *= factor;
                bb *= factor;
            }
            else
            {
                rr += delta;
                gg += delta;
                bb += delta;
            }
        }

        output[0] = ColorMath.Clamp01(rr);
        output[1] = ColorMath.Clamp01(gg);
        output[2] = ColorMath.Clamp01(bb);
    }

    private static float Sample(float[] lut, float value)
    {
        float t = ColorMath.Clamp01(value);
        float position = t * (lut.Length - 1);
        int index = (int)position;
        if (index >= lut.Length - 1)
        {
            return lut[^1];
        }

        float fraction = position - index;
        return lut[index] + (lut[index + 1] - lut[index]) * fraction;
    }
}
