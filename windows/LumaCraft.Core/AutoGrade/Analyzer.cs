using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.AutoGrade;

/// <summary>图像统计特征（0..1 归一化，供 UI/调试与风格评分使用）。</summary>
public sealed record ImageStatistics
{
    public const double DarkLumaThreshold = 0.30;

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>实际参与统计的采样点数。</summary>
    public int SampleCount { get; init; }

    public double MeanLuma { get; init; }

    /// <summary>亮度直方图 5% 分位。</summary>
    public double P5 { get; init; }

    /// <summary>亮度直方图 50% 分位（中位亮度）。</summary>
    public double P50 { get; init; }

    /// <summary>亮度直方图 95% 分位。</summary>
    public double P95 { get; init; }

    /// <summary>亮度 ≤ 0.02 的像素比例（死黑裁切）。</summary>
    public double ShadowClipRatio { get; init; }

    /// <summary>亮度 ≥ 0.98 的像素比例（高光溢出）。</summary>
    public double HighlightClipRatio { get; init; }

    /// <summary>亮度标准差，衡量对比度。</summary>
    public double ContrastStd { get; init; }

    /// <summary>HSV 饱和度均值。</summary>
    public double MeanSaturation { get; init; }

    public double MeanR { get; init; }

    public double MeanG { get; init; }

    public double MeanB { get; init; }

    /// <summary>色偏强度：RGB 均值相对灰色均值的最大偏离 / 灰色均值。</summary>
    public double CastStrength { get; init; }

    /// <summary>冷暖倾向：正值偏暖（R 多），负值偏冷（B 多）。</summary>
    public double WarmBias { get; init; }

    /// <summary>肤色像素占比（YCbCr 阈值）。</summary>
    public double SkinRatio { get; init; }

    /// <summary>绿色植被像素占比。</summary>
    public double VegetationRatio { get; init; }

    /// <summary>蓝色天空/水面像素占比。</summary>
    public double SkyWaterRatio { get; init; }

    public double GreenBlueRatio => Math.Clamp(VegetationRatio + SkyWaterRatio, 0, 1);

    public bool IsDark => MeanLuma < DarkLumaThreshold;
}

/// <summary>
/// EXIF / LC_META 先验。字段全部可空；缺失时不影响启发式评分。
/// </summary>
public sealed record MetadataPriors
{
    public bool HasMetadata { get; init; }

    public int? Iso { get; init; }

    public double? ShutterSeconds { get; init; }

    public int? WhiteBalanceKelvin { get; init; }

    public double? ExposureCompensation { get; init; }

    public bool FlatProfile { get; init; }

    public string? Lut { get; init; }

    public string? Lens { get; init; }

    public bool Flash { get; init; }

    public static MetadataPriors FromMetadata(ImageMetadataResult? metadata)
    {
        if (metadata is null)
        {
            return new MetadataPriors();
        }

        CaptureMetadata? capture = metadata.Capture;
        double? shutterSeconds = metadata.ExposureSeconds;
        if (shutterSeconds is null && capture?.ShutterNs is long ns && ns > 0)
        {
            shutterSeconds = ns / 1_000_000_000.0;
        }

        int? iso = metadata.Iso ?? capture?.Iso;

        return new MetadataPriors
        {
            HasMetadata = metadata.Exists && (metadata.HasExif || capture is not null),
            Iso = iso,
            ShutterSeconds = shutterSeconds,
            WhiteBalanceKelvin = capture?.WhiteBalanceKelvin,
            ExposureCompensation = capture?.ExposureCompensation,
            FlatProfile = capture?.FlatProfile ?? false,
            Lut = capture?.Lut,
            Lens = metadata.Lens ?? capture?.Lens,
            Flash = capture?.Flash ?? false
        };
    }
}

/// <summary>一条风格建议。</summary>
public sealed record StyleSuggestion(
    string StyleId,
    string Name,
    string Category,
    double Score,
    IReadOnlyList<string> Reasons);

/// <summary>自动调色分析结果；Suggestions 固定按分数降序。</summary>
public sealed record AnalysisResult(
    ImageStatistics Statistics,
    IReadOnlyList<StyleSuggestion> Suggestions,
    MetadataPriors Priors)
{
    public StyleSuggestion? Best => Suggestions.Count == 0 ? null : Suggestions[0];
}

/// <summary>
/// 自动调色分析器（桌面强化版）。
///
/// 输入是降采样图（默认长边 ≤ 512），统计：
/// 直方图分位、裁切、对比度、饱和度、色偏、肤色、绿/蓝占比；
/// 再结合 EXIF/LC_META 先验（ISO、快门、白平衡、曝光补偿、平化 Log）给出 3 条风格建议。
///
/// 边界说明：这是启发式统计 + 预设参数，不是训练好的美学大模型；
/// UI 文案应标注“端侧智能分析/启发式建议”，不得宣称大模型自动调色。
/// </summary>
public sealed class Analyzer
{
    public const int DefaultMaxDimension = 512;
    public const int DefaultSuggestionCount = 3;
    public const int MaxSamples = 200_000;

    /// <summary>
    /// 分析位图并返回 3 条风格建议。位图不会被修改或释放。
    /// </summary>
    public AnalysisResult Analyze(
        SKBitmap bitmap,
        ImageMetadataResult? metadata = null,
        StyleLibrary? library = null,
        int maxDimension = DefaultMaxDimension,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (maxDimension is < 32 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDimension), "maxDimension 必须位于 32..4096。");
        }

        SKBitmap? downscaled = null;
        try
        {
            SKBitmap sample = bitmap;
            int longest = Math.Max(bitmap.Width, bitmap.Height);
            if (longest > maxDimension)
            {
                double scale = (double)maxDimension / longest;
                int width = Math.Max(1, (int)Math.Round(bitmap.Width * scale, MidpointRounding.AwayFromZero));
                int height = Math.Max(1, (int)Math.Round(bitmap.Height * scale, MidpointRounding.AwayFromZero));
                downscaled = SkiaImageCodec.Resize(
                    bitmap, width, height, SkiaImageCodec.DefaultMaxPixels, cancellationToken);
                sample = downscaled;
            }

            byte[] rgba = SkiaImageCodec.ToRgbaBytes(sample);
            ImageStatistics statistics = ComputeStatistics(
                rgba, sample.Width, sample.Height, cancellationToken);
            MetadataPriors priors = MetadataPriors.FromMetadata(metadata);
            IReadOnlyList<StyleSuggestion> suggestions = SuggestStyles(
                statistics, priors, library ?? StyleLibrary.Default, DefaultSuggestionCount);
            return new AnalysisResult(statistics, suggestions, priors);
        }
        finally
        {
            downscaled?.Dispose();
        }
    }

    /// <summary>异步包装：分析属于 CPU 密集任务，放到线程池。</summary>
    public Task<AnalysisResult> AnalyzeAsync(
        SKBitmap bitmap,
        ImageMetadataResult? metadata = null,
        StyleLibrary? library = null,
        int maxDimension = DefaultMaxDimension,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => Analyze(bitmap, metadata, library, maxDimension, cancellationToken),
            cancellationToken);
    }

    /// <summary>从 RGBA8888 像素统计特征；alpha=0 的像素不参与统计。</summary>
    public ImageStatistics ComputeStatistics(
        byte[] rgba,
        int width,
        int height,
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

        long totalPixels = (long)width * height;
        int step = Math.Max(1, (int)Math.Sqrt((double)totalPixels / MaxSamples));
        var histogram = new int[256];
        long count = 0;
        double sumLuma = 0;
        double sumLumaSquares = 0;
        double sumSaturation = 0;
        double sumR = 0;
        double sumG = 0;
        double sumB = 0;
        long skinCount = 0;
        long greenCount = 0;
        long blueCount = 0;
        long shadowClipCount = 0;
        long highlightClipCount = 0;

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
                if (rgba[offset + 3] == 0)
                {
                    continue;
                }

                float r = rgba[offset] / 255f;
                float g = rgba[offset + 1] / 255f;
                float b = rgba[offset + 2] / 255f;
                float luma = ColorMath.Luma(r, g, b);

                histogram[Math.Clamp((int)(luma * 255f), 0, 255)]++;
                sumLuma += luma;
                sumLumaSquares += (double)luma * luma;
                sumR += r;
                sumG += g;
                sumB += b;

                float maxChannel = MathF.Max(r, MathF.Max(g, b));
                float minChannel = MathF.Min(r, MathF.Min(g, b));
                sumSaturation += maxChannel <= 1e-6f
                    ? 0
                    : ((maxChannel - minChannel) / maxChannel);

                if (luma <= 0.02f) shadowClipCount++;
                if (luma >= 0.98f) highlightClipCount++;

                int r8 = (int)(r * 255f);
                int g8 = (int)(g * 255f);
                int b8 = (int)(b * 255f);
                if (IsSkin(r8, g8, b8))
                {
                    skinCount++;
                }

                // 亮度太低时色相不可靠（噪声/欠曝），不参与绿蓝占比
                if (maxChannel >= 0.15f)
                {
                    if (g > r * 1.08f && g > b * 1.08f)
                    {
                        greenCount++;
                    }

                    if (b > r * 1.12f && b >= g * 0.85f)
                    {
                        blueCount++;
                    }
                }

                count++;
            }
        }

        long safeCount = Math.Max(1, count);
        double mean = sumLuma / safeCount;
        double variance = Math.Max(0, sumLumaSquares / safeCount - mean * mean);
        double meanR = sumR / safeCount;
        double meanG = sumG / safeCount;
        double meanB = sumB / safeCount;
        double neutral = (meanR + meanG + meanB) / 3.0;
        double castStrength = neutral <= 1e-4
            ? 0
            : Math.Clamp(
                Math.Max(Math.Abs(meanR - neutral), Math.Max(Math.Abs(meanG - neutral), Math.Abs(meanB - neutral))) / neutral,
                0,
                1);
        double warmBias = neutral <= 1e-4 ? 0 : Math.Clamp((meanR - meanB) / neutral, -1, 1);

        return new ImageStatistics
        {
            Width = width,
            Height = height,
            SampleCount = (int)Math.Min(count, int.MaxValue),
            MeanLuma = Math.Clamp(mean, 0, 1),
            P5 = Percentile(histogram, count, 0.05),
            P50 = Percentile(histogram, count, 0.50),
            P95 = Percentile(histogram, count, 0.95),
            ShadowClipRatio = Math.Clamp((double)shadowClipCount / safeCount, 0, 1),
            HighlightClipRatio = Math.Clamp((double)highlightClipCount / safeCount, 0, 1),
            ContrastStd = Math.Clamp(Math.Sqrt(variance), 0, 1),
            MeanSaturation = Math.Clamp(sumSaturation / safeCount, 0, 1),
            MeanR = meanR,
            MeanG = meanG,
            MeanB = meanB,
            CastStrength = castStrength,
            WarmBias = warmBias,
            SkinRatio = Math.Clamp((double)skinCount / safeCount, 0, 1),
            VegetationRatio = Math.Clamp((double)greenCount / safeCount, 0, 1),
            SkyWaterRatio = Math.Clamp((double)blueCount / safeCount, 0, 1)
        };
    }

    /// <summary>基于已计算统计特征生成风格建议（固定 3 条，稳定排序）。</summary>
    public IReadOnlyList<StyleSuggestion> SuggestStyles(
        ImageStatistics statistics,
        MetadataPriors? priors,
        StyleLibrary library,
        int count = DefaultSuggestionCount)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        ArgumentNullException.ThrowIfNull(library);
        if (count <= 0)
        {
            return [];
        }

        MetadataPriors safePriors = priors ?? new MetadataPriors();
        var scored = new List<(StylePreset Style, double Score)>(library.Styles.Count);
        foreach (StylePreset style in library.Styles)
        {
            double score = ScoreStyle(style, statistics, safePriors);
            if (!double.IsFinite(score))
            {
                score = 0;
            }

            // 热度作为很小的同画像排序权重：同类风格分数接近时优先推荐更常用的风格
            score += style.Popularity * 0.0005;
            scored.Add((style, Math.Clamp(score, 0, 1)));
        }

        // OrderByDescending 是稳定排序：同分保持风格库声明顺序，保证结果可复现
        return scored
            .OrderByDescending(static item => item.Score)
            .Take(count)
            .Select(item => new StyleSuggestion(
                item.Style.Id,
                item.Style.Name,
                item.Style.Category,
                item.Score,
                BuildReasons(item.Style, statistics, safePriors)))
            .ToArray();
    }

    /// <summary>
    /// 把风格 + 图像统计 + EXIF 先验合成为可直接应用的配方。
    /// 曝光会按中位亮度轻微自适应；高 ISO/慢快门会降低清晰度，平化 Log 会补回对比。
    /// </summary>
    public GradeRecipe BuildRecipe(
        StylePreset style,
        ImageStatistics statistics,
        MetadataPriors? priors)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(statistics);
        MetadataPriors safePriors = priors ?? new MetadataPriors();

        ColorAdjustments adjustments = style.Adjustments.Sanitized();

        // 曝光自适应权重：夜景更积极，文档更保守；其余保持轻微校正
        double autoWeight = style.ScoreProfile switch
        {
            "night" => 0.9,
            "document" => 0.1,
            "portrait" or "film" => 0.25,
            _ => 0.4
        };
        float autoExposure = (float)((0.5 - statistics.P50) * autoWeight);
        adjustments = adjustments with
        {
            Exposure = Math.Clamp(adjustments.Exposure + autoExposure, -5f, 5f)
        };

        if (safePriors.Iso is int iso && iso >= 1600)
        {
            // 高 ISO 噪声多：降低清晰度，避免把噪点当细节放大
            adjustments = adjustments with { Clarity = adjustments.Clarity - 0.08f };
        }

        if (safePriors.ShutterSeconds is double seconds && seconds >= 1.0 / 30.0)
        {
            // 慢快门可能有运动模糊：清晰度保守
            adjustments = adjustments with { Clarity = adjustments.Clarity - 0.05f };
        }

        if (safePriors.FlatProfile)
        {
            adjustments = adjustments with
            {
                Contrast = adjustments.Contrast + 0.08f,
                Saturation = adjustments.Saturation + 0.08f,
                Vibrance = adjustments.Vibrance + 0.05f
            };
        }

        if (safePriors.WhiteBalanceKelvin is int kelvin)
        {
            if (kelvin < 3800)
            {
                adjustments = adjustments with { Temperature = adjustments.Temperature - 0.08f };
            }
            else if (kelvin > 6500)
            {
                adjustments = adjustments with { Temperature = adjustments.Temperature + 0.08f };
            }
        }

        if (safePriors.ExposureCompensation is double ev && ev <= -0.7)
        {
            adjustments = adjustments with { Exposure = adjustments.Exposure + 0.10f };
        }

        if (safePriors.Flash && string.Equals(style.ScoreProfile, "portrait", StringComparison.OrdinalIgnoreCase))
        {
            adjustments = adjustments with { Highlights = adjustments.Highlights - 0.05f };
        }

        return new GradeRecipe(
            style.Id,
            style.Name,
            adjustments.Sanitized(),
            style.Curves,
            style.GetLut(),
            style.Strength);
    }

    private IReadOnlyList<string> BuildReasons(
        StylePreset style,
        ImageStatistics statistics,
        MetadataPriors priors)
    {
        var reasons = new List<string>(4)
        {
            BuildStyleReason(style, statistics)
        };

        foreach (string note in BuildMetadataReasons(priors))
        {
            if (reasons.Count >= 3)
            {
                break;
            }

            reasons.Add(note);
        }

        return reasons;
    }

    private static string BuildStyleReason(StylePreset style, ImageStatistics statistics)
    {
        string profile = string.IsNullOrWhiteSpace(style.ScoreProfile) ? "generic" : style.ScoreProfile;
        return profile switch
        {
            "natural" or "airy" =>
                $"中位亮度 {Percent(statistics.P50)}、对比度 {Percent(statistics.ContrastStd)}；" +
                "轻微提亮阴影并压回高光，保留自然色彩",
            "portrait" =>
                $"肤色区域约 {Percent(statistics.SkinRatio)}；降低对比与清晰度，让肤色更干净柔和",
            "landscape" =>
                $"绿色/蓝色占比约 {Percent(statistics.GreenBlueRatio)}、饱和度 {Percent(statistics.MeanSaturation)}；" +
                "增强层次与色彩，突出风光细节",
            "food" =>
                $"画面偏暖且饱和度 {Percent(statistics.MeanSaturation)}；加强暖调与色彩，让食物更有食欲",
            "night" =>
                $"画面偏暗（中位亮度 {Percent(statistics.P50)}）；提亮暗部、压制高光溢出并减少过度锐化",
            "cinema" =>
                $"对比度 {Percent(statistics.ContrastStd)}、存在色偏；青橙分离并压暗四角，增强电影感",
            "film" =>
                $"中等对比与柔和色彩（饱和度 {Percent(statistics.MeanSaturation)}）；降低饱和度并加入轻微颗粒",
            "mono" =>
                "画面色彩信息较少或对比清晰；转为黑白突出明暗与结构",
            "cyber" =>
                $"暗部与冷色占比 {Percent(statistics.SkyWaterRatio)}；青紫分离与高饱和，呈现霓虹风格",
            "warm" =>
                $"画面偏冷（暖色偏移 {Percent(Math.Max(0, statistics.WarmBias))}）；整体提升色温，营造温暖氛围",
            "cool" =>
                $"画面偏暖（暖色偏移 {Percent(statistics.WarmBias)}）；整体降低色温，呈现清冷观感",
            "document" =>
                $"高亮度占比 {Percent(statistics.P95)}、低饱和；提高对比与清晰度并去除色偏，便于阅读",
            _ => style.Description.Length > 0 ? style.Description : "按画面统计推荐的中性风格"
        };
    }

    private static IEnumerable<string> BuildMetadataReasons(MetadataPriors priors)
    {
        if (!priors.HasMetadata)
        {
            yield break;
        }

        if (priors.Iso is int iso)
        {
            if (iso >= 3200)
            {
                yield return $"EXIF：ISO {iso} 偏高，已减弱锐化并控制噪点观感";
            }
            else if (iso >= 800)
            {
                yield return $"EXIF：ISO {iso}，建议适度提亮阴影并避免过度锐化";
            }
        }

        if (priors.ShutterSeconds is double seconds && seconds >= 1.0 / 30.0)
        {
            yield return $"EXIF：快门 {FormatShutter(seconds)}，可能有运动模糊，清晰度建议保守";
        }

        if (priors.WhiteBalanceKelvin is int kelvin)
        {
            if (kelvin < 3800)
            {
                yield return $"EXIF：白平衡 {kelvin}K 偏暖，色温已轻微回正";
            }
            else if (kelvin > 6500)
            {
                yield return $"EXIF：白平衡 {kelvin}K 偏冷，色温已轻微回正";
            }
        }

        if (priors.ExposureCompensation is double ev && ev <= -0.7)
        {
            yield return $"EXIF：曝光补偿 {ev:0.0} EV，建议轻微提亮";
        }

        if (priors.FlatProfile)
        {
            yield return "EXIF：平化 Log 模拟，已增加对比与饱和度";
        }

        if (!string.IsNullOrWhiteSpace(priors.Lut))
        {
            yield return $"EXIF：拍摄时套用了 LUT「{priors.Lut}」";
        }
    }

    private static double ScoreStyle(StylePreset style, ImageStatistics statistics, MetadataPriors priors)
    {
        double exposureBalance = Math.Clamp(1 - Math.Abs(statistics.P50 - 0.5) * 2, 0, 1);
        double saturation = Math.Clamp(statistics.MeanSaturation, 0, 1);
        double cast = Math.Clamp(statistics.CastStrength, 0, 1);
        double contrast = Math.Clamp(statistics.ContrastStd, 0, 1);
        double skin = Math.Clamp(statistics.SkinRatio, 0, 1);
        double greenBlue = statistics.GreenBlueRatio;
        double warm = Math.Clamp(statistics.WarmBias, -1, 1);
        double darkness = Math.Clamp(1 - (statistics.MeanLuma + statistics.P50) * 0.5, 0, 1);
        int? iso = priors.Iso;

        return (style.ScoreProfile ?? "generic").ToLowerInvariant() switch
        {
            "natural" =>
                0.50 + 0.15 * exposureBalance + 0.10 * (1 - cast) + 0.05 * (1 - saturation) +
                (contrast is >= 0.10 and <= 0.28 ? 0.06 : 0) -
                (statistics.MeanLuma < 0.20 ? 0.12 : 0),
            "airy" =>
                0.44 + 0.20 * exposureBalance + 0.10 * (1 - cast) +
                (statistics.MeanLuma > 0.55 ? 0.08 : 0),
            "portrait" =>
                0.28 + Math.Min(skin * 1.35, 0.55) +
                (skin > 0.02 ? 0.06 : 0) +
                (statistics.P50 is >= 0.25 and <= 0.75 ? 0.05 : 0) +
                (priors.Lens?.Contains("front", StringComparison.OrdinalIgnoreCase) == true ||
                 priors.Lens?.Contains('前') == true ? 0.06 : 0),
            "landscape" =>
                0.24 + Math.Min(greenBlue * 0.62, 0.62) +
                (saturation > 0.25 ? 0.06 : 0) +
                (contrast > 0.15 ? 0.05 : 0) -
                (statistics.MeanLuma < 0.15 ? 0.10 : 0),
            "food" =>
                0.18 + Math.Max(0, warm) * 0.35 + saturation * 0.25 +
                (saturation > 0.35 ? 0.08 : 0),
            "night" =>
                0.16 + darkness * 0.74 +
                (statistics.MeanLuma < 0.12 ? 0.06 : 0) +
                (statistics.HighlightClipRatio > 0.15 ? 0.03 : 0) +
                (iso is >= 1600 ? 0.04 : 0),
            "cinema" =>
                0.22 + Math.Min(contrast, 0.35) * 0.6 + Math.Max(0, warm) * 0.10 +
                statistics.SkyWaterRatio * 0.10 +
                (statistics.ShadowClipRatio > 0.10 ? 0.04 : 0),
            "film" =>
                0.30 +
                (saturation is >= 0.10 and <= 0.40 ? 0.10 : 0) +
                Math.Max(0, warm) * 0.08 +
                (contrast < 0.22 ? 0.05 : 0) +
                (priors.FlatProfile ? 0.06 : 0),
            "mono" =>
                0.18 + (saturation < 0.10 ? 0.18 : 0) + cast * 0.15 +
                (iso is >= 3200 ? 0.08 : 0) -
                (saturation > 0.55 ? 0.05 : 0),
            "cyber" =>
                0.12 + (statistics.MeanLuma < 0.35 ? 0.18 : 0) +
                statistics.SkyWaterRatio * 0.22 +
                (saturation > 0.45 ? 0.06 : 0),
            "vintage" =>
                0.26 + Math.Max(0, warm) * 0.25 +
                (1 - Math.Min(contrast, 0.30) / 0.30) * 0.08,
            "warm" => 0.20 + Math.Max(0, warm) * 0.45,
            "cool" => 0.20 + Math.Max(0, -warm) * 0.45,
            "document" =>
                0.12 +
                (statistics.MeanLuma > 0.55 ? Math.Min((statistics.MeanLuma - 0.55) * 1.40, 0.45) : 0) +
                (1 - saturation) * 0.30 +
                (statistics.P50 > 0.85 && saturation < 0.10 ? 0.12 : 0) +
                (contrast < 0.12 ? 0.10 : 0) -
                (statistics.HighlightClipRatio > 0.05 ? 0.10 : 0),
            _ => 0.20 + 0.10 * (1 - cast) + 0.05 * (1 - saturation)
        };
    }

    private static double Percentile(int[] histogram, long total, double fraction)
    {
        if (total <= 0)
        {
            return 0;
        }

        long target = Math.Max(1, (long)(total * Math.Clamp(fraction, 0, 1)));
        long cumulative = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            cumulative += histogram[i];
            if (cumulative >= target)
            {
                return i / 255.0;
            }
        }

        return 1;
    }

    private static bool IsSkin(int r, int g, int b)
    {
        // YCbCr 肤色阈值（与 Android SkinToneDetector 对齐的常用区间）
        double cb = 128 - 0.168736 * r - 0.331264 * g + 0.5 * b;
        double cr = 128 + 0.5 * r - 0.418688 * g - 0.081312 * b;
        double y = 0.299 * r + 0.587 * g + 0.114 * b;
        return cb is >= 77 and <= 127 &&
               cr is >= 133 and <= 173 &&
               y is >= 30 and <= 250;
    }

    private static string Percent(double value)
    {
        return $"{(int)Math.Round(Math.Clamp(value, 0, 1) * 100, MidpointRounding.AwayFromZero)}%";
    }

    private static string FormatShutter(double seconds)
    {
        if (seconds >= 1)
        {
            return $"{seconds:0.#} s";
        }

        return $"1/{Math.Max(1, (int)Math.Round(1 / seconds, MidpointRounding.AwayFromZero))} s";
    }
}
