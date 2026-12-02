using System.Text.Json;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Lut;

namespace LumaCraft.Core.AutoGrade;

/// <summary>
/// 风格 LUT 配方：用少量可解释参数生成 33³ LUT，避免内置 30+ 个二进制 LUT。
/// 生成结果与 Android 端「代码生成预设」思路一致，仓库体积小、许可证清晰。
/// </summary>
public sealed record StyleLutRecipe
{
    public float Contrast { get; init; }

    public float Saturation { get; init; }

    public float Temperature { get; init; }

    public float Tint { get; init; }

    /// <summary>褪色程度：抬升黑位、轻微压低白位。</summary>
    public float Fade { get; init; }

    public float ShadowR { get; init; }

    public float ShadowG { get; init; }

    public float ShadowB { get; init; }

    public float HighlightR { get; init; }

    public float HighlightG { get; init; }

    public float HighlightB { get; init; }

    public bool IsNeutral()
    {
        return Contrast == 0f && Saturation == 0f && Temperature == 0f && Tint == 0f &&
               Fade == 0f && ShadowR == 0f && ShadowG == 0f && ShadowB == 0f &&
               HighlightR == 0f && HighlightG == 0f && HighlightB == 0f;
    }

    /// <summary>生成 33³ LUT；中性配方返回 null（调用方跳过 LUT 处理）。</summary>
    public Lut3D? BuildLut()
    {
        if (IsNeutral())
        {
            return null;
        }

        return Lut3D.Create(LutPresets.PresetSize, Transform);
    }

    private (float R, float G, float B) Transform(float r, float g, float b)
    {
        // 直接构造 StyleLutRecipe 时可能传入 NaN/越界值；生成 LUT 前统一钳制
        float contrast = ColorMath.Clamp(Contrast, -1f, 1f);
        float saturation = ColorMath.Clamp(Saturation, -1f, 1f);
        float temperature = ColorMath.Clamp(Temperature, -1f, 1f);
        float tint = ColorMath.Clamp(Tint, -1f, 1f);
        float fade = ColorMath.Clamp(Fade, 0f, 1f);
        float shadowR = ColorMath.Clamp(ShadowR, -1f, 1f);
        float shadowG = ColorMath.Clamp(ShadowG, -1f, 1f);
        float shadowB = ColorMath.Clamp(ShadowB, -1f, 1f);
        float highlightR = ColorMath.Clamp(HighlightR, -1f, 1f);
        float highlightG = ColorMath.Clamp(HighlightG, -1f, 1f);
        float highlightB = ColorMath.Clamp(HighlightB, -1f, 1f);

        // 白平衡（亮度保持近似）
        float wbR = 1f + 0.18f * temperature + 0.04f * tint;
        float wbG = 1f - 0.06f * tint;
        float wbB = 1f - 0.18f * temperature + 0.04f * tint;
        r = ColorMath.Clamp01(r * wbR);
        g = ColorMath.Clamp01(g * wbG);
        b = ColorMath.Clamp01(b * wbB);

        // 对比度围绕 0.5
        float contrastFactor = contrast >= 0f ? 1f + contrast : 1f + contrast * 0.8f;
        r = ColorMath.Clamp01((r - 0.5f) * contrastFactor + 0.5f);
        g = ColorMath.Clamp01((g - 0.5f) * contrastFactor + 0.5f);
        b = ColorMath.Clamp01((b - 0.5f) * contrastFactor + 0.5f);

        // 饱和度（Rec.709 亮度）
        if (saturation != 0f)
        {
            float luma = ColorMath.Luma(r, g, b);
            float factor = Math.Clamp(1f + saturation, 0f, 2.5f);
            r = ColorMath.Clamp01(luma + (r - luma) * factor);
            g = ColorMath.Clamp01(luma + (g - luma) * factor);
            b = ColorMath.Clamp01(luma + (b - luma) * factor);
        }

        // 褪色：黑位抬升 + 白位轻微回收
        if (fade > 0f)
        {
            float lift = fade * 0.10f;
            r = ColorMath.Clamp01(lift + r * (1f - lift * 0.35f));
            g = ColorMath.Clamp01(lift + g * (1f - lift * 0.35f));
            b = ColorMath.Clamp01(lift + b * (1f - lift * 0.35f));
        }

        // 分离色调：阴影/高光染色（按亮度平滑加权）
        float luma2 = ColorMath.Luma(r, g, b);
        float shadow = ColorMath.SmoothStep(0f, 1f, 1f - luma2);
        float highlight = ColorMath.SmoothStep(0f, 1f, luma2);
        r = ColorMath.Clamp01(r + shadowR * shadow + highlightR * highlight);
        g = ColorMath.Clamp01(g + shadowG * shadow + highlightG * highlight);
        b = ColorMath.Clamp01(b + shadowB * shadow + highlightB * highlight);
        return (r, g, b);
    }
}

/// <summary>
/// 一个风格预设：调色 + 曲线 + LUT + 强度。
/// 内置 30+ 款，可由 JSON 追加/覆盖；名称均为原创意向风格，不复刻第三方付费预设名称。
/// </summary>
public sealed class StylePreset
{
    public const int MaxIdLength = 64;
    public const int MaxNameLength = 120;
    public const int MaxCategoryLength = 64;
    public const int MaxDescriptionLength = 1000;

    private readonly Lazy<Lut3D?> _lut;

    public StylePreset(
        string id,
        string name,
        string category,
        string description,
        int popularity,
        string scoreProfile,
        ColorAdjustments adjustments,
        CurveSet? curves = null,
        string? lutPresetName = null,
        StyleLutRecipe? lutRecipe = null,
        float strength = 0.85f)
    {
        Id = id?.Trim() ?? string.Empty;
        Name = name?.Trim() ?? string.Empty;
        Category = category?.Trim() ?? string.Empty;
        Description = description?.Trim() ?? string.Empty;
        Popularity = Math.Clamp(popularity, 0, 100);
        ScoreProfile = string.IsNullOrWhiteSpace(scoreProfile) ? "generic" : scoreProfile.Trim().ToLowerInvariant();
        Adjustments = (adjustments ?? ColorAdjustments.Neutral).Sanitized();
        Curves = curves ?? CurveSet.Identity;
        LutPresetName = string.IsNullOrWhiteSpace(lutPresetName) ? null : lutPresetName.Trim();
        LutRecipe = lutRecipe;
        Strength = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0.85f;
        Validate();
        _lut = new Lazy<Lut3D?>(BuildLutCore, isThreadSafe: true);
    }

    public string Id { get; }

    public string Name { get; }

    public string Category { get; }

    public string Description { get; }

    public int Popularity { get; }

    /// <summary>启发式评分画像（natural/portrait/landscape/film/night/...）。</summary>
    public string ScoreProfile { get; }

    public ColorAdjustments Adjustments { get; }

    public CurveSet Curves { get; }

    /// <summary>可选：引用内置 LutPresets 名称（film/teal-orange/...）。</summary>
    public string? LutPresetName { get; }

    public StyleLutRecipe? LutRecipe { get; }

    /// <summary>风格整体强度 0..1；节点级 strength 会在引擎层再混合一次。</summary>
    public float Strength { get; }

    /// <summary>延迟构建的 LUT；恒等/缺失时返回 null。</summary>
    public Lut3D? GetLut() => _lut.Value;

    public void Validate()
    {
        ValidateId(Id);
        if (Name.Length == 0 || Name.Length > MaxNameLength)
        {
            throw new ArgumentException($"风格“{Id}”的名称长度必须为 1..{MaxNameLength}。");
        }

        if (Category.Length == 0 || Category.Length > MaxCategoryLength)
        {
            throw new ArgumentException($"风格“{Id}”的分类长度必须为 1..{MaxCategoryLength}。");
        }

        if (Description.Length > MaxDescriptionLength)
        {
            throw new ArgumentException($"风格“{Id}”的描述过长（上限 {MaxDescriptionLength}）。");
        }

        if (LutPresetName is not null && !LutPresets.TryCreate(LutPresetName, out _))
        {
            throw new ArgumentException(
                $"风格“{Id}”引用了未知内置 LUT“{LutPresetName}”。可用：{string.Join('、', LutPresets.Names)}。");
        }
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("风格 id 不能为空。");
        }

        if (id.Length > MaxIdLength)
        {
            throw new ArgumentException($"风格 id 过长（{id.Length}，上限 {MaxIdLength}）。");
        }

        foreach (char c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                throw new ArgumentException($"风格 id 含非法字符“{c}”：{id}");
            }
        }
    }

    private Lut3D? BuildLutCore()
    {
        if (LutPresetName is not null && LutPresets.TryCreate(LutPresetName, out Lut3D? preset))
        {
            return preset;
        }

        return LutRecipe?.BuildLut();
    }
}

/// <summary>自动调色配方：可直接交给节点/UI 应用。</summary>
public sealed record GradeRecipe(
    string StyleId,
    string Name,
    ColorAdjustments Adjustments,
    CurveSet Curves,
    Lut3D? Lut,
    float Strength);

/// <summary>
/// 风格库：内置 30+ 款原创风格，支持 JSON 扩展（同 id 覆盖）。
///
/// JSON 结构（version + styles 数组，或直接 styles 数组）：
/// <code>
/// {
///   "version": 1,
///   "styles": [{
///     "id": "my-style", "name": "自定义", "category": "热门",
///     "description": "说明", "popularity": 50, "strength": 0.8,
///     "scoreProfile": "natural",
///     "adjustments": { "exposure": 0.1, "contrast": 0.05 },
///     "curves": { "luma": [[0,0],[0.5,0.55],[1,1]] },
///     "lutPreset": "film",
///     "lutRecipe": { "contrast": 0.05, "saturation": 0.1, "temperature": 0.1 }
///   }]
/// }
/// </code>
/// </summary>
public sealed class StyleLibrary
{
    public const int MaxJsonBytes = 2 * 1024 * 1024;
    public const int MaxStyles = 500;
    public const int MinimumBuiltInStyles = 30;

    private static readonly Lazy<StyleLibrary> DefaultLazy = new(BuildBuiltIns, isThreadSafe: true);

    private readonly IReadOnlyDictionary<string, StylePreset> _byId;

    public StyleLibrary(IEnumerable<StylePreset> styles)
    {
        ArgumentNullException.ThrowIfNull(styles);
        var list = new List<StylePreset>();
        var byId = new Dictionary<string, StylePreset>(StringComparer.OrdinalIgnoreCase);
        foreach (StylePreset style in styles)
        {
            ArgumentNullException.ThrowIfNull(style);
            style.Validate();
            if (!byId.TryAdd(style.Id, style))
            {
                throw new ArgumentException($"风格 id 重复：{style.Id}");
            }

            list.Add(style);
            if (list.Count > MaxStyles)
            {
                throw new ArgumentException($"风格数量过多（上限 {MaxStyles}）。");
            }
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("风格库至少需要一个风格。");
        }

        Styles = list;
        _byId = byId;
    }

    /// <summary>内置风格库。</summary>
    public static StyleLibrary Default => DefaultLazy.Value;

    public IReadOnlyList<StylePreset> Styles { get; }

    public StylePreset? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _byId.TryGetValue(id.Trim(), out StylePreset? style) ? style : null;
    }

    public IReadOnlyList<StylePreset> ByCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return [];
        }

        return Styles
            .Where(s => string.Equals(s.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public IReadOnlyList<StylePreset> TopByPopularity(int count)
    {
        if (count <= 0)
        {
            return [];
        }

        return Styles.OrderByDescending(static s => s.Popularity).Take(count).ToArray();
    }

    /// <summary>解析 JSON 并合并到当前库（同 id 覆盖，新 id 追加），返回新库。</summary>
    public StyleLibrary WithJson(string json)
    {
        IReadOnlyList<StylePreset> parsed = ParseJson(json);
        var merged = new List<StylePreset>(Styles);
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < merged.Count; i++)
        {
            positions[merged[i].Id] = i;
        }

        foreach (StylePreset style in parsed)
        {
            if (positions.TryGetValue(style.Id, out int position))
            {
                merged[position] = style;
            }
            else
            {
                positions[style.Id] = merged.Count;
                merged.Add(style);
            }
        }

        return new StyleLibrary(merged);
    }

    /// <summary>解析 JSON 风格数组（不修改默认库）。</summary>
    public static IReadOnlyList<StylePreset> ParseJson(string json)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }

        if (json.Length > MaxJsonBytes)
        {
            throw new ArgumentException($"风格 JSON 过大（{json.Length:N0} 字符，上限 {MaxJsonBytes:N0}）。");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"风格 JSON 解析失败：{ex.Message}", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            JsonElement stylesElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                stylesElement = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetProperty(root, "styles", out stylesElement) ||
                    stylesElement.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException("风格 JSON 必须包含 styles 数组。");
                }
            }
            else
            {
                throw new ArgumentException("风格 JSON 根节点必须是对象或数组。");
            }

            int count = stylesElement.GetArrayLength();
            if (count == 0)
            {
                throw new ArgumentException("styles 数组不能为空。");
            }

            if (count > MaxStyles)
            {
                throw new ArgumentException($"风格数量过多（{count}，上限 {MaxStyles}）。");
            }

            var styles = new List<StylePreset>(count);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            foreach (JsonElement item in stylesElement.EnumerateArray())
            {
                index++;
                try
                {
                    StylePreset style = ParseStyle(item);
                    if (!ids.Add(style.Id))
                    {
                        throw new ArgumentException($"风格 id 重复：{style.Id}");
                    }

                    styles.Add(style);
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
                {
                    throw new ArgumentException($"第 {index} 个风格无效：{ex.Message}", ex);
                }
            }

            return styles;
        }
    }

    private static StylePreset ParseStyle(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("风格必须是 JSON 对象。");
        }

        string id = ReadRequiredString(item, "id", 64);
        string name = ReadRequiredString(item, "name", 120);
        string category = ReadRequiredString(item, "category", 64);
        string description = ReadOptionalString(item, "description", 1000) ?? string.Empty;
        int popularity = GetInt(item, "popularity", 50, 0, 100);
        float strength = GetFloat(item, "strength", 0.85f, 0f, 1f);
        string profile = ReadOptionalString(item, "scoreProfile", 32) ?? "generic";

        ColorAdjustments adjustments = ParseAdjustments(item);
        CurveSet curves = ParseCurves(item);
        string? lutPreset = ReadOptionalString(item, "lutPreset", 64);
        StyleLutRecipe? lutRecipe = ParseLutRecipe(item);

        return new StylePreset(
            id, name, category, description, popularity, profile,
            adjustments, curves, lutPreset, lutRecipe, strength);
    }

    private static ColorAdjustments ParseAdjustments(JsonElement item)
    {
        if (!TryGetProperty(item, "adjustments", out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return ColorAdjustments.Neutral;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("adjustments 必须是对象。");
        }

        return new ColorAdjustments
        {
            Exposure = GetFloat(element, "exposure", 0f, -5f, 5f),
            Contrast = GetFloat(element, "contrast", 0f, -1f, 1f),
            Highlights = GetFloat(element, "highlights", 0f, -1f, 1f),
            Shadows = GetFloat(element, "shadows", 0f, -1f, 1f),
            Temperature = GetFloat(element, "temperature", 0f, -1f, 1f),
            Tint = GetFloat(element, "tint", 0f, -1f, 1f),
            Saturation = GetFloat(element, "saturation", 0f, -1f, 1f),
            Vibrance = GetFloat(element, "vibrance", 0f, -1f, 1f),
            Clarity = GetFloat(element, "clarity", 0f, -1f, 1f),
            Vignette = GetFloat(element, "vignette", 0f, -1f, 1f),
            Grain = GetFloat(element, "grain", 0f, 0f, 1f),
            Pivot = GetFloat(element, "pivot", 0.5f, 0.05f, 0.95f)
        };
    }

    private static CurveSet ParseCurves(JsonElement item)
    {
        if (!TryGetProperty(item, "curves", out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return CurveSet.Identity;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("curves 必须是对象。");
        }

        return new CurveSet
        {
            Luma = ParseCurve(element, "luma"),
            Red = ParseCurve(element, "red"),
            Green = ParseCurve(element, "green"),
            Blue = ParseCurve(element, "blue")
        };
    }

    private static Curve? ParseCurve(JsonElement parent, string name)
    {
        if (!TryGetProperty(parent, name, out JsonElement points) ||
            points.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (points.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"曲线 {name} 必须是 [[x,y], ...] 数组。");
        }

        var list = new List<CurvePoint>();
        foreach (JsonElement point in points.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
            {
                throw new ArgumentException($"曲线 {name} 的控制点必须为 [x,y]。");
            }

            list.Add(new CurvePoint(point[0].GetSingle(), point[1].GetSingle()));
        }

        return Curve.Create(list);
    }

    private static StyleLutRecipe? ParseLutRecipe(JsonElement item)
    {
        if (!TryGetProperty(item, "lutRecipe", out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("lutRecipe 必须是对象。");
        }

        return new StyleLutRecipe
        {
            Contrast = GetFloat(element, "contrast", 0f, -1f, 1f),
            Saturation = GetFloat(element, "saturation", 0f, -1f, 1f),
            Temperature = GetFloat(element, "temperature", 0f, -1f, 1f),
            Tint = GetFloat(element, "tint", 0f, -1f, 1f),
            Fade = GetFloat(element, "fade", 0f, 0f, 1f),
            ShadowR = GetFloat(element, "shadowR", 0f, -1f, 1f),
            ShadowG = GetFloat(element, "shadowG", 0f, -1f, 1f),
            ShadowB = GetFloat(element, "shadowB", 0f, -1f, 1f),
            HighlightR = GetFloat(element, "highlightR", 0f, -1f, 1f),
            HighlightG = GetFloat(element, "highlightG", 0f, -1f, 1f),
            HighlightB = GetFloat(element, "highlightB", 0f, -1f, 1f)
        };
    }

    private static string ReadRequiredString(JsonElement item, string name, int maxLength)
    {
        string? value = ReadOptionalString(item, name, maxLength);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"缺少字段 {name}（或为空）。");
        }

        return value;
    }

    private static string? ReadOptionalString(JsonElement item, string name, int maxLength)
    {
        if (!TryGetProperty(item, name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"字段 {name} 必须是字符串。");
        }

        string value = element.GetString()?.Trim() ?? string.Empty;
        if (value.Length > maxLength)
        {
            throw new ArgumentException($"字段 {name} 过长（上限 {maxLength}）。");
        }

        return value;
    }

    private static int GetInt(JsonElement item, string name, int fallback, int min, int max)
    {
        if (!TryGetProperty(item, name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
        {
            throw new ArgumentException($"字段 {name} 必须是整数。");
        }

        return Math.Clamp(value, min, max);
    }

    private static float GetFloat(JsonElement item, string name, float fallback, float min, float max)
    {
        if (!TryGetProperty(item, name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (element.ValueKind != JsonValueKind.Number ||
            !element.TryGetSingle(out float value) ||
            !float.IsFinite(value))
        {
            throw new ArgumentException($"字段 {name} 必须是有限数字。");
        }

        return Math.Clamp(value, min, max);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static StyleLibrary BuildBuiltIns()
    {
        // 37 款原创风格，覆盖热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流/文档
        StylePreset[] styles =
        [
            S("natural", "自然通透", "热门", "轻微提亮阴影并压回高光，保留自然色彩", 96, "natural",
                A(exposure: 0.04f, contrast: 0.05f, highlights: -0.08f, shadows: 0.12f, saturation: 0.03f, vibrance: 0.10f, clarity: 0.05f),
                L(contrast: 0.04f, saturation: 0.03f), C(0.06f)),
            S("warm", "暖调", "热门", "整体提升色温，营造温暖氛围", 90, "warm",
                A(highlights: -0.03f, shadows: 0.05f, temperature: 0.18f, tint: 0.02f, saturation: 0.04f, vibrance: 0.08f),
                L(temperature: 0.12f, saturation: 0.03f)),
            S("cool", "冷调", "热门", "整体降低色温，呈现清冷观感", 86, "cool",
                A(highlights: -0.03f, temperature: -0.18f, tint: -0.02f, saturation: 0.02f, vibrance: 0.06f),
                L(temperature: -0.12f, saturation: 0.02f)),
            S("airy", "清透日系", "热门", "提亮暗部与中间调，低对比的日系空气感", 84, "airy",
                A(exposure: 0.12f, contrast: -0.06f, highlights: -0.12f, shadows: 0.18f, saturation: -0.02f, vibrance: 0.10f),
                L(contrast: -0.04f, fade: 0.04f, temperature: -0.02f), FadeCurve(0.03f)),
            S("creamy", "奶油柔光", "热门", "低清晰度与柔和高光，适合室内人像", 80, "portrait",
                A(exposure: 0.08f, contrast: -0.10f, highlights: -0.10f, shadows: 0.15f, temperature: 0.08f, saturation: -0.04f, vibrance: 0.06f, clarity: -0.12f),
                L(saturation: -0.05f, fade: 0.05f, temperature: 0.05f)),

            S("portrait", "人像柔和", "人像", "降低对比与清晰度，让肤色更干净柔和", 93, "portrait",
                A(exposure: 0.08f, contrast: -0.08f, highlights: -0.12f, shadows: 0.15f, temperature: 0.06f, tint: 0.02f, saturation: -0.05f, vibrance: 0.08f, clarity: -0.20f),
                L(saturation: -0.04f, temperature: 0.04f)),
            S("peach", "蜜桃肤色", "人像", "暖粉肤色与柔和反差，适合肤色偏白的画面", 82, "portrait",
                A(exposure: 0.06f, contrast: -0.04f, highlights: -0.08f, shadows: 0.12f, temperature: 0.12f, tint: 0.08f, saturation: 0.02f, vibrance: 0.10f, clarity: -0.16f),
                L(temperature: 0.10f, tint: 0.05f, saturation: 0.03f)),
            S("pale", "冷白写真", "人像", "降低饱和与色温，营造干净冷白写真感", 74, "portrait",
                A(exposure: 0.10f, contrast: -0.10f, highlights: -0.10f, shadows: 0.14f, temperature: -0.08f, tint: 0.02f, saturation: -0.12f, vibrance: 0.04f, clarity: -0.14f),
                L(temperature: -0.08f, saturation: -0.06f, fade: 0.03f)),
            S("sunlit", "暖阳人像", "人像", "暖色高光与柔和阴影，适合逆光人像", 76, "portrait",
                A(exposure: 0.08f, contrast: 0.02f, highlights: -0.14f, shadows: 0.10f, temperature: 0.15f, saturation: 0.04f, vibrance: 0.10f, clarity: -0.08f),
                L(temperature: 0.10f, highlightR: 0.02f)),

            S("landscape", "风光鲜艳", "风光", "增强层次与色彩，突出风光细节", 92, "landscape",
                A(contrast: 0.12f, highlights: -0.10f, shadows: 0.10f, saturation: 0.12f, vibrance: 0.22f, clarity: 0.16f, vignette: 0.05f),
                L(contrast: 0.08f, saturation: 0.10f)),
            S("verdant", "青山碧水", "风光", "强化绿色与蓝色，适合山林湖泊", 78, "landscape",
                A(exposure: 0.03f, contrast: 0.10f, highlights: -0.08f, shadows: 0.08f, temperature: -0.04f, saturation: 0.10f, vibrance: 0.20f, clarity: 0.12f),
                L(saturation: 0.08f, shadowG: 0.015f, highlightG: 0.01f)),
            S("sunset", "日落山峦", "风光", "暖橙高光与洋红阴影，强化日落氛围", 81, "landscape",
                A(exposure: 0.02f, contrast: 0.10f, highlights: -0.08f, shadows: 0.06f, temperature: 0.16f, tint: 0.04f, saturation: 0.10f, vibrance: 0.16f, vignette: 0.08f),
                L(temperature: 0.14f, highlightR: 0.02f, shadowB: 0.01f)),
            S("snow", "雪景清冷", "风光", "压回高光并略降色温，保留雪面细节", 70, "landscape",
                A(exposure: 0.06f, contrast: 0.04f, highlights: -0.16f, shadows: 0.12f, temperature: -0.10f, saturation: -0.04f, vibrance: 0.08f, clarity: 0.06f),
                L(temperature: -0.10f, contrast: 0.03f)),
            S("forest", "森林秘境", "风光", "深绿阴影与低饱和高光，营造幽深森林", 68, "landscape",
                A(exposure: 0.02f, contrast: 0.08f, highlights: -0.08f, shadows: 0.10f, temperature: -0.06f, tint: -0.02f, saturation: 0.06f, vibrance: 0.16f, clarity: 0.10f, vignette: 0.08f),
                L(saturation: 0.05f, temperature: -0.04f, shadowG: 0.012f)),

            S("film", "胶片质感", "胶片", "降低饱和度并加入轻微颗粒，模拟胶片观感", 91, "film",
                A(contrast: 0.04f, highlights: -0.05f, shadows: 0.08f, temperature: 0.07f, saturation: -0.08f, vibrance: 0.02f, grain: 0.10f),
                L(contrast: 0.03f, saturation: -0.05f, temperature: 0.04f, fade: 0.03f)),
            S("amber-film", "暖金胶片", "胶片", "暖金高光与轻微褪色，适合日常街拍", 77, "film",
                A(contrast: 0.02f, highlights: -0.06f, shadows: 0.10f, temperature: 0.14f, tint: 0.04f, saturation: -0.04f, vibrance: 0.06f, grain: 0.08f),
                L(temperature: 0.12f, saturation: -0.02f, fade: 0.04f)),
            S("fade", "褪色记忆", "胶片", "低对比与褪色黑位，复古纪实质感", 72, "film",
                A(exposure: 0.04f, contrast: -0.12f, highlights: -0.04f, shadows: 0.16f, temperature: 0.05f, saturation: -0.16f, vibrance: -0.04f, grain: 0.10f),
                L(contrast: -0.08f, saturation: -0.10f, fade: 0.10f), FadeCurve(0.05f)),
            S("mono-film", "黑白胶片", "胶片", "黑白胶片曲线与颗粒，突出明暗层次", 73, "mono",
                A(contrast: 0.06f, highlights: -0.06f, shadows: 0.10f, saturation: -1f, grain: 0.12f),
                L(saturation: -1f, contrast: 0.04f, fade: 0.03f)),
            S("matte", "哑光胶片", "胶片", "哑光低反差与轻微暖调，适合静物", 66, "film",
                A(contrast: -0.08f, highlights: -0.10f, shadows: 0.14f, temperature: 0.03f, saturation: -0.06f, vibrance: 0.04f, grain: 0.06f),
                L(contrast: -0.05f, fade: 0.06f)),

            S("night", "夜景增强", "夜景", "提亮暗部、压制高光溢出并减少过度锐化", 88, "night",
                A(exposure: 0.55f, contrast: 0.06f, highlights: -0.22f, shadows: 0.30f, temperature: -0.05f, saturation: 0.04f, vibrance: 0.10f, clarity: -0.10f),
                L(contrast: 0.04f, shadowB: 0.012f, temperature: -0.03f)),
            S("neon", "霓虹夜色", "夜景", "冷青与洋红分离，呈现城市霓虹", 79, "cyber",
                A(exposure: 0.12f, contrast: 0.14f, highlights: -0.10f, shadows: 0.16f, temperature: -0.10f, tint: 0.12f, saturation: 0.14f, vibrance: 0.18f, vignette: 0.12f),
                L(temperature: -0.08f, tint: 0.08f, saturation: 0.10f)),
            S("blue-hour", "蓝调时刻", "夜景", "深蓝阴影与柔和高光，适合日落后天空", 71, "night",
                A(exposure: 0.18f, contrast: 0.08f, highlights: -0.16f, shadows: 0.14f, temperature: -0.16f, tint: -0.02f, saturation: 0.02f, vibrance: 0.08f, clarity: -0.04f),
                L(temperature: -0.14f, saturation: 0.02f, shadowB: 0.02f)),

            S("food", "美食暖调", "美食", "加强暖调与色彩，让食物更有食欲", 85, "food",
                A(exposure: 0.05f, contrast: 0.08f, highlights: -0.06f, shadows: 0.08f, temperature: 0.15f, tint: 0.04f, saturation: 0.12f, vibrance: 0.18f, clarity: 0.08f),
                L(temperature: 0.12f, tint: 0.03f, saturation: 0.08f)),
            S("coffee", "咖啡棕调", "美食", "低饱和棕调与暖色阴影，适合咖啡馆场景", 67, "food",
                A(exposure: 0.03f, contrast: 0.06f, highlights: -0.05f, shadows: 0.10f, temperature: 0.12f, tint: 0.06f, saturation: -0.06f, vibrance: 0.08f, vignette: 0.06f),
                L(temperature: 0.10f, tint: 0.04f, saturation: -0.04f, fade: 0.02f)),
            S("fresh-fruit", "鲜果亮彩", "美食", "高饱和与明亮中间调，突出水果色彩", 69, "food",
                A(exposure: 0.06f, contrast: 0.06f, highlights: -0.08f, shadows: 0.10f, saturation: 0.16f, vibrance: 0.22f, clarity: 0.06f),
                L(saturation: 0.12f, contrast: 0.03f)),

            S("mono", "黑白", "黑白", "转为黑白，突出明暗与结构", 83, "mono",
                A(contrast: 0.15f, highlights: -0.05f, shadows: 0.05f, saturation: -1f, clarity: 0.08f, grain: 0.04f),
                L(saturation: -1f, contrast: 0.08f)),
            S("mono-high", "高反差黑白", "黑白", "高对比黑白，强化线条与几何", 61, "mono",
                A(contrast: 0.30f, highlights: -0.12f, shadows: 0.02f, saturation: -1f, clarity: 0.16f, grain: 0.05f),
                L(saturation: -1f, contrast: 0.18f)),
            S("silver", "银盐灰", "黑白", "低反差银盐灰调，适合纪实与建筑", 58, "mono",
                A(contrast: 0.05f, highlights: -0.10f, shadows: 0.14f, saturation: -1f, clarity: 0.02f, grain: 0.10f),
                L(saturation: -1f, contrast: -0.02f, fade: 0.05f)),

            S("cinema", "电影青橙", "电影", "青橙分离并压暗四角，增强电影感", 94, "cinema",
                A(contrast: 0.18f, highlights: -0.08f, shadows: 0.05f, temperature: 0.05f, saturation: -0.08f, vibrance: 0.05f, vignette: 0.12f, grain: 0.05f),
                L(contrast: 0.10f, saturation: -0.05f, shadowR: -0.01f, shadowG: 0.012f, shadowB: 0.02f, highlightR: 0.02f, highlightB: -0.01f)),
            S("cold-blue", "冷峻蓝调", "电影", "冷蓝阴影与低饱和高光，适合悬疑题材", 75, "cinema",
                A(contrast: 0.14f, highlights: -0.12f, shadows: 0.04f, temperature: -0.16f, tint: -0.02f, saturation: -0.06f, vignette: 0.10f, grain: 0.03f),
                L(temperature: -0.14f, saturation: -0.04f, shadowB: 0.02f)),
            S("widescreen", "宽银幕暖褐", "电影", "暖褐中间调与柔和暗角，模拟宽银幕", 70, "cinema",
                A(contrast: 0.12f, highlights: -0.10f, shadows: 0.08f, temperature: 0.10f, tint: 0.02f, saturation: -0.10f, vibrance: 0.04f, vignette: 0.14f, grain: 0.04f),
                L(temperature: 0.08f, saturation: -0.06f, shadowR: 0.01f, highlightR: 0.015f)),
            S("noir", "暗夜黑金", "电影", "暗调高反差与金色高光，呈现黑色电影", 64, "cinema",
                A(contrast: 0.24f, highlights: -0.14f, shadows: 0.02f, temperature: 0.02f, saturation: -0.24f, vignette: 0.16f, grain: 0.08f),
                L(contrast: 0.14f, saturation: -0.18f)),

            S("cyber", "赛博霓虹", "潮流", "青紫分离与高饱和，呈现赛博霓虹", 87, "cyber",
                A(exposure: 0.02f, contrast: 0.10f, highlights: -0.05f, shadows: 0.08f, temperature: -0.12f, tint: 0.15f, saturation: 0.12f, vibrance: 0.18f, vignette: 0.10f),
                L(temperature: -0.10f, tint: 0.12f, saturation: 0.10f)),
            S("dream", "粉紫梦境", "潮流", "粉紫高光与柔焦暗部，适合人像与夜景", 73, "cyber",
                A(exposure: 0.06f, contrast: -0.04f, highlights: -0.12f, shadows: 0.16f, temperature: -0.06f, tint: 0.16f, saturation: 0.04f, vibrance: 0.14f, clarity: -0.12f, vignette: 0.06f),
                L(tint: 0.10f, temperature: -0.04f, saturation: 0.06f, fade: 0.03f)),
            S("acid", "酸性绿", "潮流", "高饱和黄绿与冷阴影，强视觉冲击", 55, "cyber",
                A(exposure: 0.04f, contrast: 0.12f, highlights: -0.06f, shadows: 0.10f, temperature: -0.04f, tint: -0.10f, saturation: 0.20f, vibrance: 0.20f, vignette: 0.06f),
                L(saturation: 0.16f, tint: -0.06f, contrast: 0.04f)),
            S("sea-salt", "海盐蓝", "潮流", "清爽蓝青与低饱和肤色，适合海边", 62, "cool",
                A(exposure: 0.05f, contrast: 0.02f, highlights: -0.10f, shadows: 0.12f, temperature: -0.12f, tint: 0.02f, saturation: -0.06f, vibrance: 0.10f, clarity: 0.04f),
                L(temperature: -0.10f, saturation: -0.02f, shadowB: 0.015f)),

            S("document", "文档清晰", "文档", "提高对比与清晰度并去除色偏，便于阅读", 60, "document",
                A(contrast: 0.25f, highlights: -0.20f, shadows: 0.20f, saturation: -0.25f, vibrance: -0.10f, clarity: 0.30f),
                L(contrast: 0.12f, saturation: -0.20f))
        ];

        return new StyleLibrary(styles);
    }

    private static StylePreset S(
        string id,
        string name,
        string category,
        string description,
        int popularity,
        string profile,
        ColorAdjustments adjustments,
        StyleLutRecipe? lut,
        CurveSet? curves = null)
    {
        return new StylePreset(
            id, name, category, description, popularity, profile,
            adjustments, curves, lutPresetName: null, lutRecipe: lut, strength: 0.85f);
    }

    private static ColorAdjustments A(
        float exposure = 0f,
        float contrast = 0f,
        float highlights = 0f,
        float shadows = 0f,
        float temperature = 0f,
        float tint = 0f,
        float saturation = 0f,
        float vibrance = 0f,
        float clarity = 0f,
        float vignette = 0f,
        float grain = 0f,
        float pivot = 0.5f)
    {
        return new ColorAdjustments
        {
            Exposure = exposure,
            Contrast = contrast,
            Highlights = highlights,
            Shadows = shadows,
            Temperature = temperature,
            Tint = tint,
            Saturation = saturation,
            Vibrance = vibrance,
            Clarity = clarity,
            Vignette = vignette,
            Grain = grain,
            Pivot = pivot
        };
    }

    private static StyleLutRecipe L(
        float contrast = 0f,
        float saturation = 0f,
        float temperature = 0f,
        float tint = 0f,
        float fade = 0f,
        float shadowR = 0f,
        float shadowG = 0f,
        float shadowB = 0f,
        float highlightR = 0f,
        float highlightG = 0f,
        float highlightB = 0f)
    {
        return new StyleLutRecipe
        {
            Contrast = contrast,
            Saturation = saturation,
            Temperature = temperature,
            Tint = tint,
            Fade = fade,
            ShadowR = shadowR,
            ShadowG = shadowG,
            ShadowB = shadowB,
            HighlightR = highlightR,
            HighlightG = highlightG,
            HighlightB = highlightB
        };
    }

    private static CurveSet C(float sCurveStrength)
    {
        if (sCurveStrength <= 0f)
        {
            return CurveSet.Identity;
        }

        float low = 0.25f - sCurveStrength * 0.25f;
        float high = 0.75f + sCurveStrength * 0.25f;
        return new CurveSet
        {
            Luma = Curve.FromPairs((0f, 0f), (0.25f, low), (0.75f, high), (1f, 1f))
        };
    }

    private static CurveSet FadeCurve(float lift)
    {
        return new CurveSet
        {
            Luma = Curve.FromPairs((0f, lift), (0.5f, 0.5f), (1f, 1f - lift * 0.3f))
        };
    }
}
