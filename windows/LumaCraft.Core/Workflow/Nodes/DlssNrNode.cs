using System.Globalization;
using System.Text.Json;
using LumaCraft.Core.Experimental;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// 单层 DLSS NR 参数（与 UI 图层栈一一对应）。
/// 字段命名与工作流 JSON 一致；所有值在解析阶段校验，避免无效参数进入外部工具。
/// </summary>
public sealed record DlssNrLayerSettings
{
    /// <summary>风格：Default / Natural / Cinematic。</summary>
    public string Style { get; init; } = "Default";

    /// <summary>整体强度（0–2）。</summary>
    public double Intensity { get; init; } = 1.0;

    /// <summary>局部结构保留（0–2）。</summary>
    public double LocalStructure { get; init; } = 1.0;

    /// <summary>局部影调（0–2）。</summary>
    public double LocalTone { get; init; } = 1.0;

    /// <summary>皮肤处理（-1–2）。</summary>
    public double Skin { get; init; }

    /// <summary>细节（0–2）。</summary>
    public double Detail { get; init; } = 1.0;

    /// <summary>色彩（0–1）。</summary>
    public double Color { get; init; }

    /// <summary>UI 修正（对应 video2dlssnr 的 ui correction 开关）。</summary>
    public bool UiCorrection { get; init; }

    /// <summary>NR 倍率（1–4），映射到 --nr-scale。</summary>
    public int Scale { get; init; } = 1;

    /// <summary>预设名称（仅记录/UI 展示，首版不传给图片模式 CLI）。</summary>
    public string Preset { get; init; } = string.Empty;

    /// <summary>该层输出与层输入混合强度（0–1）。</summary>
    public double Strength { get; init; } = 1.0;

    /// <summary>该层是否启用。</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// dlssNr 节点：调用用户自装的 video2dlssnr.exe 对图片执行实验性 DLSS NR，最多 3 层顺序串联。
///
/// 参数映射：
/// - `layers`：JSON 数组，每项字段见 <see cref="DlssNrLayerSettings"/>；数组长度 1–3，超过 3 层直接拒绝；
/// - 未提供 `layers` 时，使用节点上的扁平参数（style/intensity/...）作为单层，兼容旧工作流；
/// - 每层 `scale` 映射到外部工具 `--nr-scale`；其余风格参数由 Schema 校验并在日志中记录，
///   因为 video2dlssnr 图片模式只公开 --nr-scale/--nr-orig/--nr-diff（不传未知参数以免工具失败）。
///
/// 鲁棒性：工具未配置/缺失、进程失败、输出缺失/损坏时回退原图并写日志，不让工作流崩溃。
/// 不内置任何第三方二进制或模型。
/// </summary>
public sealed class DlssNrNode : IWorkflowNode
{
    /// <summary>产品上限：最多 3 层。</summary>
    public const int MaxLayers = 3;

    /// <summary>layers JSON 最大字符数。</summary>
    public const int MaxLayersJsonLength = 8192;

    private static readonly string[] Styles = ["Default", "Natural", "Cinematic"];

    /// <summary>参数 schema，供 UI 自动生成控件；layers 为高级 JSON 参数。</summary>
    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String(
            "layers", "图层（JSON）", string.Empty, MaxLayersJsonLength, "图层",
            advanced: true,
            description: "JSON 数组，最多 3 层；每层字段：style/intensity/localStructure/localTone/" +
                         "skin/detail/color/uiCorrection/scale/preset/strength/enabled。"),
        NodeParameterDefinition.Float("strength", "总强度", 0, 1, 1, step: 0.05,
            description: "全部层串联后与节点输入做最终混合；与每层 strength 独立。"),
        NodeParameterDefinition.Bool("enabled", "启用", true,
            description: "关闭时直接透传输入。"),
        NodeParameterDefinition.Enum("style", "风格", Styles, "Default", "图层 1"),
        NodeParameterDefinition.Float("intensity", "强度", 0, 2, 1, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Float("localStructure", "局部结构", 0, 2, 1, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Float("localTone", "局部影调", 0, 2, 1, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Float("skin", "皮肤", -1, 2, 0, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Float("detail", "细节", 0, 2, 1, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Float("color", "色彩", 0, 1, 0, step: 0.1, group: "图层 1"),
        NodeParameterDefinition.Bool("uiCorrection", "UI 修正", false, "图层 1"),
        NodeParameterDefinition.Int("scale", "NR 倍率", 1, 4, 1, group: "图层 1"),
        NodeParameterDefinition.String("preset", "预设", string.Empty, 64, "图层 1")
    ]);

    /// <inheritdoc />
    public string Type => "dlssNr";

    /// <inheritdoc />
    public async Task<SKBitmap> ExecuteAsync(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Parameters.EnsureNoUnknown(
            "layers", "style", "intensity", "localStructure", "localTone",
            "skin", "detail", "color", "uiCorrection", "scale", "preset",
            "strength", "enabled");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("dlssNr 节点需要上游图像输入，请从 load 或 resize 开始。");

        double nodeStrength = request.Parameters.GetDouble("strength", 1.0, 0, 1);
        bool nodeEnabled = request.Parameters.GetBool("enabled", true);
        if (!nodeEnabled)
        {
            request.ReportProgress(1);
            request.LogInfo("DLSS NR（实验）节点已禁用，透传输入。");
            return input;
        }

        string layersJson = request.Parameters.GetString("layers", string.Empty, MaxLayersJsonLength);
        IReadOnlyList<DlssNrLayerSettings> layers = string.IsNullOrWhiteSpace(layersJson)
            ? [ReadFlatLayer(request.Parameters)]
            : ParseLayersJson(layersJson);

        string? toolPath = request.Services.DlssNrExecutablePath;
        var tool = new DlssNrExternalTool(toolPath);
        if (!tool.IsAvailable)
        {
            request.ReportProgress(1);
            request.LogInfo($"DLSS NR（实验）：{tool.UnavailableReason}已回退原图。");
            return input;
        }

        string workRoot = Path.Combine(
            Path.GetTempPath(), "LumaCraft", "dlssnr", Guid.NewGuid().ToString("N"));
        SKBitmap current = input;
        bool ownsCurrent = false;

        try
        {
            Directory.CreateDirectory(workRoot);
            request.LogInfo(
                "DLSS NR 图片模式仅映射 --nr-scale；style/intensity/localStructure 等参数用于" +
                "UI 与预设记录，当前外部 CLI 不提供对应开关。");

            for (int index = 0; index < layers.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DlssNrLayerSettings layer = layers[index];
                if (!layer.Enabled)
                {
                    request.LogInfo($"DLSS NR 第 {index + 1} 层已禁用，跳过。");
                    continue;
                }

                string layerDirectory = Path.Combine(
                    workRoot, "layer_" + (index + 1).ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(layerDirectory);
                string layerInputPath = Path.Combine(layerDirectory, "input.png");
                string layerOutputDirectory = Path.Combine(layerDirectory, "out");
                Directory.CreateDirectory(layerOutputDirectory);

                SkiaImageCodec.Save(
                    current,
                    layerInputPath,
                    ImageFileFormat.Png,
                    overwrite: true,
                    cancellationToken: cancellationToken);

                request.LogInfo(
                    $"DLSS NR 第 {index + 1}/{layers.Count} 层：风格 {layer.Style}，" +
                    $"倍率 {layer.Scale}，层强度 {layer.Strength:0.00}。");

                DlssNrResult result = await tool.RunImageFilterAsync(
                        new DlssNrImageRequest
                        {
                            InputPath = layerInputPath,
                            OutputDirectory = layerOutputDirectory,
                            Scale = layer.Scale,
                            KeepOriginal = false,
                            ProduceDiff = false,
                            OverwriteExisting = true
                        },
                        null,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!result.Success || string.IsNullOrWhiteSpace(result.OutputPath))
                {
                    request.LogInfo(
                        $"DLSS NR 第 {index + 1} 层失败，已回退原图：{result.Error}");
                    return input;
                }

                SKBitmap processed;
                try
                {
                    processed = SkiaImageCodec.DecodeFile(
                        result.OutputPath, cancellationToken: cancellationToken);
                }
                catch (ImageCodecException ex)
                {
                    request.LogInfo($"DLSS NR 第 {index + 1} 层输出损坏，已回退原图：{ex.Message}");
                    return input;
                }

                SKBitmap blended;
                try
                {
                    blended = layer.Strength >= 1.0 - 1e-9
                        ? processed
                        : Blend(processed, current, layer.Strength, cancellationToken);
                }
                finally
                {
                    if (layer.Strength < 1.0 - 1e-9)
                    {
                        processed.Dispose();
                    }
                }

                if (ownsCurrent)
                {
                    current.Dispose();
                }

                current = blended;
                ownsCurrent = true;

                TryDeleteDirectory(layerDirectory);
                request.ReportProgress((double)(index + 1) / layers.Count);
            }

            SKBitmap final = current;
            if (nodeStrength < 1.0 - 1e-9)
            {
                SKBitmap blended = Blend(final, input, nodeStrength, cancellationToken);
                if (ownsCurrent)
                {
                    final.Dispose();
                }

                final = blended;
            }

            ownsCurrent = false;
            request.ReportProgress(1);
            return final;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DlssNrToolException or ImageCodecException
                                       or IOException or UnauthorizedAccessException
                                       or ArgumentException)
        {
            request.LogInfo($"DLSS NR（实验）执行失败，已回退原图：{ex.Message}");
            return input;
        }
        finally
        {
            if (ownsCurrent)
            {
                current.Dispose();
            }

            TryDeleteDirectory(workRoot);
        }
    }

    /// <summary>
    /// 解析图层 JSON。规则：必须是数组、1–3 层；未知字段直接拒绝（防止拼写错误被静默忽略）。
    /// </summary>
    public static IReadOnlyList<DlssNrLayerSettings> ParseLayersJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        if (json.Length > MaxLayersJsonLength)
        {
            throw new NodeParameterException(
                $"dlssNr 的 layers 参数过长（{json.Length}，上限 {MaxLayersJsonLength}）。");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 16
            });
        }
        catch (JsonException ex)
        {
            throw new NodeParameterException($"dlssNr 的 layers 不是合法 JSON：{ex.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                throw new NodeParameterException("dlssNr 的 layers 必须是数组。");
            }

            int count = root.GetArrayLength();
            if (count < 1)
            {
                throw new NodeParameterException("dlssNr 节点至少需要 1 层参数。");
            }

            if (count > MaxLayers)
            {
                throw new NodeParameterException(
                    $"dlssNr 最多 {MaxLayers} 层（当前 {count} 层）；产品上限为 3 层，不能突破。");
            }

            var layers = new List<DlssNrLayerSettings>(count);
            foreach (JsonElement item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new NodeParameterException("dlssNr 的每一层必须是 JSON 对象。");
                }

                layers.Add(ParseLayer(item));
            }

            return layers;
        }
    }

    private static DlssNrLayerSettings ParseLayer(JsonElement item)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "style", "intensity", "localStructure", "localTone", "skin", "detail",
            "color", "uiCorrection", "scale", "preset", "strength", "enabled"
        };
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new NodeParameterException(
                    $"dlssNr 图层包含未知参数“{property.Name}”；" +
                    $"可用字段：{string.Join('、', allowed)}。");
            }
        }

        string style = NormalizeStyle(ReadString(item, "style", "Default", 32));

        return new DlssNrLayerSettings
        {
            Style = style,
            Intensity = ReadDouble(item, "intensity", 1.0, 0, 2),
            LocalStructure = ReadDouble(item, "localStructure", 1.0, 0, 2),
            LocalTone = ReadDouble(item, "localTone", 1.0, 0, 2),
            Skin = ReadDouble(item, "skin", 0.0, -1, 2),
            Detail = ReadDouble(item, "detail", 1.0, 0, 2),
            Color = ReadDouble(item, "color", 0.0, 0, 1),
            UiCorrection = ReadBool(item, "uiCorrection", false),
            Scale = ReadInt(item, "scale", 1, 1, 4),
            Preset = ReadString(item, "preset", string.Empty, 64),
            Strength = ReadDouble(item, "strength", 1.0, 0, 1),
            Enabled = ReadBool(item, "enabled", true)
        };
    }

    private static DlssNrLayerSettings ReadFlatLayer(NodeParameters parameters)
    {
        string style = NormalizeStyle(parameters.GetString("style", "Default", 32));
        return new DlssNrLayerSettings
        {
            Style = style,
            Intensity = parameters.GetDouble("intensity", 1.0, 0, 2),
            LocalStructure = parameters.GetDouble("localStructure", 1.0, 0, 2),
            LocalTone = parameters.GetDouble("localTone", 1.0, 0, 2),
            Skin = parameters.GetDouble("skin", 0.0, -1, 2),
            Detail = parameters.GetDouble("detail", 1.0, 0, 2),
            Color = parameters.GetDouble("color", 0.0, 0, 1),
            UiCorrection = parameters.GetBool("uiCorrection", false),
            Scale = parameters.GetInt("scale", 1, 1, 4),
            Preset = parameters.GetString("preset", string.Empty, 64),
            Strength = 1.0,
            Enabled = true
        };
    }

    private static string NormalizeStyle(string style)
    {
        string? matched = Styles.FirstOrDefault(
            candidate => string.Equals(candidate, style, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            throw new NodeParameterException(
                $"dlssNr 风格“{style}”无效；可选：{string.Join('、', Styles)}。");
        }

        return matched;
    }

    private static SKBitmap Blend(
        SKBitmap top,
        SKBitmap bottom,
        double strength,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (top.Width != bottom.Width || top.Height != bottom.Height)
        {
            throw new NodeParameterException(
                $"dlssNr 层输出尺寸 {top.Width}×{top.Height} 与输入 " +
                $"{bottom.Width}×{bottom.Height} 不一致，无法按层强度混合。");
        }

        var info = new SKImageInfo(bottom.Width, bottom.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var target = new SKBitmap(info);
        try
        {
            byte alpha = (byte)Math.Clamp(
                (int)Math.Round(Math.Clamp(strength, 0, 1) * 255, MidpointRounding.AwayFromZero),
                0,
                255);
            var sampling = new SKSamplingOptions(SKFilterMode.Linear);
            using (var canvas = new SKCanvas(target))
            using (var paint = new SKPaint
                   {
                       Color = new SKColor(255, 255, 255, alpha)
                   })
            {
                canvas.DrawBitmap(bottom, 0, 0, sampling, paint);
                canvas.DrawBitmap(top, 0, 0, sampling, paint);
                canvas.Flush();
            }

            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static bool TryGetProperty(JsonElement item, string name, out JsonElement value)
    {
        foreach (JsonProperty property in item.EnumerateObject())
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

    private static string ReadString(JsonElement item, string name, string defaultValue, int maxLength)
    {
        if (!TryGetProperty(item, name, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new NodeParameterException($"dlssNr 图层参数“{name}”必须是字符串。");
        }

        string text = value.GetString()?.Trim() ?? string.Empty;
        if (text.Length > maxLength)
        {
            throw new NodeParameterException(
                $"dlssNr 图层参数“{name}”过长（{text.Length}，上限 {maxLength}）。");
        }

        return text;
    }

    private static double ReadDouble(
        JsonElement item,
        string name,
        double defaultValue,
        double min,
        double max)
    {
        if (!TryGetProperty(item, name, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out double number) ||
            !double.IsFinite(number))
        {
            throw new NodeParameterException($"dlssNr 图层参数“{name}”必须是有限数字。");
        }

        if (number < min || number > max)
        {
            throw new NodeParameterException(
                $"dlssNr 图层参数“{name}”超出范围 {min}..{max}：{number}");
        }

        return number;
    }

    private static int ReadInt(JsonElement item, string name, int defaultValue, int min, int max)
    {
        if (!TryGetProperty(item, name, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number))
        {
            throw new NodeParameterException($"dlssNr 图层参数“{name}”必须是整数。");
        }

        if (number < min || number > max)
        {
            throw new NodeParameterException(
                $"dlssNr 图层参数“{name}”超出范围 {min}..{max}：{number}");
        }

        return number;
    }

    private static bool ReadBool(JsonElement item, string name, bool defaultValue)
    {
        if (!TryGetProperty(item, name, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new NodeParameterException($"dlssNr 图层参数“{name}”必须是布尔值。")
        };
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录清理失败不影响节点结果
        }
    }
}
