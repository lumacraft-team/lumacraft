using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// sharpen 节点：3×3 反锐化（中心 + 四邻域）卷积。
/// 参数：amount（0..5，默认 1；0 表示仅复制）、maxPixels（可选）。
/// alpha 通道保持不变；边缘采用 clamp 采样，避免黑边。
/// </summary>
public sealed class SharpenNode : IWorkflowNode
{
    public string Type => "sharpen";

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("amount", "maxPixels");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("sharpen 节点需要上游图像输入。");

        double amount = request.Parameters.GetDouble("amount", 1.0, 0.0, 5.0);
        int maxPixels = request.Parameters.GetInt(
            "maxPixels", SkiaImageCodec.DefaultMaxPixels, 1_000_000, 100_000_000);

        int width = input.Width;
        int height = input.Height;
        long pixels = (long)width * height;
        if (pixels > maxPixels)
        {
            throw new NodeExecutionException(
                $"图像像素过多，无法锐化（{width}×{height} = {pixels:N0}，上限 {maxPixels:N0}）。");
        }

        request.ReportProgress(0.05);
        byte[] source = SkiaImageCodec.ToRgbaBytes(input);
        var destination = new byte[source.Length];

        if (amount <= 0)
        {
            Buffer.BlockCopy(source, 0, destination, 0, source.Length);
        }
        else
        {
            float centerWeight = 1f + 4f * (float)amount;
            float neighborWeight = (float)amount;
            var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

            Parallel.For(0, height, parallelOptions, y =>
            {
                int upY = Math.Max(0, y - 1);
                int downY = Math.Min(height - 1, y + 1);

                for (int x = 0; x < width; x++)
                {
                    int leftX = Math.Max(0, x - 1);
                    int rightX = Math.Min(width - 1, x + 1);

                    int index = (y * width + x) * 4;
                    int up = (upY * width + x) * 4;
                    int down = (downY * width + x) * 4;
                    int left = (y * width + leftX) * 4;
                    int right = (y * width + rightX) * 4;

                    for (int channel = 0; channel < 3; channel++)
                    {
                        float value =
                            source[index + channel] * centerWeight -
                            (source[up + channel] + source[down + channel] +
                             source[left + channel] + source[right + channel]) * neighborWeight;
                        destination[index + channel] = ClampByte(value);
                    }

                    destination[index + 3] = source[index + 3];
                }
            });
        }

        request.ReportProgress(0.9);
        SKBitmap result = SkiaImageCodec.FromRgbaBytes(destination, width, height);
        request.ReportProgress(1);
        request.LogInfo($"锐化完成，amount={amount:F2}。");
        return result;
    }

    private static byte ClampByte(float value)
    {
        if (!float.IsFinite(value))
        {
            return 0;
        }

        if (value <= 0f)
        {
            return 0;
        }

        if (value >= 255f)
        {
            return 255;
        }

        return (byte)MathF.Round(value, MidpointRounding.AwayFromZero);
    }
}
