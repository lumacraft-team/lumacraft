using LumaCraft.Core.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LumaCraft.Core.Inference;

/// <summary>
/// LaMa 图像修复（inpainting）ONNX 推理器。
///
/// 模型约定（g-ronimo/lama，Apache-2.0）：
/// - 输入 `input` [1,4,H,W]：RGB 0..1（掩膜区域置 0）+ 二值掩膜通道；
/// - 输出 [1,3,H,W]：RGB 0..1；
/// - H/W 为 32 的倍数。
///
/// 这里把图片缩放到 maxSide 内并补齐到 32 的倍数，推理后缩放回原尺寸，
/// 只按掩膜（带羽化）合成回原图，掩膜外像素保持不变。
/// </summary>
public sealed class LamaInpainter : IDisposable
{
    private readonly string _modelPath;
    private readonly bool _preferCuda;
    private readonly int _maxSide;
    private readonly Action<string>? _log;
    private readonly object _sync = new();
    private InferenceSession? _session;
    private string _inputName = "input";
    private string _outputName = "output";
    private bool _cudaActive;
    private string? _fallbackReason;
    private bool _disposed;

    public LamaInpainter(string modelPath, bool preferCuda, int maxSide,
        Action<string>? log = null)
    {
        _modelPath = modelPath;
        _preferCuda = preferCuda;
        _maxSide = Math.Clamp(maxSide, 512, 4096);
        _log = log;
    }

    /// <summary>提前初始化会话，让调用方能在推理开始前记录 CUDA/CPU 与回退原因。</summary>
    public void Prepare()
    {
        EnsureSession();
    }

    public bool IsCudaActive
    {
        get { lock (_sync) { return _cudaActive; } }
    }

    public string? FallbackReason
    {
        get { lock (_sync) { return _fallbackReason; } }
    }

    public SKBitmap Inpaint(SKBitmap image, byte[] mask, int feather, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Length != image.Width * image.Height)
        {
            throw new OnnxRunnerException(
                $"掩膜尺寸 {mask.Length} 与图片 {image.Width}×{image.Height} 不匹配。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        InferenceSession session = EnsureSession();
        int sourceWidth = image.Width;
        int sourceHeight = image.Height;

        // CPU 回退时把最长边进一步压到 1024：LaMa 在 CPU 上 2048px 可能跑数分钟，
        // 用户会误以为卡死。CUDA 下保持用户设置。
        int effectiveMaxSide = _cudaActive ? _maxSide : Math.Min(_maxSide, 1024);
        if (!_cudaActive && _maxSide > 1024)
        {
            _log?.Invoke($"LaMa 使用 CPU，最长边从 {_maxSide}px 限制为 1024px 以控制耗时。");
        }

        double scale = Math.Min(1.0, effectiveMaxSide / (double)Math.Max(sourceWidth, sourceHeight));
        int workWidth = Math.Max(32, (int)Math.Round(sourceWidth * scale / 32.0) * 32);
        int workHeight = Math.Max(32, (int)Math.Round(sourceHeight * scale / 32.0) * 32);
        using SKBitmap resized = (workWidth == sourceWidth && workHeight == sourceHeight)
            ? image.Copy()
            : SkiaImageCodec.Resize(image, workWidth, workHeight, 64_000_000, cancellationToken);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(resized);
        byte[] workMask = ResizeMask(mask, sourceWidth, sourceHeight, workWidth, workHeight);

        int pixels = workWidth * workHeight;
        var tensorData = new float[pixels * 4];
        int maskOffset = pixels * 3;
        for (int i = 0; i < pixels; i++)
        {
            int source = i * 4;
            bool masked = workMask[i] != 0;
            tensorData[i] = masked ? 0f : rgba[source] / 255f;
            tensorData[pixels + i] = masked ? 0f : rgba[source + 1] / 255f;
            tensorData[pixels * 2 + i] = masked ? 0f : rgba[source + 2] / 255f;
            tensorData[maskOffset + i] = masked ? 1f : 0f;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var tensor = new DenseTensor<float>(tensorData, [1, 4, workHeight, workWidth]);
        _log?.Invoke($"LaMa 开始推理：{(_cudaActive ? "CUDA" : "CPU")}，{workWidth}×{workHeight}。");
        using var results = session.Run(
            [NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
        _log?.Invoke("LaMa 推理完成。");
        cancellationToken.ThrowIfCancellationRequested();

        float[] output = results[0].AsTensor<float>().ToArray();
        using SKBitmap repaired = new(workWidth, workHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        var pixelsOut = new byte[workWidth * workHeight * 4];
        for (int i = 0; i < pixels; i++)
        {
            int target = i * 4;
            pixelsOut[target] = ToByte(output[i]);
            pixelsOut[target + 1] = ToByte(output[pixels + i]);
            pixelsOut[target + 2] = ToByte(output[pixels * 2 + i]);
            pixelsOut[target + 3] = 255;
        }

        repaired.Pixels = ToColors(pixelsOut, workWidth, workHeight);
        using SKBitmap full = (workWidth == sourceWidth && workHeight == sourceHeight)
            ? repaired.Copy()
            : SkiaImageCodec.Resize(repaired, sourceWidth, sourceHeight, 64_000_000, cancellationToken);
        return Composite(image, full, mask, feather, cancellationToken);
    }

    private InferenceSession EnsureSession()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null)
            {
                return _session;
            }

            Exception? cudaError = null;
            if (_preferCuda)
            {
                string? issue = CudaRuntimeProbe.DetectIssue();
                if (issue is not null)
                {
                    cudaError = new InvalidOperationException(issue);
                }
                else
                {
                    try
                    {
                        using var options = CreateSessionOptions();
                        options.AppendExecutionProvider_CUDA(0);
                        var session = new InferenceSession(_modelPath, options);
                        ReadIo(session);
                        _session = session;
                        _cudaActive = true;
                        _fallbackReason = null;
                        return session;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                    {
                        cudaError = ex;
                    }
                }
            }

            using var cpuOptions = CreateSessionOptions();
            var cpuSession = new InferenceSession(_modelPath, cpuOptions);
            ReadIo(cpuSession);
            _session = cpuSession;
            _cudaActive = false;
            _fallbackReason = cudaError?.Message;
            return cpuSession;
        }
    }

    private void ReadIo(InferenceSession session)
    {
        _inputName = session.InputMetadata.Keys.FirstOrDefault() ?? "input";
        _outputName = session.OutputMetadata.Keys.FirstOrDefault() ?? "output";
    }

    private static SessionOptions CreateSessionOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = true,
            EnableCpuMemArena = true,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    private static byte[] ResizeMask(byte[] mask, int width, int height, int targetWidth, int targetHeight)
    {
        if (width == targetWidth && height == targetHeight)
        {
            return mask;
        }

        var result = new byte[targetWidth * targetHeight];
        for (int y = 0; y < targetHeight; y++)
        {
            int sourceY = Math.Min(height - 1, y * height / targetHeight);
            for (int x = 0; x < targetWidth; x++)
            {
                int sourceX = Math.Min(width - 1, x * width / targetWidth);
                result[y * targetWidth + x] = mask[sourceY * width + sourceX];
            }
        }

        return result;
    }

    private static SKBitmap Composite(
        SKBitmap original,
        SKBitmap repaired,
        byte[] mask,
        int feather,
        CancellationToken cancellationToken)
    {
        int width = original.Width;
        int height = original.Height;
        byte[] source = SkiaImageCodec.ToRgbaBytes(original);
        byte[] target = SkiaImageCodec.ToRgbaBytes(repaired);
        byte[] alpha = Feather(mask, width, height, feather);
        var output = new byte[source.Length];
        for (int i = 0; i < alpha.Length; i++)
        {
            if ((i & 0x3FFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int offset = i * 4;
            int weight = alpha[i];
            int inverse = 255 - weight;
            output[offset] = (byte)((target[offset] * weight + source[offset] * inverse + 127) / 255);
            output[offset + 1] = (byte)((target[offset + 1] * weight + source[offset + 1] * inverse + 127) / 255);
            output[offset + 2] = (byte)((target[offset + 2] * weight + source[offset + 2] * inverse + 127) / 255);
            output[offset + 3] = source[offset + 3];
        }

        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Pixels = ToColors(output, width, height);
        return bitmap;
    }

    private static SKColor[] ToColors(byte[] rgba, int width, int height)
    {
        var colors = new SKColor[width * height];
        for (int i = 0; i < colors.Length; i++)
        {
            int offset = i * 4;
            colors[i] = new SKColor(rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
        }

        return colors;
    }

    /// <summary>对 0/255 掩膜做可分离盒式模糊，消除接缝。</summary>
    private static byte[] Feather(byte[] mask, int width, int height, int radius)
    {
        radius = Math.Clamp(radius, 0, 64);
        if (radius == 0)
        {
            return mask;
        }

        byte[] horizontal = new byte[mask.Length];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int sum = 0;
            int window = radius * 2 + 1;
            for (int x = -radius; x <= radius; x++)
            {
                sum += mask[row + Math.Clamp(x, 0, width - 1)];
            }

            for (int x = 0; x < width; x++)
            {
                horizontal[row + x] = (byte)(sum / window);
                int remove = Math.Clamp(x - radius, 0, width - 1);
                int add = Math.Clamp(x + radius + 1, 0, width - 1);
                sum += mask[row + add] - mask[row + remove];
            }
        }

        byte[] result = new byte[mask.Length];
        for (int x = 0; x < width; x++)
        {
            int sum = 0;
            int window = radius * 2 + 1;
            for (int y = -radius; y <= radius; y++)
            {
                sum += horizontal[Math.Clamp(y, 0, height - 1) * width + x];
            }

            for (int y = 0; y < height; y++)
            {
                result[y * width + x] = (byte)(sum / window);
                int remove = Math.Clamp(y - radius, 0, height - 1);
                int add = Math.Clamp(y + radius + 1, 0, height - 1);
                sum += horizontal[add * width + x] - horizontal[remove * width + x];
            }
        }

        return result;
    }

    private static byte ToByte(float value)
    {
        return (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }
}
