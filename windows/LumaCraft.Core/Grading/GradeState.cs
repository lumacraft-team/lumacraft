namespace LumaCraft.Core.Grading;

/// <summary>
/// 调色页的完整参数快照（不可变 record，便于撤销/重做与工作流映射）。
///
/// 所有默认值均为中性：色轮、主调色、全局调整不改变像素；曲线恒等；
/// LUT 为空且强度为 0；锐化为 0；AI 增强关闭；全局强度 1。
/// 该类型位于 Core，UI 与自动工作流生成器共用同一份状态结构。
/// </summary>
public sealed record GradeState
{
    /// <summary>色温/色调/曝光/对比/轴心/饱和/色相。</summary>
    public Primaries Primaries { get; init; } = Primaries.Neutral;

    /// <summary>Lift / Gamma / Gain / Offset 四向色轮。</summary>
    public ColorWheels Wheels { get; init; } = ColorWheels.Neutral;

    /// <summary>高光/阴影/自然饱和/清晰度/暗角/颗粒（预览会忽略曝光/白平衡等重复项）。</summary>
    public ColorAdjustments Adjustments { get; init; } = ColorAdjustments.Neutral;

    /// <summary>亮度曲线，格式 "x,y;x,y"；空字符串表示恒等。</summary>
    public string LumaCurve { get; init; } = CurveText.IdentityText;

    public string RedCurve { get; init; } = CurveText.IdentityText;

    public string GreenCurve { get; init; } = CurveText.IdentityText;

    public string BlueCurve { get; init; } = CurveText.IdentityText;

    /// <summary>DaVinci 风格 HSL 颜色曲线（色相→色相/饱和/亮度、亮度→饱和、饱和→亮度）。</summary>
    public HslCurves Hsl { get; init; } = HslCurves.Neutral;

    /// <summary>内置预设名或 .cube 文件名；空表示不使用 LUT。</summary>
    public string Lut { get; init; } = string.Empty;

    /// <summary>LUT 强度 0..1；默认 0（选中 LUT 时由界面提升为 1）。</summary>
    public double LutStrength { get; init; }

    /// <summary>3×3 反锐化强度 0..5。</summary>
    public double Sharpen { get; init; }

    public bool DenoiseEnabled { get; init; }

    public string DenoiseModel { get; init; } = "nafnet-denoise-sidd-w64";

    /// <summary>降噪强度 0..1；写入 denoise 节点的 strength 参数，与输入混合。</summary>
    public double DenoiseStrength { get; init; } = 1;

    public bool UpscaleEnabled { get; init; }

    public string UpscaleModel { get; init; } = "heart-4x-otf-gan-fp32";

    public int UpscaleScale { get; init; } = 4;

    /// <summary>超分强度 0..1；写入 upscale 节点的 strength 参数，与高质量缩放的输入混合。</summary>
    public double UpscaleStrength { get; init; } = 1;

    /// <summary>全局强度：out = original + (graded - original) * GlobalStrength。</summary>
    public double GlobalStrength { get; init; } = 1;

    /// <summary>色轮与主调色均为中性。</summary>
    public bool IsColorNeutral => Wheels.IsIdentity() && Primaries.IsIdentity();

    /// <summary>任一曲线非恒等（非法文本也按非恒等处理，避免被静默丢弃）。</summary>
    public bool HasCurves =>
        !CurveText.IsIdentity(LumaCurve) ||
        !CurveText.IsIdentity(RedCurve) ||
        !CurveText.IsIdentity(GreenCurve) ||
        !CurveText.IsIdentity(BlueCurve) ||
        !Hsl.IsIdentity();

    /// <summary>LUT 名称非空且强度大于 0。</summary>
    public bool HasLut => !string.IsNullOrWhiteSpace(Lut) && LutStrength > 0;

    /// <summary>高光/阴影/自然饱和/清晰度/暗角/颗粒任一非中性。</summary>
    public bool HasAdjustments =>
        Adjustments.Highlights != 0f ||
        Adjustments.Shadows != 0f ||
        Adjustments.Vibrance != 0f ||
        Adjustments.Clarity != 0f ||
        Adjustments.Vignette != 0f ||
        Adjustments.Grain != 0f;
}
