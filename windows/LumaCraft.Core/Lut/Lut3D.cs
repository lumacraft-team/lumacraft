using System.Globalization;
using System.Text;

namespace LumaCraft.Core.Lut;

/// <summary>
/// 3D LUT 解析 / 应用失败时抛出。消息面向用户，包含具体原因与（可用时）行号。
/// </summary>
public sealed class LutFormatException : Exception
{
    public LutFormatException(string message) : base(message) { }

    public LutFormatException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 3D 查找表（Adobe .cube 的 3D 子集）。
///
/// 数据按 RGB 交错存储，索引约定遵循 .cube 规范：红色通道变化最快，
/// <c>offset = ((b * Size + g) * Size + r) * 3</c>。
/// 尺寸限制为 17/32/33/64，与 Android 端 Lut3D 对齐，避免双端调色行为漂移。
/// 解析失败一律抛出 <see cref="LutFormatException"/>，不会让调用方拿到半成品数据。
/// </summary>
public sealed class Lut3D
{
    /// <summary>单文件最大字符数，防止恶意/损坏文件造成内存耗尽。</summary>
    public const int MaxTextCharacters = 64 * 1024 * 1024;

    /// <summary>单行最大长度，正常 .cube 行远小于该值。</summary>
    private const int MaxLineLength = 8192;

    private static readonly int[] SupportedSizes = [17, 32, 33, 64];

    private readonly float[] _data;
    private readonly float[] _domainMin;
    private readonly float[] _domainMax;

    private Lut3D(int size, float[] data, float[] domainMin, float[] domainMax, string title)
    {
        Size = size;
        _data = data;
        _domainMin = domainMin;
        _domainMax = domainMax;
        Title = title;
    }

    /// <summary>LUT 边长（每个通道的采样点数）。</summary>
    public int Size { get; }

    /// <summary>文件中的 TITLE 指令（没有则为空字符串）。</summary>
    public string Title { get; }

    /// <summary>三个通道的输入下界。</summary>
    public ReadOnlySpan<float> DomainMin => _domainMin;

    /// <summary>三个通道的输入上界。</summary>
    public ReadOnlySpan<float> DomainMax => _domainMax;

    /// <summary>底层 RGB 交错数据（长度 = Size³ × 3），只读访问。</summary>
    public ReadOnlySpan<float> GetRawData() => _data;

    /// <summary>创建单位 LUT（不改变颜色）。</summary>
    public static Lut3D CreateIdentity(int size = 33)
    {
        return Create(size, static (r, g, b) => (r, g, b));
    }

    /// <summary>
    /// 通过颜色变换函数生成 LUT。输入坐标按 0..1 均匀采样，
    /// 输出自动 clamp 到 0..1（预设以此保证像素编码安全）。
    /// </summary>
    public static Lut3D Create(int size, Func<float, float, float, (float R, float G, float B)> transform)
    {
        ValidateSupportedSize(size);
        ArgumentNullException.ThrowIfNull(transform);

        int count = size * size * size;
        var data = new float[count * 3];
        float scale = size - 1;
        int index = 0;

        // 红色最快、蓝色最慢，与 .cube 文件顺序一致
        for (int b = 0; b < size; b++)
        {
            float bf = b / scale;
            for (int g = 0; g < size; g++)
            {
                float gf = g / scale;
                for (int r = 0; r < size; r++)
                {
                    float rf = r / scale;
                    var (rr, gg, bb) = transform(rf, gf, bf);
                    data[index++] = Clamp01(rr);
                    data[index++] = Clamp01(gg);
                    data[index++] = Clamp01(bb);
                }
            }
        }

        return new Lut3D(size, data, [0f, 0f, 0f], [1f, 1f, 1f], string.Empty);
    }

    /// <summary>
    /// 解析 .cube 文本。支持注释、TITLE、LUT_3D_SIZE、DOMAIN_MIN / DOMAIN_MAX；
    /// 不支持 1D LUT 与未知指令，遇到时会明确报错而不是静默忽略。
    /// </summary>
    public static Lut3D ParseCube(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxTextCharacters)
        {
            throw new LutFormatException(
                $"LUT 文本过大（{text.Length:N0} 字符，上限 {MaxTextCharacters:N0}），已拒绝解析。");
        }

        int? size = null;
        float[]? domainMin = null;
        float[]? domainMax = null;
        string title = string.Empty;
        var values = new List<float>();
        bool dataStarted = false;
        int lineNumber = 0;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (line.Length > MaxLineLength)
            {
                throw new LutFormatException($"第 {lineNumber} 行过长（{line.Length} 字符），文件可能已损坏。");
            }

            string trimmed = line.Trim().TrimStart('﻿');
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            // 指令行以字母开头；数据行以数字 / + / - / . 开头
            if (char.IsLetter(trimmed[0]))
            {
                if (dataStarted)
                {
                    throw new LutFormatException($"第 {lineNumber} 行：数据区之后不允许再出现指令“{trimmed}”。");
                }

                string[] tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                string directive = tokens[0].ToUpperInvariant();
                switch (directive)
                {
                    case "LUT_3D_SIZE":
                        if (size is not null)
                        {
                            throw new LutFormatException($"第 {lineNumber} 行：LUT_3D_SIZE 重复出现。");
                        }

                        if (tokens.Length != 2)
                        {
                            throw new LutFormatException($"第 {lineNumber} 行：LUT_3D_SIZE 需要且仅需要一个整数。");
                        }

                        if (!int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSize))
                        {
                            throw new LutFormatException($"第 {lineNumber} 行：LUT_3D_SIZE 不是合法整数“{tokens[1]}”。");
                        }

                        ValidateSupportedSize(parsedSize, lineNumber);
                        size = parsedSize;
                        break;

                    case "DOMAIN_MIN":
                    case "DOMAIN_MAX":
                        if (tokens.Length != 4)
                        {
                            throw new LutFormatException($"第 {lineNumber} 行：{tokens[0]} 需要三个浮点数。");
                        }

                        var domain = new float[3];
                        for (int i = 0; i < 3; i++)
                        {
                            domain[i] = ParseFloat(tokens[i + 1], lineNumber, tokens[0]);
                        }

                        if (directive == "DOMAIN_MIN")
                        {
                            if (domainMin is not null)
                            {
                                throw new LutFormatException($"第 {lineNumber} 行：DOMAIN_MIN 重复出现。");
                            }

                            domainMin = domain;
                        }
                        else
                        {
                            if (domainMax is not null)
                            {
                                throw new LutFormatException($"第 {lineNumber} 行：DOMAIN_MAX 重复出现。");
                            }

                            domainMax = domain;
                        }

                        break;

                    case "TITLE":
                        // TITLE 允许带引号与空格，仅保留用于展示，不影响调色
                        title = tokens.Length > 1
                            ? string.Join(' ', tokens.Skip(1)).Trim('"')
                            : string.Empty;
                        if (title.Length > 200)
                        {
                            title = title[..200];
                        }

                        break;

                    case "LUT_1D_SIZE":
                        throw new LutFormatException($"第 {lineNumber} 行：仅支持 3D LUT，不支持 LUT_1D_SIZE。");

                    default:
                        throw new LutFormatException($"第 {lineNumber} 行：未知指令“{tokens[0]}”。");
                }

                continue;
            }

            // 数据行：必须已经声明尺寸
            if (size is null)
            {
                throw new LutFormatException($"第 {lineNumber} 行：数据出现在 LUT_3D_SIZE 之前。");
            }

            dataStarted = true;
            string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                throw new LutFormatException($"第 {lineNumber} 行：LUT 数据应为 3 个浮点数，实际为 {parts.Length} 个。");
            }

            int expectedValues = size.Value * size.Value * size.Value * 3;
            if (values.Count + 3 > expectedValues)
            {
                throw new LutFormatException(
                    $"第 {lineNumber} 行：数据行数量超过 {size.Value}³，文件可能损坏。");
            }

            for (int i = 0; i < 3; i++)
            {
                values.Add(ParseFloat(parts[i], lineNumber, "LUT 数据"));
            }
        }

        if (size is null)
        {
            throw new LutFormatException("缺少 LUT_3D_SIZE 指令，无法确定 LUT 尺寸。");
        }

        int expectedCount = size.Value * size.Value * size.Value;
        if (values.Count != expectedCount * 3)
        {
            throw new LutFormatException(
                $"LUT 数据数量不匹配：{size.Value}³ 需要 {expectedCount} 行，实际只有 {values.Count / 3} 行。");
        }

        float[] min = domainMin ?? [0f, 0f, 0f];
        float[] max = domainMax ?? [1f, 1f, 1f];
        for (int i = 0; i < 3; i++)
        {
            if (!float.IsFinite(min[i]) || !float.IsFinite(max[i]))
            {
                throw new LutFormatException("DOMAIN_MIN / DOMAIN_MAX 包含非有限数值。");
            }

            if (max[i] <= min[i])
            {
                throw new LutFormatException(
                    $"DOMAIN_MAX 必须大于 DOMAIN_MIN（通道 {i + 1}: {min[i]} ≥ {max[i]}）。");
            }
        }

        return new Lut3D(size.Value, [.. values], min, max, title);
    }

    /// <summary>是否为本程序支持的 3D LUT 文件扩展名（.cube / .look）。</summary>
    public static bool IsSupportedExtension(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".cube", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".look", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从磁盘读取并解析 .cube / .look 文件。</summary>
    public static Lut3D LoadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new LutFormatException("LUT 文件路径为空。");
        }

        if (!IsSupportedExtension(path))
        {
            throw new LutFormatException("仅支持 .cube 或 .look 3D LUT 文件。");
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new LutFormatException($"LUT 文件不存在：{path}");
            }

            if (info.Length <= 0)
            {
                throw new LutFormatException($"LUT 文件为空：{path}");
            }

            // 64 MiB 上限：正常 .cube 不超过几 MiB，防止误选大文件占满内存
            if (info.Length > MaxTextCharacters)
            {
                throw new LutFormatException(
                    $"LUT 文件过大（{info.Length:N0} 字节，上限 {MaxTextCharacters:N0}）：{path}");
            }

            string text;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                text = streamReader.ReadToEnd();
            }

            return ParseCube(text);
        }
        catch (LutFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new LutFormatException($"无法读取 LUT 文件“{path}”：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 对单个颜色采样并应用强度混合。输入输出范围均为 0..1，越界会先 clamp。
    /// </summary>
    public (float R, float G, float B) Apply(float r, float g, float b, float strength = 1f)
    {
        ValidateStrength(strength);
        if (strength == 0f)
        {
            return (Clamp01(r), Clamp01(g), Clamp01(b));
        }

        float ir = Clamp01(r);
        float ig = Clamp01(g);
        float ib = Clamp01(b);
        var sampled = Sample(ir, ig, ib);

        return (
            Clamp01(ir + (sampled.R - ir) * strength),
            Clamp01(ig + (sampled.G - ig) * strength),
            Clamp01(ib + (sampled.B - ib) * strength));
    }

    /// <summary>
    /// 就地处理 RGBA8888 像素（每像素 4 字节，alpha 原样保留）。
    /// 使用按行并行；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        float strength = 1f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须为正数。");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length < expected)
        {
            throw new ArgumentException($"RGBA 缓冲区过小：需要 {expected} 字节，实际 {rgba.Length} 字节。", nameof(rgba));
        }

        ValidateStrength(strength);
        cancellationToken.ThrowIfCancellationRequested();
        if (strength == 0f)
        {
            return;
        }

        // 小图串行，避免并行调度开销；大图按行并行，行间无数据竞争
        if (height < 64)
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 31) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                ApplyRow(rgba, y, width, strength);
            }

            return;
        }

        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y => ApplyRow(rgba, y, width, strength));
    }

    private void ApplyRow(byte[] rgba, int y, int width, float strength)
    {
        const float Inv255 = 1f / 255f;
        int offset = y * width * 4;
        for (int x = 0; x < width; x++)
        {
            int i = offset + x * 4;
            float r = rgba[i] * Inv255;
            float g = rgba[i + 1] * Inv255;
            float b = rgba[i + 2] * Inv255;

            var sampled = Sample(r, g, b);
            rgba[i] = ToByte(r + (sampled.R - r) * strength);
            rgba[i + 1] = ToByte(g + (sampled.G - g) * strength);
            rgba[i + 2] = ToByte(b + (sampled.B - b) * strength);
            // alpha 保持不变
        }
    }

    private (float R, float G, float B) Sample(float r, float g, float b)
    {
        // 输入域 -> 网格坐标（0..Size-1）
        float fr = Normalize(r, _domainMin[0], _domainMax[0]) * (Size - 1);
        float fg = Normalize(g, _domainMin[1], _domainMax[1]) * (Size - 1);
        float fb = Normalize(b, _domainMin[2], _domainMax[2]) * (Size - 1);

        int r0 = (int)MathF.Floor(fr);
        int g0 = (int)MathF.Floor(fg);
        int b0 = (int)MathF.Floor(fb);

        // clamp 到有效格子（Size 至少为 17，因此 Size-2 >= 15）
        r0 = Math.Clamp(r0, 0, Size - 2);
        g0 = Math.Clamp(g0, 0, Size - 2);
        b0 = Math.Clamp(b0, 0, Size - 2);

        float tr = Math.Clamp(fr - r0, 0f, 1f);
        float tg = Math.Clamp(fg - g0, 0f, 1f);
        float tb = Math.Clamp(fb - b0, 0f, 1f);

        // 三线性插值：沿 r、g、b 依次混合 8 个角点
        float c000R = Get(r0, g0, b0, 0), c000G = Get(r0, g0, b0, 1), c000B = Get(r0, g0, b0, 2);
        float c100R = Get(r0 + 1, g0, b0, 0), c100G = Get(r0 + 1, g0, b0, 1), c100B = Get(r0 + 1, g0, b0, 2);
        float c010R = Get(r0, g0 + 1, b0, 0), c010G = Get(r0, g0 + 1, b0, 1), c010B = Get(r0, g0 + 1, b0, 2);
        float c110R = Get(r0 + 1, g0 + 1, b0, 0), c110G = Get(r0 + 1, g0 + 1, b0, 1), c110B = Get(r0 + 1, g0 + 1, b0, 2);
        float c001R = Get(r0, g0, b0 + 1, 0), c001G = Get(r0, g0, b0 + 1, 1), c001B = Get(r0, g0, b0 + 1, 2);
        float c101R = Get(r0 + 1, g0, b0 + 1, 0), c101G = Get(r0 + 1, g0, b0 + 1, 1), c101B = Get(r0 + 1, g0, b0 + 1, 2);
        float c011R = Get(r0, g0 + 1, b0 + 1, 0), c011G = Get(r0, g0 + 1, b0 + 1, 1), c011B = Get(r0, g0 + 1, b0 + 1, 2);
        float c111R = Get(r0 + 1, g0 + 1, b0 + 1, 0), c111G = Get(r0 + 1, g0 + 1, b0 + 1, 1), c111B = Get(r0 + 1, g0 + 1, b0 + 1, 2);

        float r00 = Lerp(c000R, c100R, tr);
        float g00 = Lerp(c000G, c100G, tr);
        float b00 = Lerp(c000B, c100B, tr);

        float r10 = Lerp(c010R, c110R, tr);
        float g10 = Lerp(c010G, c110G, tr);
        float b10 = Lerp(c010B, c110B, tr);

        float r01 = Lerp(c001R, c101R, tr);
        float g01 = Lerp(c001G, c101G, tr);
        float b01 = Lerp(c001B, c101B, tr);

        float r11 = Lerp(c011R, c111R, tr);
        float g11 = Lerp(c011G, c111G, tr);
        float b11 = Lerp(c011B, c111B, tr);

        float r0f = Lerp(r00, r10, tg);
        float g0f = Lerp(g00, g10, tg);
        float b0f = Lerp(b00, b10, tg);

        float r1f = Lerp(r01, r11, tg);
        float g1f = Lerp(g01, g11, tg);
        float b1f = Lerp(b01, b11, tg);

        return (Lerp(r0f, r1f, tb), Lerp(g0f, g1f, tb), Lerp(b0f, b1f, tb));
    }

    /// <summary>读取指定网格点与通道的值。</summary>
    private float Get(int r, int g, int b, int channel)
    {
        int index = ((b * Size + g) * Size + r) * 3 + channel;
        return _data[index];
    }

    private static float Normalize(float value, float min, float max)
    {
        float normalized = (value - min) / (max - min);
        return Math.Clamp(normalized, 0f, 1f);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float Clamp01(float value)
    {
        if (float.IsNaN(value))
        {
            return 0f;
        }

        return Math.Clamp(value, 0f, 1f);
    }

    private static byte ToByte(float value)
    {
        float clamped = Clamp01(value);
        return (byte)MathF.Round(clamped * 255f, MidpointRounding.AwayFromZero);
    }

    private static float ParseFloat(string token, int lineNumber, string context)
    {
        if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value))
        {
            throw new LutFormatException($"第 {lineNumber} 行：{context} 中的“{token}”不是有限浮点数。");
        }

        // 数值量级兜底：LUT 值通常 ∈ [0,1]，超出 ±1024 视为损坏
        if (MathF.Abs(value) > 1024f)
        {
            throw new LutFormatException($"第 {lineNumber} 行：{context} 数值“{token}”超出合理范围。");
        }

        return value;
    }

    private static void ValidateStrength(float strength)
    {
        if (!float.IsFinite(strength) || strength < 0f || strength > 1f)
        {
            throw new ArgumentOutOfRangeException(nameof(strength), strength, "LUT 强度必须位于 0..1。");
        }
    }

    private static void ValidateSupportedSize(int size, int? lineNumber = null)
    {
        if (!SupportedSizes.Contains(size))
        {
            string where = lineNumber is null ? string.Empty : $"第 {lineNumber} 行：";
            throw new LutFormatException(
                $"{where}不支持的 LUT 尺寸 {size}，仅支持 {string.Join('/', SupportedSizes)}。");
        }
    }
}
