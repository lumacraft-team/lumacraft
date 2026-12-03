using System.Text.Json;

namespace LumaCraft.Core.Grading;

/// <summary>自动生成工作流中的一个节点：类型 + 参数（与 Core 节点 schema 对齐）。</summary>
public sealed record GradeWorkflowStage(
    string Type,
    IReadOnlyDictionary<string, JsonElement> Parameters)
{
    /// <summary>读取字符串参数（缺失返回空字符串）。</summary>
    public string GetString(string key)
    {
        return Parameters.TryGetValue(key, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    /// <summary>读取数值参数（缺失返回 <paramref name="fallback"/>）。</summary>
    public double GetDouble(string key, double fallback = 0)
    {
        return Parameters.TryGetValue(key, out JsonElement value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetDouble(out double number)
            ? number
            : fallback;
    }
}

/// <summary>调色页自动工作流计划：名称、描述与固定线性节点链。</summary>
public sealed record GradeWorkflowPlan(
    string Name,
    string Description,
    IReadOnlyList<GradeWorkflowStage> Stages);

/// <summary>调色页导出/压缩选项：写入生成工作流的 save 节点。</summary>
public sealed record GradeWorkflowExport(string Format = "jpeg", int Quality = 90, bool Lossless = false)
{
    public string EffectiveFormat => Lossless
        ? "png"
        : Format is "png" or "jpeg" or "webp" ? Format : "jpeg";

    public int EffectiveQuality => Math.Clamp(Quality, 1, 100);
}

/// <summary>
/// 把 <see cref="GradeState"/> 映射为固定线性工作流链（load → 调色阶段 → save）。
///
/// 规则严格遵循 docs/manual-grading.md 第 6 节：
/// - 仅包含非中性阶段；
/// - 顺序固定：colorWheels → curves → colorAdjust → lut → denoise → sharpen → upscale → save；
/// - 预览不执行 AI 阶段，但节点参数照常带入工作流；
/// - 工作流默认名 "手动调色 · &lt;图片文件名不含扩展名&gt;"。
/// </summary>
public static class GradeWorkflowBuilder
{
    public const string NamePrefix = "手动调色 · ";
    public const string DefaultImageStem = "未命名";
    public const string DefaultDescription =
        "由调色页自动生成：色轮/主调色 → 曲线 → HSL 颜色曲线 → 全局调整 → LUT → 降噪 → 锐化 → 超分 → 保存；" +
        "全局强度会缩放各阶段参数，AI 阶段仅在应用/导出时执行。近似 sRGB 管线，不承诺与 DaVinci 逐像素一致。";

    /// <summary>根据调色状态生成工作流计划。</summary>
    public static GradeWorkflowPlan Build(GradeState state, string? imagePathOrName)
    {
        return Build(state, imagePathOrName, null);
    }

    /// <summary>根据调色状态与导出压缩选项生成工作流计划。</summary>
    public static GradeWorkflowPlan Build(
        GradeState state,
        string? imagePathOrName,
        GradeWorkflowExport? export)
    {
        ArgumentNullException.ThrowIfNull(state);
        export ??= new GradeWorkflowExport();

        var stages = new List<GradeWorkflowStage>
        {
            new("load", new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase))
        };

        double global = double.IsFinite(state.GlobalStrength)
            ? Math.Clamp(state.GlobalStrength, 0, 1)
            : 1;

        if (!state.IsColorNeutral && global > 0)
        {
            stages.Add(BuildColorWheelsStage(state, global));
        }

        // 先解析曲线，确保非法文本不会被静默当作恒等曲线而丢失。
        Curve luma = CurveText.ParseOrIdentity(state.LumaCurve);
        Curve red = CurveText.ParseOrIdentity(state.RedCurve);
        Curve green = CurveText.ParseOrIdentity(state.GreenCurve);
        Curve blue = CurveText.ParseOrIdentity(state.BlueCurve);
        if (global > 0 &&
            (!luma.IsIdentity() || !red.IsIdentity() || !green.IsIdentity() || !blue.IsIdentity()))
        {
            stages.Add(new GradeWorkflowStage(
                "curves",
                Parameters(
                    ("luma", JsonSerializer.SerializeToElement(ScaleCurveText(state.LumaCurve, global))),
                    ("red", JsonSerializer.SerializeToElement(ScaleCurveText(state.RedCurve, global))),
                    ("green", JsonSerializer.SerializeToElement(ScaleCurveText(state.GreenCurve, global))),
                    ("blue", JsonSerializer.SerializeToElement(ScaleCurveText(state.BlueCurve, global))))));
        }

        if (global > 0 && !state.Hsl.IsIdentity())
        {
            stages.Add(new GradeWorkflowStage(
                "hslCurves",
                Parameters(
                    ("hueVsHue", JsonSerializer.SerializeToElement(
                        ScaleCurveText(state.Hsl.HueVsHue, global, towardsIdentity: true))),
                    ("hueVsSat", JsonSerializer.SerializeToElement(
                        ScaleCurveText(state.Hsl.HueVsSat, global, towardsIdentity: false))),
                    ("hueVsLum", JsonSerializer.SerializeToElement(
                        ScaleCurveText(state.Hsl.HueVsLum, global, towardsIdentity: false))),
                    ("lumVsSat", JsonSerializer.SerializeToElement(
                        ScaleCurveText(state.Hsl.LumVsSat, global, towardsIdentity: false))),
                    ("satVsLum", JsonSerializer.SerializeToElement(
                        ScaleCurveText(state.Hsl.SatVsLum, global, towardsIdentity: false))))));
        }

        if (state.HasAdjustments && global > 0)
        {
            stages.Add(new GradeWorkflowStage(
                "colorAdjust",
                Parameters(
                    ("highlights", Number(state.Adjustments.Highlights)),
                    ("shadows", Number(state.Adjustments.Shadows)),
                    ("vibrance", Number(state.Adjustments.Vibrance)),
                    ("clarity", Number(state.Adjustments.Clarity)),
                    ("vignette", Number(state.Adjustments.Vignette)),
                    ("grain", Number(state.Adjustments.Grain)),
                    ("strength", Number(global)))));
        }

        if (state.HasLut && global > 0)
        {
            stages.Add(new GradeWorkflowStage(
                "lut",
                Parameters(
                    ("lut", JsonSerializer.SerializeToElement(state.Lut.Trim())),
                    ("strength", Number(Math.Clamp(state.LutStrength, 0, 1) * global)))));
        }

        if (state.DenoiseEnabled && global > 0 && state.DenoiseStrength > 0)
        {
            string model = string.IsNullOrWhiteSpace(state.DenoiseModel)
                ? "nafnet-denoise-sidd-w64"
                : state.DenoiseModel.Trim();
            stages.Add(new GradeWorkflowStage(
                "denoise",
                Parameters(
                    ("model", JsonSerializer.SerializeToElement(model)),
                    ("strength", Number(Math.Clamp(state.DenoiseStrength, 0, 1) * global)))));
        }

        double sharpen = Math.Clamp(state.Sharpen, 0, 5) * global;
        if (sharpen > 0)
        {
            stages.Add(new GradeWorkflowStage(
                "sharpen",
                Parameters(("amount", Number(Math.Clamp(sharpen, 0, 5))))));
        }

        if (state.UpscaleEnabled && global > 0 && state.UpscaleStrength > 0)
        {
            string model = string.IsNullOrWhiteSpace(state.UpscaleModel)
                ? "heart-4x-otf-gan-fp32"
                : state.UpscaleModel.Trim();
            stages.Add(new GradeWorkflowStage(
                "upscale",
                Parameters(
                    ("model", JsonSerializer.SerializeToElement(model)),
                    ("scale", JsonSerializer.SerializeToElement(Math.Clamp(state.UpscaleScale, 1, 8))),
                    ("strength", Number(Math.Clamp(state.UpscaleStrength, 0, 1) * global)),
                    ("preferCuda", JsonSerializer.SerializeToElement(true)))));
        }

        stages.Add(new GradeWorkflowStage(
            "save",
            Parameters(
                ("format", JsonSerializer.SerializeToElement(export.EffectiveFormat)),
                ("quality", JsonSerializer.SerializeToElement(export.EffectiveQuality)),
                ("suffix", JsonSerializer.SerializeToElement("_graded")),
                ("directory", JsonSerializer.SerializeToElement(string.Empty)))));

        return new GradeWorkflowPlan(BuildName(imagePathOrName), DefaultDescription, stages);
    }

    /// <summary>默认名称："手动调色 · &lt;文件名不含扩展名&gt;"，并截断到工作流名称上限。</summary>
    public static string BuildName(string? imagePathOrName)
    {
        string stem = DefaultImageStem;
        if (!string.IsNullOrWhiteSpace(imagePathOrName))
        {
            try
            {
                string? fileName = Path.GetFileName(imagePathOrName.Trim());
                string? withoutExtension = Path.GetFileNameWithoutExtension(fileName);
                if (!string.IsNullOrWhiteSpace(withoutExtension))
                {
                    stem = withoutExtension.Trim();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                stem = DefaultImageStem;
            }
        }

        string name = NamePrefix + stem;
        return name.Length > 120 ? name[..120] : name;
    }

    private static GradeWorkflowStage BuildColorWheelsStage(GradeState state, double global)
    {
        ColorWheelValue lift = ScaleWheel(state.Wheels.Lift, global);
        ColorWheelValue gamma = ScaleWheel(state.Wheels.Gamma, global);
        ColorWheelValue gain = ScaleWheel(state.Wheels.Gain, global);
        ColorWheelValue offset = ScaleWheel(state.Wheels.Offset, global);
        Primaries primaries = state.Primaries;

        return new GradeWorkflowStage(
            "colorWheels",
            Parameters(
                ("liftR", Number(lift.Red)),
                ("liftG", Number(lift.Green)),
                ("liftB", Number(lift.Blue)),
                ("liftMaster", Number(lift.Master)),
                ("gammaR", Number(gamma.Red)),
                ("gammaG", Number(gamma.Green)),
                ("gammaB", Number(gamma.Blue)),
                ("gammaMaster", Number(gamma.Master)),
                ("gainR", Number(gain.Red)),
                ("gainG", Number(gain.Green)),
                ("gainB", Number(gain.Blue)),
                ("gainMaster", Number(gain.Master)),
                ("offsetR", Number(offset.Red)),
                ("offsetG", Number(offset.Green)),
                ("offsetB", Number(offset.Blue)),
                ("offsetMaster", Number(offset.Master)),
                ("temperature", Number(primaries.Temperature * global)),
                ("tint", Number(primaries.Tint * global)),
                ("exposure", Number(primaries.Exposure * global)),
                ("contrast", Number(primaries.Contrast * global)),
                ("pivot", Number(primaries.Pivot)),
                ("saturation", Number(primaries.Saturation * global)),
                ("hue", Number(primaries.HueDegrees * global))));
    }

    private static ColorWheelValue ScaleWheel(ColorWheelValue wheel, double global)
    {
        return new ColorWheelValue(
            (float)(wheel.Red * global),
            (float)(wheel.Green * global),
            (float)(wheel.Blue * global),
            (float)(wheel.Master * global));
    }

    private static string NormalizeCurveText(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? CurveText.IdentityText : text.Trim();
    }

    /// <summary>
    /// 全局强度对曲线的影响：每个控制点 y 向中性目标收缩。
    /// <paramref name="towardsIdentity"/> 为 true 时目标 y=x（RGB/Hue vs Hue），
    /// 为 false 时目标 y=0.5（Hue vs Sat 等因数曲线）。
    /// </summary>
    private static string ScaleCurveText(string? text, double strength, bool towardsIdentity = true)
    {
        string normalized = NormalizeCurveText(text);
        if (strength >= 1)
        {
            return normalized;
        }

        if (!CurveText.TryParse(normalized, out Curve curve, out _))
        {
            return normalized;
        }

        IEnumerable<CurvePoint> points = curve.ControlPoints.Select(point =>
        {
            float target = towardsIdentity ? point.X : 0.5f;
            return new CurvePoint(
                point.X,
                (float)Math.Clamp(target + (point.Y - target) * strength, 0, 1));
        });
        return CurveText.Format(points);
    }

    private static JsonElement Number(double value)
    {
        // 统一用 double 序列化，避免 float 往返出现 0.100000001 之类的噪声
        return JsonSerializer.SerializeToElement(value);
    }

    private static IReadOnlyDictionary<string, JsonElement> Parameters(
        params (string Key, JsonElement Value)[] values)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, JsonElement value) in values)
        {
            dictionary[key] = value;
        }

        return dictionary;
    }
}
