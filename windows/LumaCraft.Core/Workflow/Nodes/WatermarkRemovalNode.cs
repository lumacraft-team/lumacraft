using LumaCraft.Core.Inference;
using LumaCraft.Core.Ocr;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// AI 去水印节点：生成掩膜后用 LaMa inpainting 模型修复。
///
/// 掩膜模式：
/// - corner（默认）：右下角矩形，适合大多数平台/工具水印；
/// - bottom：底部整条区域；
/// - rect：自定义矩形（比例坐标）；
/// - ocr：用 OCR 行框定位底部/顶部的小文字（水印常见位置）；
/// - auto：OCR 候选 + 右下角兜底。
///
/// LaMa 权重需在模型管理器下载（Apache-2.0，来源 g-ronimo/lama）；缺失时回退原图并记录日志，
/// 不阻断整条工作流。
/// </summary>
public sealed class WatermarkRemovalNode : IWorkflowNode
{
    public string Type => "watermarkRemoval";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "模型 id", "lama-inpaint-fp16", maxLength: 512),
        NodeParameterDefinition.Enum("maskMode", "掩膜模式", ["corner", "bottom", "rect", "ocr", "auto"], "corner"),
        NodeParameterDefinition.Float("cornerWidth", "右下角宽度比例", 0.05, 1.0, 0.28, 0.01),
        NodeParameterDefinition.Float("cornerHeight", "右下角高度比例", 0.03, 1.0, 0.12, 0.01),
        NodeParameterDefinition.Float("rectX", "矩形 X 比例", 0, 1, 0.60, 0.01, advanced: true),
        NodeParameterDefinition.Float("rectY", "矩形 Y 比例", 0, 1, 0.84, 0.01, advanced: true),
        NodeParameterDefinition.Float("rectWidth", "矩形宽度比例", 0.01, 1, 0.36, 0.01, advanced: true),
        NodeParameterDefinition.Float("rectHeight", "矩形高度比例", 0.01, 1, 0.12, 0.01, advanced: true),
        NodeParameterDefinition.Int("padding", "掩膜外扩", 0, 128, 8, 1, "px", advanced: true),
        NodeParameterDefinition.Int("feather", "羽化半径", 0, 64, 8, 1, "px", advanced: true),
        NodeParameterDefinition.Int("maxSide", "推理最长边", 512, 4096, 1280, 128, "px", advanced: true,
            description: "越大细节越好但显存/内存和耗时越高；CPU 回退时自动限制为 1024"),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true, advanced: true),
        NodeParameterDefinition.String("language", "OCR 语言", string.Empty, maxLength: 32, advanced: true,
            description: "maskMode=ocr/auto 时使用，例如 zh-Hans")
    ]);

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown(
            "model", "maskMode", "cornerWidth", "cornerHeight", "rectX", "rectY",
            "rectWidth", "rectHeight", "padding", "feather", "maxSide", "preferCuda", "language");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("watermarkRemoval 节点需要上游图像输入。");
        string modelId = request.Parameters.GetString("model", "lama-inpaint-fp16", 512);
        string maskMode = request.Parameters.GetString("maskMode", "corner", 16).ToLowerInvariant();
        double cornerWidth = request.Parameters.GetDouble("cornerWidth", 0.28, 0.05, 1);
        double cornerHeight = request.Parameters.GetDouble("cornerHeight", 0.12, 0.03, 1);
        double rectX = request.Parameters.GetDouble("rectX", 0.60, 0, 1);
        double rectY = request.Parameters.GetDouble("rectY", 0.84, 0, 1);
        double rectWidth = request.Parameters.GetDouble("rectWidth", 0.36, 0.01, 1);
        double rectHeight = request.Parameters.GetDouble("rectHeight", 0.12, 0.01, 1);
        int padding = request.Parameters.GetInt("padding", 8, 0, 128);
        int feather = request.Parameters.GetInt("feather", 8, 0, 64);
        int maxSide = request.Parameters.GetInt("maxSide", 1280, 512, 4096);
        bool preferCuda = request.Parameters.GetBool("preferCuda", true);
        string language = request.Parameters.GetString("language", string.Empty, 32);

        if (!ModelNodeSupport.TryResolveModelPath(request, modelId, out string modelPath, out string error))
        {
            request.ReportProgress(1);
            request.LogInfo($"去水印：{error}已回退原图。");
            return input;
        }

        request.ReportProgress(0.03);
        byte[] mask = BuildMask(request, input, maskMode, cornerWidth, cornerHeight,
            rectX, rectY, rectWidth, rectHeight, padding, language, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var runner = new LamaInpainter(modelPath, preferCuda, maxSide, request.LogInfo);
            runner.Prepare();
            request.LogInfo($"LaMa 设备：{(runner.IsCudaActive ? "CUDA" : "CPU")}，" +
                            $"最长边 {maxSide}px。");
            if (!runner.IsCudaActive && !string.IsNullOrWhiteSpace(runner.FallbackReason))
            {
                request.LogInfo($"CUDA 不可用，将使用 CPU：{runner.FallbackReason}");
            }

            request.ReportProgress(0.1);
            SKBitmap result = runner.Inpaint(input, mask, feather, cancellationToken);
            request.ReportProgress(1);
            string device = runner.IsCudaActive ? "CUDA" : "CPU";
            request.LogInfo($"去水印完成：LaMa（{device}），掩膜模式 {maskMode}。");
            if (!runner.IsCudaActive && !string.IsNullOrWhiteSpace(runner.FallbackReason))
            {
                request.LogInfo($"CUDA 不可用，已回退 CPU：{runner.FallbackReason}");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            request.ReportProgress(1);
            request.LogInfo($"去水印失败，已回退原图：{ex.Message}");
            return input;
        }
    }

    private static byte[] BuildMask(
        NodeExecutionRequest request,
        SKBitmap input,
        string mode,
        double cornerWidth,
        double cornerHeight,
        double rectX,
        double rectY,
        double rectWidth,
        double rectHeight,
        int padding,
        string language,
        CancellationToken cancellationToken)
    {
        int width = input.Width;
        int height = input.Height;
        var mask = new byte[width * height];
        void Fill(int x, int y, int w, int h)
        {
            int left = Math.Clamp(x - padding, 0, width);
            int top = Math.Clamp(y - padding, 0, height);
            int right = Math.Clamp(x + w + padding, 0, width);
            int bottom = Math.Clamp(y + h + padding, 0, height);
            for (int row = top; row < bottom; row++)
            {
                int offset = row * width;
                for (int col = left; col < right; col++)
                {
                    mask[offset + col] = 255;
                }
            }
        }

        switch (mode)
        {
            case "rect":
                Fill(
                    (int)Math.Round(rectX * width),
                    (int)Math.Round(rectY * height),
                    (int)Math.Round(rectWidth * width),
                    (int)Math.Round(rectHeight * height));
                break;
            case "bottom":
                Fill(0, (int)Math.Round((1 - cornerHeight) * height), width,
                    (int)Math.Round(cornerHeight * height));
                break;
            case "ocr":
            case "auto":
                bool found = TryFillFromOcr(request, input, mask, Fill, language, cancellationToken);
                if (!found || mode == "auto")
                {
                    Fill(
                        (int)Math.Round((1 - cornerWidth) * width),
                        (int)Math.Round((1 - cornerHeight) * height),
                        (int)Math.Round(cornerWidth * width),
                        (int)Math.Round(cornerHeight * height));
                }
                break;
            default:
                Fill(
                    (int)Math.Round((1 - cornerWidth) * width),
                    (int)Math.Round((1 - cornerHeight) * height),
                    (int)Math.Round(cornerWidth * width),
                    (int)Math.Round(cornerHeight * height));
                break;
        }

        return mask;
    }

    /// <summary>水印常见文案特征；用于全图扫描时降低误删正文的概率。</summary>
    private static bool LooksLikeWatermark(string text)
    {
        string value = text.Trim().ToLowerInvariant();
        if (value.Length == 0 || value.Length > 48)
        {
            return false;
        }

        return value.Contains('@') ||
               value.Contains("©") ||
               value.Contains("®") ||
               value.Contains("http") ||
               value.Contains("www.") ||
               value.Contains(".com") ||
               value.Contains("水印") ||
               value.Contains("抖音") ||
               value.Contains("快手") ||
               value.Contains("小红书") ||
               value.Contains("bilibili") ||
               value.Contains("lumacraft") ||
               value.Contains("shot on") ||
               value.Contains("camera");
    }

    private static bool TryFillFromOcr(
        NodeExecutionRequest request,
        SKBitmap input,
        byte[] mask,
        Action<int, int, int, int> fill,
        string language,
        CancellationToken cancellationToken)
    {
        IOcrService? ocr = request.Services.Ocr;
        if (ocr is null)
        {
            return false;
        }

        try
        {
            OcrPageResult page = ocr.RecognizeAsync(
                    input,
                    string.IsNullOrWhiteSpace(language) ? null : language.Trim(),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
            int width = input.Width;
            int height = input.Height;
            bool found = false;
            foreach (OcrTextLine line in page.Lines)
            {
                if (line.Text.Length == 0 || line.Width <= 0 || line.Height <= 0)
                {
                    continue;
                }

                // 全图 OCR：优先边缘小字，同时接受水印常见文案（@、网址、平台名等）。
                // 仍然限制行高/宽度，避免把正文标题整块抹掉。
                bool atEdge = line.Y + line.Height > height * 0.62 || line.Y < height * 0.16;
                bool small = line.Height < height * 0.12 && line.Width < width * 0.8;
                bool watermarkLike = LooksLikeWatermark(line.Text);
                if (!small || (!atEdge && !watermarkLike))
                {
                    continue;
                }

                fill(line.X, line.Y, line.Width, line.Height);
                found = true;
            }

            return found;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}
