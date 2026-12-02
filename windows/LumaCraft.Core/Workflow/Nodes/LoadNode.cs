using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// load 节点：从磁盘读取图片并应用 EXIF 方向。
/// 参数：path（必填）、maxPixels（可选，默认 60 MP）。
/// 输出：RGBA8888 位图；同时在共享状态写入源文件绝对路径，供 save 节点推导输出名。
/// </summary>
public sealed class LoadNode : IWorkflowNode
{
    public string Type => "load";

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("path", "maxPixels");

        string path = request.Parameters.GetRequiredString("path", 4096);
        int maxPixels = request.Parameters.GetInt(
            "maxPixels", SkiaImageCodec.DefaultMaxPixels, 1_000_000, 100_000_000);

        request.ReportProgress(0);

        try
        {
            SKBitmap bitmap = SkiaImageCodec.DecodeFile(path, maxPixels, cancellationToken);
            string fullPath = Path.GetFullPath(path);
            request.State[WorkflowStateKeys.SourcePath] = fullPath;
            request.ReportProgress(1);
            request.LogInfo($"已加载图片：{fullPath}（{bitmap.Width}×{bitmap.Height}）");
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new NodeExecutionException($"读取图片失败（{path}）：{ex.Message}", ex);
        }
    }
}
