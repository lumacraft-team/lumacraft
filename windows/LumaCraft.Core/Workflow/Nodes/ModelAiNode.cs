using System.Globalization;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// modelAi 节点（界面显示名「AI 降采样」）：按用户输入的尺寸目标等比缩小图像。
///
/// 类型 id 保留 modelAi 以兼容已保存的工作流；实际行为是降采样，不是 AI 推理。
/// resolution 可输入 720p / 1080p（按高度），1K / 2K / 4K（按最长边），
/// 或直接输入像素数（按最长边）。默认 1K。输入小于目标时不做放大。
/// lossless=true（默认）时把下游 save 强制为 PNG。
/// </summary>
public sealed class ModelAiNode : IWorkflowNode
{
    public const int DefaultMaxEdge = 1024;

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("resolution", "分辨率", "1K", maxLength: 16),
        NodeParameterDefinition.Bool("lossless", "无损输出（PNG）", true),
        // 旧工作流兼容：没有 resolution 时按 maxEdge 处理。
        NodeParameterDefinition.Int(
            "maxEdge", "自定义最长边", 256, 16384, DefaultMaxEdge, unit: "px", advanced: true)
    ]);

    public string Type => "modelAi";

    public Task<SKBitmap> ExecuteAsync(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private readonly record struct TargetSpec(bool ByHeight, int Value);

    private static SKBitmap ExecuteCore(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("resolution", "maxEdge", "lossless");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("AI 降采样节点需要上游图像输入。");

        string resolution = request.Parameters.GetString("resolution", string.Empty, 16).Trim();
        int legacyMaxEdge = request.Parameters.GetInt(
            "maxEdge", DefaultMaxEdge, 256, SkiaImageCodec.MaxDimension);
        TargetSpec target = ParseTarget(resolution, legacyMaxEdge);
        bool lossless = request.Parameters.GetBool("lossless", true);

        int targetWidth;
        int targetHeight;
        if (target.ByHeight)
        {
            if (input.Height <= target.Value)
            {
                request.ReportProgress(1);
                request.LogInfo($"缩放：{input.Width}×{input.Height} 未超过 {resolution}，跳过缩放。");
                return input;
            }

            targetHeight = target.Value;
            targetWidth = Math.Max(1, (int)Math.Round(
                input.Width * (double)target.Value / input.Height, MidpointRounding.AwayFromZero));
        }
        else
        {
            int longest = Math.Max(input.Width, input.Height);
            if (longest <= target.Value)
            {
                request.ReportProgress(1);
                request.LogInfo(
                    $"缩放：{input.Width}×{input.Height} 未超过 {DisplayTarget(resolution, target)}，跳过缩放。");
                return input;
            }

            double scale = (double)target.Value / longest;
            targetWidth = Math.Max(1, (int)Math.Round(input.Width * scale, MidpointRounding.AwayFromZero));
            targetHeight = Math.Max(1, (int)Math.Round(input.Height * scale, MidpointRounding.AwayFromZero));
        }

        long pixels = (long)targetWidth * targetHeight;
        if (pixels > SkiaImageCodec.DefaultMaxPixels)
        {
            throw new NodeExecutionException(
                $"降采样目标尺寸过大（{targetWidth}×{targetHeight}）。");
        }

        request.ReportProgress(0.1);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            SKBitmap resized = SkiaImageCodec.Resize(
                input, targetWidth, targetHeight, SkiaImageCodec.DefaultMaxPixels, cancellationToken);

            if (lossless)
            {
                // 缩放本身是重采样；这里保证后续保存不再叠加 JPEG 有损压缩。
                request.State[WorkflowStateKeys.PreferredImageFormat] = "png";
                request.State[WorkflowStateKeys.PreferredImageQuality] = 100;
                request.State[WorkflowStateKeys.ForceLosslessOutput] = true;
            }

            request.ReportProgress(1);
            request.LogInfo($"缩放：{input.Width}×{input.Height} → {targetWidth}×{targetHeight}");
            return resized;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }
    }

    /// <summary>
    /// 解析用户输入：720p/1080p 按高度；1K/2K/4K 按最长边；纯数字按最长边。
    /// 空串表示旧工作流，使用 maxEdge。
    /// </summary>
    private static TargetSpec ParseTarget(string resolution, int legacyMaxEdge)
    {
        if (resolution.Length == 0)
        {
            return new TargetSpec(ByHeight: false, Math.Clamp(legacyMaxEdge, 256, SkiaImageCodec.MaxDimension));
        }

        string text = resolution.Trim().ToLowerInvariant();
        if (text.EndsWith('p') &&
            int.TryParse(text[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) &&
            height is >= 144 and <= 16384)
        {
            return new TargetSpec(ByHeight: true, height);
        }

        if (text.EndsWith('k') &&
            double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double thousands) &&
            thousands is >= 0.25 and <= 16)
        {
            int edge = (int)Math.Round(thousands * 1024, MidpointRounding.AwayFromZero);
            return new TargetSpec(ByHeight: false, Math.Clamp(edge, 256, SkiaImageCodec.MaxDimension));
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pixels) &&
            pixels is >= 256 and <= SkiaImageCodec.MaxDimension)
        {
            return new TargetSpec(ByHeight: false, pixels);
        }

        throw new NodeExecutionException(
            $"分辨率无效：{resolution}（示例：720p、1080p、1K、2K、1024）");
    }

    private static string DisplayTarget(string resolution, TargetSpec target)
    {
        return resolution.Length > 0 ? resolution : $"{target.Value}px";
    }
}
