using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>直方图数据：亮度与 RGB 各 256 个桶，计数总和等于采样像素数。</summary>
public sealed record HistogramData
{
    public const int Size = 256;

    public required int[] Luma { get; init; }

    public required int[] Red { get; init; }

    public required int[] Green { get; init; }

    public required int[] Blue { get; init; }

    public int SampleCount { get; init; }

    public bool Validate()
    {
        return Luma.Length == Size && Red.Length == Size &&
               Green.Length == Size && Blue.Length == Size && SampleCount >= 0;
    }
}

/// <summary>亮度波形：横向 width 列、纵向 height 个亮度桶。</summary>
public sealed record WaveformData
{
    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int[] Bins { get; init; }

    public int MaxCount { get; init; }

    public int CountAt(int x, int y)
    {
        return x >= 0 && x < Width && y >= 0 && y < Height ? Bins[y * Width + x] : 0;
    }
}

/// <summary>RGB Parade：三个通道各自一份波形数据，便于 UI 并排绘制。</summary>
public sealed record RgbParadeData
{
    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int[] Red { get; init; }

    public required int[] Green { get; init; }

    public required int[] Blue { get; init; }

    public int MaxCount { get; init; }
}

/// <summary>矢量示波器：二维 U/V 平面计数，中性灰落在中心。</summary>
public sealed record VectorscopeData
{
    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int[] Bins { get; init; }

    public int MaxCount { get; init; }
}

/// <summary>
/// 示波器数据计算：直方图、亮度波形、RGB Parade、矢量示波器。
///
/// 设计目标：只输出整数计数供 WPF 绘制，不依赖 UI 线程。
/// - 按采样步长降采样（默认把长边限制到 256/512），避免 12MP 全量统计；
/// - 输出尺寸有上限（列/桶 ≤ 1024），防止误传超大值导致内存分配过大；
/// - UI 应低频刷新（例如参数防抖 150ms 或每 N 帧一次），本类只负责纯计算。
/// </summary>
public static class Scopes
{
    public const int MaxBins = 1024;
    public const int MaxColumns = 1024;
    public const int DefaultMaxDimension = 512;

    /// <summary>自动采样步长：长边不超过 maxDimension 时返回 1。</summary>
    public static int DownsampleStep(int width, int height, int maxDimension = DefaultMaxDimension)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "宽高必须大于 0。");
        }

        if (maxDimension <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDimension), "maxDimension 必须大于 0。");
        }

        int longest = Math.Max(width, height);
        return Math.Max(1, (int)Math.Ceiling((double)longest / maxDimension));
    }

    /// <summary>直方图统计。sampleStep ≤ 0 时按默认长边 512 自动降采样。</summary>
    public static HistogramData Histogram(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int maxDimension = DefaultMaxDimension,
        int sampleStep = 0,
        CancellationToken cancellationToken = default)
    {
        ValidateSize(rgba, width, height);
        int step = sampleStep > 0 ? sampleStep : DownsampleStep(width, height, maxDimension);
        var luma = new int[HistogramData.Size];
        var red = new int[HistogramData.Size];
        var green = new int[HistogramData.Size];
        var blue = new int[HistogramData.Size];
        int count = 0;

        for (int y = 0; y < height; y += step)
        {
            if ((y & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x += step)
            {
                int offset = rowOffset + x * 4;
                int r = rgba[offset];
                int g = rgba[offset + 1];
                int b = rgba[offset + 2];
                float lumaValue = ColorMath.Luma(r / 255f, g / 255f, b / 255f);
                int lumaBin = Math.Clamp((int)MathF.Round(lumaValue * 255f, MidpointRounding.AwayFromZero), 0, 255);
                luma[lumaBin]++;
                red[r]++;
                green[g]++;
                blue[b]++;
                count++;
            }
        }

        return new HistogramData
        {
            Luma = luma,
            Red = red,
            Green = green,
            Blue = blue,
            SampleCount = count
        };
    }

    /// <summary>亮度波形。每个采样像素按 x 映射到列、亮度映射到桶。</summary>
    public static WaveformData Waveform(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int columns = 256,
        int bins = 128,
        int sampleStep = 0,
        CancellationToken cancellationToken = default)
    {
        ValidateSize(rgba, width, height);
        int cols = Math.Clamp(columns, 8, MaxColumns);
        int rows = Math.Clamp(bins, 8, MaxBins);
        int step = sampleStep > 0 ? sampleStep : DownsampleStep(width, height, 256);
        var data = new int[cols * rows];
        int maxCount = 0;

        for (int y = 0; y < height; y += step)
        {
            if ((y & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x += step)
            {
                int offset = rowOffset + x * 4;
                float luma = ColorMath.Luma(
                    rgba[offset] / 255f, rgba[offset + 1] / 255f, rgba[offset + 2] / 255f);
                int column = (int)((long)x * cols / width);
                int bucket = Math.Clamp(
                    (int)MathF.Round(luma * (rows - 1), MidpointRounding.AwayFromZero), 0, rows - 1);
                int index = bucket * cols + column;
                int value = ++data[index];
                if (value > maxCount)
                {
                    maxCount = value;
                }
            }
        }

        return new WaveformData { Width = cols, Height = rows, Bins = data, MaxCount = maxCount };
    }

    /// <summary>RGB Parade：每通道一份波形，共享采样坐标。</summary>
    public static RgbParadeData RgbParade(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int columns = 256,
        int bins = 128,
        int sampleStep = 0,
        CancellationToken cancellationToken = default)
    {
        ValidateSize(rgba, width, height);
        int cols = Math.Clamp(columns, 8, MaxColumns);
        int rows = Math.Clamp(bins, 8, MaxBins);
        int step = sampleStep > 0 ? sampleStep : DownsampleStep(width, height, 256);
        var red = new int[cols * rows];
        var green = new int[cols * rows];
        var blue = new int[cols * rows];
        int maxCount = 0;

        for (int y = 0; y < height; y += step)
        {
            if ((y & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x += step)
            {
                int offset = rowOffset + x * 4;
                int column = (int)((long)x * cols / width);
                int rBucket = Math.Clamp((int)((long)rgba[offset] * (rows - 1) / 255), 0, rows - 1);
                int gBucket = Math.Clamp((int)((long)rgba[offset + 1] * (rows - 1) / 255), 0, rows - 1);
                int bBucket = Math.Clamp((int)((long)rgba[offset + 2] * (rows - 1) / 255), 0, rows - 1);

                int rv = ++red[rBucket * cols + column];
                int gv = ++green[gBucket * cols + column];
                int bv = ++blue[bBucket * cols + column];
                if (rv > maxCount) maxCount = rv;
                if (gv > maxCount) maxCount = gv;
                if (bv > maxCount) maxCount = bv;
            }
        }

        return new RgbParadeData
        {
            Width = cols,
            Height = rows,
            Red = red,
            Green = green,
            Blue = blue,
            MaxCount = maxCount
        };
    }

    /// <summary>
    /// 矢量示波器（U/V 平面）：
    /// U = -0.169R - 0.331G + 0.5B + 0.5；
    /// V = 0.5R - 0.419G - 0.081B + 0.5；中性灰落在中心。
    /// </summary>
    public static VectorscopeData Vectorscope(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int outputWidth = 256,
        int outputHeight = 256,
        int sampleStep = 0,
        CancellationToken cancellationToken = default)
    {
        ValidateSize(rgba, width, height);
        int outW = Math.Clamp(outputWidth, 16, MaxColumns);
        int outH = Math.Clamp(outputHeight, 16, MaxBins);
        int step = sampleStep > 0 ? sampleStep : DownsampleStep(width, height, 256);
        var data = new int[outW * outH];
        int maxCount = 0;

        for (int y = 0; y < height; y += step)
        {
            if ((y & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x += step)
            {
                int offset = rowOffset + x * 4;
                float r = rgba[offset] / 255f;
                float g = rgba[offset + 1] / 255f;
                float b = rgba[offset + 2] / 255f;
                float u = ColorMath.Clamp01(-0.169f * r - 0.331f * g + 0.5f * b + 0.5f);
                float v = ColorMath.Clamp01(0.5f * r - 0.419f * g - 0.081f * b + 0.5f);
                int px = Math.Clamp((int)MathF.Round(u * (outW - 1), MidpointRounding.AwayFromZero), 0, outW - 1);
                int py = Math.Clamp((int)MathF.Round(v * (outH - 1), MidpointRounding.AwayFromZero), 0, outH - 1);
                int value = ++data[py * outW + px];
                if (value > maxCount)
                {
                    maxCount = value;
                }
            }
        }

        return new VectorscopeData { Width = outW, Height = outH, Bins = data, MaxCount = maxCount };
    }

    private static void ValidateSize(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "宽高必须大于 0。");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length < expected)
        {
            throw new ArgumentException($"RGBA 缓冲区过小：需要 {expected} 字节，实际 {rgba.Length} 字节。", nameof(rgba));
        }
    }
}
