using System.Globalization;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Lut;
using LumaCraft.Core.Workflow;

namespace LumaCraft.Studio.Workflow;

/// <summary>参数编辑器类型。</summary>
public enum ParameterKind
{
    Text,
    Integer,
    Decimal,
    Boolean,
    Choice
}

/// <summary>一个可编辑参数的描述（标签、类型、范围、默认值）。</summary>
public sealed class ParameterDescriptor
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public ParameterKind Kind { get; init; } = ParameterKind.Text;
    public string DefaultText { get; init; } = string.Empty;
    public bool Optional { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = double.MaxValue;
    public IReadOnlyList<string> Options { get; init; } = [];
    public bool AllowCustom { get; init; } = true;
    public string Hint { get; init; } = string.Empty;
}

/// <summary>节点类型元数据（显示名、图标、强调色、分类、参数表）。</summary>
public sealed class NodeTypeDescriptor
{
    public required string Type { get; init; }
    public required string DisplayName { get; init; }
    public required string Glyph { get; init; }
    public required string AccentColor { get; init; }
    public required string Description { get; init; }

    /// <summary>节点面板分组（输入 / 图像处理 / 调色 / 局部 / AI 增强 / 输出）。</summary>
    public string Category { get; init; } = "其它";

    public IReadOnlyList<ParameterDescriptor> Parameters { get; init; } = [];
}

/// <summary>
/// 节点类型目录：与 LumaCraft.Core 的实际节点参数严格对齐。
/// 这里只描述“可以编辑什么”，真正执行前由 Core 的 WorkflowGraph/节点再次校验，
/// 避免 UI 与引擎两套规则产生分歧。
/// </summary>
public static class NodeTypeSchema
{
    private static readonly object Sync = new();
    private static IReadOnlyList<string> _modelOptions =
        ["realesrgan-x4plus-fp16", "realesrgan-x4plus-int8"];
    private static IReadOnlyList<NodeTypeDescriptor>? _cache;

    /// <summary>启动时用模型目录中的 id 配置下拉选项（保持 Core 模型目录为唯一事实来源）。</summary>
    public static void Configure(IEnumerable<string>? modelIds)
    {
        lock (Sync)
        {
            var ids = modelIds?
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (ids is { Length: > 0 })
            {
                _modelOptions = ids;
                _cache = null;
            }
        }
    }

    /// <summary>模型下拉选项（供 UI 提示）。</summary>
    public static IReadOnlyList<string> ModelOptions
    {
        get
        {
            lock (Sync)
            {
                return _modelOptions;
            }
        }
    }

    public static IReadOnlyList<NodeTypeDescriptor> All
    {
        get
        {
            lock (Sync)
            {
                _cache ??= Build();
                return _cache;
            }
        }
    }

    public static NodeTypeDescriptor? Find(string type)
    {
        foreach (NodeTypeDescriptor descriptor in All)
        {
            if (string.Equals(descriptor.Type, type, StringComparison.OrdinalIgnoreCase))
            {
                return descriptor;
            }
        }

        return null;
    }

    private static IReadOnlyList<NodeTypeDescriptor> Build()
    {
        IReadOnlyList<string> models = ModelOptionsFor("upscale", "model");
        string defaultModel = models.FirstOrDefault(static id =>
            string.Equals(id, "heart-4x-otf-gan-fp32", StringComparison.OrdinalIgnoreCase))
            ?? (models.Count > 0 ? models[0] : "heart-4x-otf-gan-fp32");

        var descriptors = new List<NodeTypeDescriptor>
        {
            new NodeTypeDescriptor
            {
                Type = "load",
                DisplayName = "加载图像",
                Glyph = "",
                AccentColor = "#22D3EE",
                Category = "输入",
                Description = "从磁盘解码图片并应用 EXIF 方向；运行时会自动填入当前图片。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "path",
                        Label = "源文件路径",
                        Kind = ParameterKind.Text,
                        Optional = true,
                        Hint = "运行时自动填入当前选中图片，一般无需手改"
                    },
                    new ParameterDescriptor
                    {
                        Key = "maxPixels",
                        Label = "最大像素",
                        Kind = ParameterKind.Integer,
                        DefaultText = "60000000",
                        Optional = true,
                        Min = 1_000_000,
                        Max = 100_000_000,
                        Hint = "防止超大图耗尽内存"
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "resize",
                DisplayName = "缩放",
                Glyph = "",
                AccentColor = "#38BDF8",
                Category = "图像处理",
                Description = "按比例、宽度或高度缩放，三者择一。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "scale",
                        Label = "缩放倍数",
                        Kind = ParameterKind.Decimal,
                        DefaultText = "1.0",
                        Optional = true,
                        Min = 0.01,
                        Max = 16,
                        Hint = "与宽/高互斥"
                    },
                    new ParameterDescriptor
                    {
                        Key = "width",
                        Label = "目标宽度",
                        Kind = ParameterKind.Integer,
                        Optional = true,
                        Min = 1,
                        Max = 32768
                    },
                    new ParameterDescriptor
                    {
                        Key = "height",
                        Label = "目标高度",
                        Kind = ParameterKind.Integer,
                        Optional = true,
                        Min = 1,
                        Max = 32768
                    },
                    new ParameterDescriptor
                    {
                        Key = "maxPixels",
                        Label = "最大像素",
                        Kind = ParameterKind.Integer,
                        DefaultText = "60000000",
                        Optional = true,
                        Min = 1_000_000,
                        Max = 100_000_000
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                // 类型 id 保持 modelAi，兼容已保存的工作流；界面显示名按实际行为改为“AI 降采样”。
                Type = "modelAi",
                DisplayName = "AI 降采样",
                Glyph = "1K",
                AccentColor = "#F59E0B",
                Category = "AI 增强",
                Description = "按输入分辨率等比缩小；小于目标时跳过。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "resolution",
                        Label = "分辨率",
                        Kind = ParameterKind.Choice,
                        DefaultText = "1K",
                        Options = ["720p", "1K", "2K"],
                        AllowCustom = true
                    },
                    new ParameterDescriptor
                    {
                        Key = "lossless",
                        Label = "无损输出（PNG）",
                        Kind = ParameterKind.Boolean,
                        DefaultText = "true"
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "upscale",
                DisplayName = "超分放大",
                Glyph = "",
                AccentColor = "#8B5CF6",
                Category = "AI 增强",
                Description = "调用 ONNX 超分模型（CUDA 优先，失败自动回退 CPU）；默认 HEART 4x，可切 Real-ESRGAN。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "model",
                        Label = "模型",
                        Kind = ParameterKind.Choice,
                        DefaultText = defaultModel,
                        Options = models,
                        AllowCustom = false,
                        Hint = "缺失时运行前会自动下载"
                    },
                    new ParameterDescriptor
                    {
                        Key = "scale",
                        Label = "放大倍率",
                        Kind = ParameterKind.Integer,
                        DefaultText = "4",
                        Min = 1,
                        Max = 8,
                        Hint = "不得超过模型原生倍率"
                    },
                    new ParameterDescriptor
                    {
                        Key = "strength",
                        Label = "强度",
                        Kind = ParameterKind.Decimal,
                        DefaultText = "1.0",
                        Min = 0,
                        Max = 1,
                        Hint = "与高质量缩放的输入混合，0 = 不超分"
                    },
                    new ParameterDescriptor
                    {
                        Key = "tileSize",
                        Label = "分块尺寸",
                        Kind = ParameterKind.Integer,
                        DefaultText = "256",
                        Min = 32,
                        Max = 4096,
                        Hint = "显存不足时调小"
                    },
                    new ParameterDescriptor
                    {
                        Key = "tileOverlap",
                        Label = "分块重叠",
                        Kind = ParameterKind.Integer,
                        DefaultText = "16",
                        Min = 0,
                        Max = 1024,
                        Hint = "需小于分块尺寸的一半"
                    },
                    new ParameterDescriptor
                    {
                        Key = "preferCuda",
                        Label = "优先 CUDA",
                        Kind = ParameterKind.Boolean,
                        Hint = "关闭则强制 CPU"
                    },
                    new ParameterDescriptor
                    {
                        Key = "maxOutputPixels",
                        Label = "输出像素上限",
                        Kind = ParameterKind.Integer,
                        DefaultText = "64000000",
                        Optional = true,
                        Min = 1_000_000,
                        Max = 400_000_000
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "lut",
                DisplayName = "LUT 调色",
                Glyph = "",
                AccentColor = "#F472B6",
                Category = "调色",
                Description = "应用 3D LUT：内置预设或用户 .cube 文件，强度可混合。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "lut",
                        Label = "LUT",
                        Kind = ParameterKind.Choice,
                        DefaultText = "film",
                        Options = LutPresets.Names,
                        AllowCustom = true,
                        Hint = "内置预设名，或 .cube 文件名/绝对路径"
                    },
                    new ParameterDescriptor
                    {
                        Key = "strength",
                        Label = "强度",
                        Kind = ParameterKind.Decimal,
                        DefaultText = "1.0",
                        Min = 0,
                        Max = 1
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "curves",
                DisplayName = "曲线",
                Glyph = "",
                AccentColor = "#A78BFA",
                Category = "调色",
                Description = "Luma/R/G/B 单调曲线；格式 x,y;x,y（0..1），留空或恒等不改变画面。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "luma",
                        Label = "亮度曲线",
                        Kind = ParameterKind.Text,
                        DefaultText = string.Empty,
                        Optional = true,
                        Hint = "x,y;x,y（0..1，x 严格递增）"
                    },
                    new ParameterDescriptor
                    {
                        Key = "red",
                        Label = "红色曲线",
                        Kind = ParameterKind.Text,
                        DefaultText = string.Empty,
                        Optional = true,
                        Hint = "留空表示恒等"
                    },
                    new ParameterDescriptor
                    {
                        Key = "green",
                        Label = "绿色曲线",
                        Kind = ParameterKind.Text,
                        DefaultText = string.Empty,
                        Optional = true,
                        Hint = "留空表示恒等"
                    },
                    new ParameterDescriptor
                    {
                        Key = "blue",
                        Label = "蓝色曲线",
                        Kind = ParameterKind.Text,
                        DefaultText = string.Empty,
                        Optional = true,
                        Hint = "留空表示恒等"
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "hslCurves",
                DisplayName = "HSL 颜色曲线",
                Glyph = "◑",
                AccentColor = "#F472B6",
                Category = "调色",
                Description = "DaVinci 风格颜色曲线：色相→色相/饱和/亮度、亮度→饱和、饱和→亮度；格式 x,y;x,y（0..1）。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "hueVsHue",
                        Label = "色相 → 色相",
                        Kind = ParameterKind.Text,
                        DefaultText = HslCurves.HueNeutralText,
                        Optional = true,
                        Hint = "中性 y=x；按输入色相换色"
                    },
                    new ParameterDescriptor
                    {
                        Key = "hueVsSat",
                        Label = "色相 → 饱和度",
                        Kind = ParameterKind.Text,
                        DefaultText = HslCurves.FactorNeutralText,
                        Optional = true,
                        Hint = "中性 y=0.5；按输入色相调饱和度"
                    },
                    new ParameterDescriptor
                    {
                        Key = "hueVsLum",
                        Label = "色相 → 亮度",
                        Kind = ParameterKind.Text,
                        DefaultText = HslCurves.FactorNeutralText,
                        Optional = true,
                        Hint = "中性 y=0.5；按输入色相调亮度"
                    },
                    new ParameterDescriptor
                    {
                        Key = "lumVsSat",
                        Label = "亮度 → 饱和度",
                        Kind = ParameterKind.Text,
                        DefaultText = HslCurves.FactorNeutralText,
                        Optional = true,
                        Hint = "中性 y=0.5；按输入亮度调饱和度"
                    },
                    new ParameterDescriptor
                    {
                        Key = "satVsLum",
                        Label = "饱和度 → 亮度",
                        Kind = ParameterKind.Text,
                        DefaultText = HslCurves.FactorNeutralText,
                        Optional = true,
                        Hint = "中性 y=0.5；按输入饱和度调亮度"
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "sharpen",
                DisplayName = "锐化",
                Glyph = "",
                AccentColor = "#FBBF24",
                Category = "图像处理",
                Description = "3×3 反锐化卷积，提升细节（数值过大易产生光晕）。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "amount",
                        Label = "强度",
                        Kind = ParameterKind.Decimal,
                        DefaultText = "1.0",
                        Min = 0,
                        Max = 5
                    },
                    new ParameterDescriptor
                    {
                        Key = "maxPixels",
                        Label = "最大像素",
                        Kind = ParameterKind.Integer,
                        DefaultText = "60000000",
                        Optional = true,
                        Min = 1_000_000,
                        Max = 100_000_000
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "frameInterp",
                DisplayName = "补帧（RIFE）",
                Glyph = "",
                AccentColor = "#A78BFA",
                Category = "AI",
                Description = "视频工作流按 RIFE 生成中间帧；单张图片输入时自动跳过。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "multiplier",
                        Label = "补帧倍数",
                        Kind = ParameterKind.Choice,
                        DefaultText = "2",
                        Options = ["2", "4"],
                        AllowCustom = false
                    },
                    new ParameterDescriptor
                    {
                        Key = "model",
                        Label = "RIFE 模型",
                        Kind = ParameterKind.Text,
                        DefaultText = "rife-v425-lite"
                    },
                    new ParameterDescriptor
                    {
                        Key = "preferCuda",
                        Label = "优先 CUDA",
                        Kind = ParameterKind.Boolean,
                        DefaultText = "true"
                    }
                ]
            },
            new NodeTypeDescriptor
            {
                Type = "save",
                DisplayName = "保存导出",
                Glyph = "",
                AccentColor = "#34D399",
                Category = "输出",
                Description = "把结果写入磁盘；目录留空时使用剪映导出目录或源图目录。",
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Key = "format",
                        Label = "格式",
                        Kind = ParameterKind.Choice,
                        DefaultText = "png",
                        Options = ["png", "jpeg", "webp"],
                        AllowCustom = false
                    },
                    new ParameterDescriptor
                    {
                        Key = "quality",
                        Label = "质量",
                        Kind = ParameterKind.Integer,
                        DefaultText = "90",
                        Min = 1,
                        Max = 100,
                        Hint = "仅 JPEG / WebP 生效"
                    },
                    new ParameterDescriptor
                    {
                        Key = "suffix",
                        Label = "文件名后缀",
                        Kind = ParameterKind.Text,
                        Optional = true,
                        Hint = "例如 _enhanced"
                    },
                    new ParameterDescriptor
                    {
                        Key = "directory",
                        Label = "输出目录",
                        Kind = ParameterKind.Text,
                        Optional = true,
                        Hint = "留空则使用导出目录/源目录"
                    },
                    new ParameterDescriptor
                    {
                        Key = "overwrite",
                        Label = "允许覆盖同名文件",
                        Kind = ParameterKind.Boolean
                    }
                ]
            }
        };

        // Core 已实现但 Studio 早期 schema 未列出的节点：参数直接来自 Core 的
        // NodeSchemaRegistry，避免 UI 与引擎各维护一套规则。注册表尚未初始化时跳过，
        // 这些类型仍可通过 Core 引擎加载（只是不在节点面板中显示）。
        AddCoreNode(
            descriptors, "crop", "裁切", "▣", "#38BDF8", "图像处理",
            "按比例裁切图像/视频帧：左、上、宽、高均为 0–1。");
        AddCoreNode(
            descriptors, "autoGrade", "自动调色", "", "#FB923C", "调色",
            "端侧启发式分析直方图与拍摄元数据，自动给出调色参数（非大模型推理）。");
        AddCoreNode(
            descriptors, "beautify", "人像美化", "", "#F472B6", "AI 增强",
            "肤色感知磨皮、提亮与暖肤，可限制在肤色区域以保护五官质感。");
        AddCoreNode(
            descriptors, "denoise", "AI 降噪", "", "#22C55E", "AI 增强",
            "调用 NAFNet-SIDD width64 降噪（CUDA 优先，失败回退 CPU），适合高 ISO/传感器噪声。");
        AddCoreNode(
            descriptors, "deblur", "去模糊", "", "#60A5FA", "AI 增强",
            "调用 NAFNet 去模糊模型；量化版固定 512×512 分块补边推理，适合轻微失焦。");
        AddCoreNode(
            descriptors, "faceRestore", "人脸修复", "", "#E879F9", "AI 增强",
            "调用 RestoreFormer++ 512 模型恢复五官细节；当前不做人脸检测/裁切，按整图 512 分块处理。");
        AddCoreNode(
            descriptors, "watermarkRemoval", "AI 去水印", "", "#F43F5E", "AI 增强",
            "LaMa 图像修复：按右下角/底部/自定义矩形/OCR 文字框生成掩膜并擦除水印；需下载 LaMa 模型。");
        AddCoreNode(
            descriptors, "glareRemoval", "去光晕/过曝", "◈", "#FBBF24", "AI 增强",
            "IAT 曝光校正模型恢复过曝/欠曝，眩光与死白区域交给 LaMa 修复；" +
            "两个模型都缺失时退化为保守高光压暗。需在模型管理器下载 iat-exposure 与 LaMa。");
        AddCoreNode(
            descriptors, "ocrDocument", "OCR 文字提取", " ", "#0EA5E9", "AI 增强",
            "识别图片文字并写出独立的 txt / md / docx 文档；文档与图片输出互不依赖。");
        AddCoreNode(
            descriptors, "segmentSubject", "主体分割", "", "#2DD4BF", "AI 增强",
            "BiRefNet-lite 主体分割（1024 输入、logits→sigmoid），输出抠图或掩膜。");
        AddCoreNode(
            descriptors, "localAdjust", "局部调整", "", "#F97316", "局部",
            "在径向 / 线性 / 颜色 / 亮度掩膜内调整曝光、对比、饱和与色温。");
        AddCoreNode(
            descriptors, "colorWheels", "四向色轮", "", "#A78BFA", "调色",
            "阴影 / 中间调 / 高光 / 偏移 四向色轮与主增益。");
        AddCoreNode(
            descriptors, "colorAdjust", "全局调整", "", "#F59E0B", "调色",
            "高光 / 阴影 / 自然饱和度 / 清晰度 / 暗角 / 颗粒；强度与输入混合。");
        AddCoreNode(
            descriptors, "qualifier", "颜色限定器", "", "#38BDF8", "调色",
            "按色相 / 饱和度 / 亮度限定颜色范围，并只对匹配区域调色。");
        AddCoreNode(
            descriptors, "dlssNr", "DLSS 降噪", "", "#94A3B8", "AI 增强",
            "实验性 DLSS 降噪外部工具；未安装对应工具时运行会给出明确错误。");
        AddCoreNode(
            descriptors, "compress", "压缩导出", " ", "#34D399", "输出",
            "按目标格式/质量重新编码以减小体积；PNG 为无损，JPEG/WebP 为有损重编码。");

        return descriptors;
    }

    /// <summary>
    /// 按节点类型过滤可用的模型 id，避免“去光晕”下拉里出现超分模型。
    /// 未知类型退回全部模型；默认 id 始终保留，避免目录未加载时显示空白。
    /// </summary>
    private static IReadOnlyList<string> ModelOptionsFor(
        string nodeType,
        string parameterKey,
        string? defaultModel = null)
    {
        string[] prefixes = (nodeType.ToLowerInvariant(), parameterKey.ToLowerInvariant()) switch
        {
            ("upscale", _) => ["heart-", "realesrgan-"],
            ("denoise", _) => ["nafnet-denoise"],
            ("deblur", _) => ["nafnet-deblur"],
            ("facerestore", _) => ["restoreformer"],
            ("segmentsubject", _) => ["birefnet"],
            ("watermarkremoval", _) => ["lama-"],
            ("glareremoval", "inpaintmodel") => ["lama-"],
            ("glareremoval", _) => ["iat-"],
            _ => []
        };

        var result = new List<string>();
        if (prefixes.Length > 0)
        {
            foreach (string id in _modelOptions)
            {
                if (prefixes.Any(prefix =>
                    id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(id);
                }
            }
        }

        if (result.Count == 0 && prefixes.Length == 0)
        {
            // 未知节点/参数才退回全部模型；已知节点即使目录未加载，
            // 也只保留默认模型，避免去光晕下拉出现超分模型。
            result.AddRange(_modelOptions);
        }

        if (!string.IsNullOrWhiteSpace(defaultModel) &&
            !result.Contains(defaultModel, StringComparer.OrdinalIgnoreCase))
        {
            result.Insert(0, defaultModel);
        }
        return result;
    }

    private static void AddCoreNode(
        List<NodeTypeDescriptor> descriptors,
        string type,
        string displayName,
        string glyph,
        string accentColor,
        string category,
        string description)
    {
        NodeParameterSchema? schema = NodeSchemaRegistry.Find(type);
        if (schema is null)
        {
            return;
        }

        var parameters = new List<ParameterDescriptor>(schema.Parameters.Count);
        foreach (NodeParameterDefinition definition in schema.Parameters)
        {
            ParameterKind kind = definition.Type switch
            {
                NodeParameterType.Float => ParameterKind.Decimal,
                NodeParameterType.Int => ParameterKind.Integer,
                NodeParameterType.Bool => ParameterKind.Boolean,
                NodeParameterType.Enum => ParameterKind.Choice,
                _ => ParameterKind.Text
            };

            bool numeric = definition.Type is NodeParameterType.Float or NodeParameterType.Int;
            bool isModelParameter = definition.Type == NodeParameterType.String &&
                                    (string.Equals(definition.Key, "model", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(definition.Key, "subjectModel", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(definition.Key, "inpaintModel", StringComparison.OrdinalIgnoreCase));
            // 模型 id 虽然 Core 声明为 String，但 UI 必须用下拉框而不是自由文本。
            if (isModelParameter)
            {
                kind = ParameterKind.Choice;
            }
            IReadOnlyList<string> options = definition.Type == NodeParameterType.Enum
                ? definition.Options
                : Array.Empty<string>();
            if (isModelParameter)
            {
                // 按节点类型过滤模型（去光晕不能选超分模型）；默认模型即使尚未
                // 出现在已加载目录中也会保留为首项，避免下拉框空白。
                options = ModelOptionsFor(type, definition.Key, FormatDefaultValue(definition));
            }

            string hint = definition.Description;
            if (!string.IsNullOrWhiteSpace(definition.Unit))
            {
                hint = hint.Length == 0 ? $"单位 {definition.Unit}" : $"{hint} · 单位 {definition.Unit}";
            }

            if (definition.Required)
            {
                hint = hint.Length == 0 ? "必填" : $"{hint} · 必填";
            }

            if (definition.Type == NodeParameterType.Color)
            {
                hint = hint.Length == 0 ? "颜色格式 #RRGGBB" : $"{hint} · 颜色格式 #RRGGBB";
            }

            parameters.Add(new ParameterDescriptor
            {
                Key = definition.Key,
                Label = definition.DisplayName,
                Kind = kind,
                DefaultText = FormatDefaultValue(definition),
                Optional = !definition.Required,
                Min = numeric ? definition.Min : 0,
                Max = numeric ? definition.Max : double.MaxValue,
                Options = options,
                AllowCustom = definition.Type != NodeParameterType.Enum && !isModelParameter,
                Hint = hint
            });
        }

        descriptors.Add(new NodeTypeDescriptor
        {
            Type = type,
            DisplayName = displayName,
            Glyph = glyph,
            AccentColor = accentColor,
            Category = category,
            Description = description,
            Parameters = parameters
        });
    }

    private static string FormatDefaultValue(NodeParameterDefinition definition)
    {
        try
        {
            return definition.GetDefaultValue() switch
            {
                bool value => value ? "true" : "false",
                double value => value.ToString("0.###", CultureInfo.InvariantCulture),
                int value => value.ToString(CultureInfo.InvariantCulture),
                string value => value,
                _ => string.Empty
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return string.Empty;
        }
    }
}
