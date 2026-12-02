using LumaCraft.Core.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LumaCraft.Core.Inference;

/// <summary>ONNX 模型加载 / 推理失败时抛出，消息包含可操作的排查提示。</summary>
public sealed class OnnxRunnerException : Exception
{
    public OnnxRunnerException(string message) : base(message) { }

    public OnnxRunnerException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>推理与分块参数。</summary>
public sealed record OnnxRunnerOptions
{
    /// <summary>显式指定输入名；为空时自动选择第一个 float32 张量输入。</summary>
    public string? InputName { get; init; }

    /// <summary>显式指定输出名；为空时自动选择第一个 float32 张量输出。</summary>
    public string? OutputName { get; init; }

    /// <summary>优先使用 CUDA；不可用或创建失败时自动回退 CPU。</summary>
    public bool PreferCuda { get; init; } = true;

    /// <summary>CUDA 设备序号。</summary>
    public int CudaDeviceId { get; init; }

    /// <summary>分块边长（含 overlap 外围）。</summary>
    public int TileSize { get; init; } = 256;

    /// <summary>相邻分块的重叠像素数（输入坐标）。</summary>
    public int TileOverlap { get; init; } = 16;

    /// <summary>期望倍率；指定后不再从模型元数据推断，但会按实际输出校验。</summary>
    public int? ExpectedScale { get; init; }

    /// <summary>ORT 线程数；0 表示使用运行时默认值。</summary>
    public int IntraOpThreads { get; init; }

    /// <summary>输入像素上限，防止一次性处理超大图导致 OOM。</summary>
    public int MaxInputPixels { get; init; } = 40_000_000;

    /// <summary>输出像素上限（放大 4x 后像素增长 16 倍，必须提前拦截）。</summary>
    public int MaxOutputPixels { get; init; } = 64_000_000;

    /// <summary>输出单边尺寸上限。</summary>
    public int MaxDimension { get; init; } = 32768;

    /// <summary>组装结果允许的最大倍率。</summary>
    public int MaxScale { get; init; } = 8;

    /// <summary>
    /// 强制模型输入宽；0 表示使用模型元数据中的固定宽（动态宽则按分块尺寸）。
    /// 与 <see cref="FixedInputHeight"/> 一起用于 NAFNet 去模糊等“动态元数据但必须
    /// 512×512 推理”的模型：每个分块都会补边到该尺寸，再裁回有效区域。
    /// </summary>
    public int FixedInputWidth { get; init; }

    /// <summary>强制模型输入高；0 表示使用模型元数据。</summary>
    public int FixedInputHeight { get; init; }

    /// <summary>输入是否按 0..1 → -1..1 归一化（RestoreFormer++ 等）。</summary>
    public bool InputMinusOneToOne { get; init; }

    /// <summary>输出是否按 -1..1 → 0..1 解码（RestoreFormer++ 等）。</summary>
    public bool OutputMinusOneToOne { get; init; }
}

/// <summary>模型输入输出信息（供 UI / 日志展示）。</summary>
public sealed record OnnxModelInfo(
    string InputName,
    string OutputName,
    IReadOnlyList<int> InputDimensions,
    IReadOnlyList<int> OutputDimensions,
    bool CudaActive,
    string? ProviderFallbackReason);

/// <summary>
/// ONNX 推理执行器。
///
/// 关键行为：
/// - 优先 CUDA EP；创建失败自动用全新 SessionOptions 回退 CPU，并记录回退原因；
/// - 会话按“模型路径 + 文件版本 + 设备/线程配置”在进程内缓存并引用计数，
///   多个节点复用同一会话，最后一个引用释放时才 Dispose；
/// - 自动发现输入 / 输出张量名与形状，输入统一为 NCHW RGB 0..1；
/// - 分块推理（tile + overlap），按“中心区域”拼接，减少显存 / 内存峰值与接缝；
/// - 每块、每行拷贝前检查取消；输出像素超限时给出明确建议而不是崩溃。
///
/// 已知限制：ONNX Runtime 的会话创建本身是同步且不可取消的（TODO：如运行时提供
/// 加载取消 API 再接入）；首次加载大模型可能短暂阻塞调用线程。
/// CUDA 仅在会话创建阶段自动回退 CPU；运行期 CUDA 错误不会自动重建 CPU 会话
/// （TODO：后续可加入运行期回退，当前通过错误提示引导用户改用 int8 CPU 模型）。
/// 取消在分块边界生效；单块 ONNX Run 是同步调用，不能立即中断
/// （TODO：RunOptions.Terminate 可中止运行，但其对并发会话/显存状态的影响尚未在本机实测，暂不接入）。
/// </summary>
public sealed class OnnxRunner : IDisposable
{
    private static readonly object SessionCacheLock = new();
    private static readonly Dictionary<string, CachedSession> SessionCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _modelPath;
    private readonly OnnxRunnerOptions _options;
    private readonly object _sync = new();

    private CachedSession? _session;
    private string? _cachedKey;
    private ModelIo? _io;
    private bool _disposed;

    public OnnxRunner(string modelPath, OnnxRunnerOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new ArgumentException("模型路径不能为空。", nameof(modelPath));
        }

        try
        {
            _modelPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new OnnxRunnerException($"模型路径非法：{modelPath}（{ex.Message}）", ex);
        }

        var info = new FileInfo(_modelPath);
        if (!info.Exists)
        {
            throw new OnnxRunnerException($"模型文件不存在：{_modelPath}");
        }

        if (info.Length <= 0)
        {
            throw new OnnxRunnerException($"模型文件为空：{_modelPath}");
        }

        _options = options ?? new OnnxRunnerOptions();
        ValidateOptions(_options);
    }

    /// <summary>模型绝对路径。</summary>
    public string ModelPath => _modelPath;

    /// <summary>已加载时返回会话是否使用 CUDA；尚未加载时返回 false。</summary>
    public bool IsCudaActive
    {
        get
        {
            lock (_sync)
            {
                return _session?.CudaActive ?? false;
            }
        }
    }

    /// <summary>CUDA 回退原因；未回退或尚未加载时为 null。</summary>
    public string? ProviderFallbackReason
    {
        get
        {
            lock (_sync)
            {
                return _session?.FallbackReason;
            }
        }
    }

    /// <summary>加载（或复用缓存）会话并描述输入输出形状。</summary>
    public OnnxModelInfo DescribeModel()
    {
        ThrowIfDisposed();
        CachedSession session = AcquireSession();
        ModelIo io = GetIo(session.Session);
        return new OnnxModelInfo(
            io.InputName,
            io.OutputName,
            io.InputDimensions,
            io.OutputDimensions,
            session.CudaActive,
            session.FallbackReason);
    }

    /// <summary>异步执行整图分块推理（CPU 密集型工作放到线程池）。</summary>
    public Task<SKBitmap> RunImageAsync(
        SKBitmap input,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ThrowIfDisposed();
        return Task.Run(() => RunImage(input, progress, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 同步执行整图分块推理。返回的位图所有权归调用方。
    /// 输入位图不会被修改或释放。
    /// </summary>
    public SKBitmap RunImage(
        SKBitmap input,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ThrowIfDisposed();

        int width = input.Width;
        int height = input.Height;
        if (width <= 0 || height <= 0)
        {
            throw new OnnxRunnerException("输入图片为空或尺寸非法。");
        }

        long inputPixels = (long)width * height;
        if (inputPixels > _options.MaxInputPixels)
        {
            throw new OnnxRunnerException(
                $"输入图片像素过多（{width}×{height} = {inputPixels:N0}，上限 {_options.MaxInputPixels:N0}）。" +
                "请先缩小图片或调整处理参数。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        CachedSession session = AcquireSession();
        ModelIo io = GetIo(session.Session);

        int? staticScale = TryComputeStaticScale(io);
        if (staticScale is int staticValue &&
            _options.ExpectedScale is int expectedValue &&
            staticValue != expectedValue)
        {
            throw new OnnxRunnerException(
                $"模型静态倍率 {staticValue}x 与配置 ExpectedScale={expectedValue}x 不一致。");
        }

        int? scale = staticScale ?? _options.ExpectedScale;

        byte[]? outputBytes = null;
        int outputWidth = 0;
        int outputHeight = 0;

        if (scale is int knownScale)
        {
            ValidateOutputSize(width, height, knownScale);
            outputWidth = checked(width * knownScale);
            outputHeight = checked(height * knownScale);
            outputBytes = AllocateOutputBuffer(outputWidth, outputHeight);
        }

        var plan = TilePlanner.Build(width, height, _options.TileSize, _options.TileOverlap);
        if (plan.Count == 0)
        {
            throw new OnnxRunnerException("分块计划为空，请检查分块参数。");
        }

        try
        {
            for (int index = 0; index < plan.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Tile tile = plan[index];
                using SKBitmap tileBitmap = CropBitmap(input, tile.Expanded);
                using SKBitmap inferred = InferTile(session.Session, io, tileBitmap, out int modelInputWidth, out int modelInputHeight);

                int resultWidth = inferred.Width;
                int resultHeight = inferred.Height;

                if (scale is null)
                {
                    if (modelInputWidth <= 0 || modelInputHeight <= 0)
                    {
                        throw new OnnxRunnerException("模型输入尺寸非法，无法推断放大倍率。");
                    }

                    if (resultWidth % modelInputWidth != 0 || resultHeight % modelInputHeight != 0)
                    {
                        throw new OnnxRunnerException(
                            $"模型输出尺寸 {resultWidth}×{resultHeight} 与输入 {modelInputWidth}×{modelInputHeight} " +
                            "不构成整数倍，无法安全拼接分块结果。");
                    }

                    int scaleX = resultWidth / modelInputWidth;
                    int scaleY = resultHeight / modelInputHeight;
                    if (scaleX != scaleY)
                    {
                        throw new OnnxRunnerException(
                            $"模型横纵放大倍率不一致（{scaleX}x / {scaleY}x），暂不支持。");
                    }

                    if (scaleX < 1 || scaleX > _options.MaxScale)
                    {
                        throw new OnnxRunnerException(
                            $"模型放大倍率 {scaleX}x 超出支持范围 1..{_options.MaxScale}。");
                    }

                    int detectedScale = scaleX;
                    ValidateOutputSize(width, height, detectedScale);
                    outputWidth = checked(width * detectedScale);
                    outputHeight = checked(height * detectedScale);
                    outputBytes = AllocateOutputBuffer(outputWidth, outputHeight);
                    scale = detectedScale;
                }
                else
                {
                    int expectedWidth = checked(modelInputWidth * scale.Value);
                    int expectedHeight = checked(modelInputHeight * scale.Value);
                    if (resultWidth != expectedWidth || resultHeight != expectedHeight)
                    {
                        throw new OnnxRunnerException(
                            $"模型输出尺寸 {resultWidth}×{resultHeight} 与预期 {expectedWidth}×{expectedHeight} " +
                            $"不一致（倍率 {scale}x），模型可能与目录配置不符。");
                    }
                }

                if (outputBytes is null)
                {
                    throw new OnnxRunnerException("内部错误：输出缓冲区未初始化。");
                }

                int scaleValue = scale.Value;
                int coreOffsetX = (tile.Core.X - tile.Expanded.X) * scaleValue;
                int coreOffsetY = (tile.Core.Y - tile.Expanded.Y) * scaleValue;
                int copyWidth = checked(tile.Core.Width * scaleValue);
                int copyHeight = checked(tile.Core.Height * scaleValue);
                int destX = tile.Core.X * scaleValue;
                int destY = tile.Core.Y * scaleValue;

                int maxCopyRight = coreOffsetX + copyWidth;
                int maxCopyBottom = coreOffsetY + copyHeight;
                if (maxCopyRight > resultWidth || maxCopyBottom > resultHeight)
                {
                    throw new OnnxRunnerException(
                        $"内部错误：分块输出区域越界（{maxCopyRight}×{maxCopyBottom} > {resultWidth}×{resultHeight}）。");
                }

                byte[] tileBytes = SkiaImageCodec.ToRgbaBytes(inferred);
                int resultStride = resultWidth * 4;
                int outputStride = outputWidth * 4;
                int rowBytes = copyWidth * 4;

                for (int row = 0; row < copyHeight; row++)
                {
                    if ((row & 255) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    int sourceOffset = ((coreOffsetY + row) * resultWidth + coreOffsetX) * 4;
                    int destOffset = ((destY + row) * outputWidth + destX) * 4;
                    Buffer.BlockCopy(tileBytes, sourceOffset, outputBytes, destOffset, rowBytes);
                }

                ReportProgress(progress, (double)(index + 1) / plan.Count);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return SkiaImageCodec.FromRgbaBytes(outputBytes, outputWidth, outputHeight);
        }
        catch (OnnxRunnerException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException or ArgumentException)
        {
            throw new OnnxRunnerException(
                $"模型推理失败（{Path.GetFileName(_modelPath)}）：{ex.Message}。" +
                "若使用 CUDA，请检查显卡驱动与 CUDA/cuDNN 运行库，或改用 CPU 模型（int8）。",
                ex);
        }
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
            if (_session is not null && _cachedKey is not null)
            {
                lock (SessionCacheLock)
                {
                    if (SessionCache.TryGetValue(_cachedKey, out CachedSession? cached))
                    {
                        cached.RefCount--;
                        if (cached.RefCount <= 0)
                        {
                            SessionCache.Remove(_cachedKey);
                            try
                            {
                                cached.Session.Dispose();
                            }
                            catch
                            {
                                // 进程退出路径上的会话释放失败不应抛给调用方
                            }
                        }
                    }
                }
            }

            _session = null;
            _cachedKey = null;
            _io = null;
        }
    }

    private CachedSession AcquireSession()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_session is not null)
            {
                return _session;
            }

            var fileInfo = new FileInfo(_modelPath);
            string key =
                $"{_modelPath}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}|" +
                $"cuda={_options.PreferCuda}|dev={_options.CudaDeviceId}|threads={_options.IntraOpThreads}";

            lock (SessionCacheLock)
            {
                if (!SessionCache.TryGetValue(key, out CachedSession? cached))
                {
                    cached = CreateSession(key);
                    SessionCache[key] = cached;
                }

                cached.RefCount++;
                _session = cached;
                _cachedKey = key;
                return cached;
            }
        }
    }

    private CachedSession CreateSession(string key)
    {
        Exception? cudaError = null;

        if (_options.PreferCuda)
        {
            string? runtimeIssue = CudaRuntimeProbe.DetectIssue();
            if (runtimeIssue is not null)
            {
                // 提前回退：CUDA EP 会在 Conv 节点才加载 cuDNN，缺库时直到推理才报错。
                cudaError = new InvalidOperationException(runtimeIssue);
            }
            else
            {
                try
                {
                    using var cudaOptions = new SessionOptions();
                    ConfigureSessionOptions(cudaOptions);
                    cudaOptions.AppendExecutionProvider_CUDA(_options.CudaDeviceId);
                    var cudaSession = new InferenceSession(_modelPath, cudaOptions);
                    return new CachedSession
                    {
                        Session = cudaSession,
                        CudaActive = true,
                        FallbackReason = null
                    };
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    // CUDA EP 不可用（无驱动 / 缺 DLL / 显卡不支持）→ 回退 CPU
                    cudaError = ex;
                }
            }
        }

        try
        {
            using var cpuOptions = new SessionOptions();
            ConfigureSessionOptions(cpuOptions);
            var cpuSession = new InferenceSession(_modelPath, cpuOptions);
            return new CachedSession
            {
                Session = cpuSession,
                CudaActive = false,
                FallbackReason = cudaError?.Message
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            string cudaDetail = cudaError is null ? string.Empty : $" CUDA 尝试失败：{cudaError.Message}";
            throw new OnnxRunnerException(
                $"无法加载 ONNX 模型“{Path.GetFileName(_modelPath)}”：{ex.Message}{cudaDetail}", ex);
        }
    }

    private void ConfigureSessionOptions(SessionOptions options)
    {
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.EnableMemoryPattern = true;
        options.EnableCpuMemArena = true;
        options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
        if (_options.IntraOpThreads > 0)
        {
            options.IntraOpNumThreads = _options.IntraOpThreads;
        }
    }

    private ModelIo GetIo(InferenceSession session)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _io ??= ResolveModelIo(session);
            return _io;
        }
    }

    private ModelIo ResolveModelIo(InferenceSession session)
    {
        IReadOnlyDictionary<string, NodeMetadata> inputs = session.InputMetadata;
        IReadOnlyDictionary<string, NodeMetadata> outputs = session.OutputMetadata;

        if (inputs.Count == 0)
        {
            throw new OnnxRunnerException("模型没有任何输入。");
        }

        if (outputs.Count == 0)
        {
            throw new OnnxRunnerException("模型没有任何输出。");
        }

        string inputName = SelectTensorName(inputs, _options.InputName, "输入");
        // 多输出模型（如 RestoreFormer++ 的 15 个输出）优先选择 3 通道 4D/3D 图像张量，
        // 而不是按声明顺序盲取第一个 float；RestoreFormer++ 的图像是张量 0，其他输出忽略。
        string outputName = SelectImageOutputName(outputs, _options.OutputName);

        NodeMetadata inputMeta = inputs[inputName];
        NodeMetadata outputMeta = outputs[outputName];
        ValidateTensorMetadata(inputMeta, inputName, "输入");
        ValidateTensorMetadata(outputMeta, outputName, "输出");

        int[] inputDimensions = inputMeta.Dimensions ?? [];
        int[] outputDimensions = outputMeta.Dimensions ?? [];

        (int inputRank, int inputChannels, int inputWidth, int inputHeight) =
            ParseImageShape(inputDimensions, inputName, "输入");
        (int outputRank, int outputChannels, int outputWidth, int outputHeight) =
            ParseImageShape(outputDimensions, outputName, "输出");

        if (inputChannels > 0 && inputChannels != 3)
        {
            throw new OnnxRunnerException($"模型输入“{inputName}”通道数为 {inputChannels}，仅支持 3 通道 RGB。");
        }

        if (outputChannels > 0 && outputChannels != 3)
        {
            throw new OnnxRunnerException($"模型输出“{outputName}”通道数为 {outputChannels}，仅支持 3 通道 RGB。");
        }

        if (inputRank == 4 && inputDimensions[0] > 1)
        {
            throw new OnnxRunnerException(
                $"模型输入“{inputName}”批大小为 {inputDimensions[0]}，仅支持批大小 1。");
        }

        return new ModelIo(
            inputName,
            outputName,
            inputRank,
            inputWidth,
            inputHeight,
            outputWidth,
            outputHeight,
            inputDimensions,
            outputDimensions);
    }

    private static string SelectTensorName(
        IReadOnlyDictionary<string, NodeMetadata> metadata,
        string? preferred,
        string kind)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            if (!metadata.ContainsKey(preferred))
            {
                string available = string.Join('、', metadata.Keys);
                throw new OnnxRunnerException($"模型不存在{kind}“{preferred}”，可用{kind}：{available}");
            }

            return preferred;
        }

        foreach (KeyValuePair<string, NodeMetadata> pair in metadata)
        {
            NodeMetadata meta = pair.Value;
            if (meta.IsTensor && meta.ElementType == typeof(float))
            {
                return pair.Key;
            }
        }

        throw new OnnxRunnerException($"模型没有找到 float32 张量{kind}，暂不支持该模型类型。");
    }

    private static string SelectImageOutputName(
        IReadOnlyDictionary<string, NodeMetadata> metadata,
        string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            if (!metadata.ContainsKey(preferred))
            {
                string available = string.Join('、', metadata.Keys);
                throw new OnnxRunnerException($"模型不存在输出“{preferred}”，可用输出：{available}");
            }

            return preferred;
        }

        string? fallback = null;
        foreach (KeyValuePair<string, NodeMetadata> pair in metadata)
        {
            NodeMetadata meta = pair.Value;
            if (!meta.IsTensor || meta.ElementType != typeof(float))
            {
                continue;
            }

            fallback ??= pair.Key;
            int[]? dimensions = meta.Dimensions;
            if (dimensions is { Length: 4 } && dimensions[1] == 3)
            {
                return pair.Key;
            }

            if (dimensions is { Length: 3 } && dimensions[0] == 3)
            {
                return pair.Key;
            }
        }

        if (fallback is not null)
        {
            return fallback;
        }

        throw new OnnxRunnerException("模型没有找到 float32 张量输出，暂不支持该模型类型。");
    }

    private static void ValidateTensorMetadata(NodeMetadata meta, string name, string kind)
    {
        if (!meta.IsTensor)
        {
            throw new OnnxRunnerException($"模型{kind}“{name}”不是张量，暂不支持。");
        }

        if (meta.ElementType != typeof(float))
        {
            throw new OnnxRunnerException(
                $"模型{kind}“{name}”数据类型为 {meta.ElementType?.Name ?? "未知"}，仅支持 float32。");
        }

        if (meta.Dimensions is null || meta.Dimensions.Length == 0)
        {
            throw new OnnxRunnerException($"模型{kind}“{name}”缺少维度信息，无法进行图像推理。");
        }
    }

    private static (int Rank, int Channels, int Width, int Height) ParseImageShape(
        int[] dimensions,
        string name,
        string kind)
    {
        int rank = dimensions.Length;
        int channels;
        int widthIndex;
        int heightIndex;

        if (rank == 4)
        {
            channels = dimensions[1];
            heightIndex = 2;
            widthIndex = 3;
        }
        else if (rank == 3)
        {
            channels = dimensions[0];
            heightIndex = 1;
            widthIndex = 2;
        }
        else
        {
            throw new OnnxRunnerException(
                $"模型{kind}“{name}”维度为 [{string.Join(", ", dimensions)}]，仅支持 [N,C,H,W] 或 [C,H,W]。");
        }

        // 非正维度视为动态（ONNX 常用 -1 / 0 / 符号维度）
        int width = dimensions[widthIndex] > 0 ? dimensions[widthIndex] : -1;
        int height = dimensions[heightIndex] > 0 ? dimensions[heightIndex] : -1;
        return (rank, channels, width, height);
    }

    private static int? TryComputeStaticScale(ModelIo io)
    {
        if (io.StaticInputWidth <= 0 || io.StaticInputHeight <= 0 ||
            io.StaticOutputWidth <= 0 || io.StaticOutputHeight <= 0)
        {
            return null;
        }

        if (io.StaticOutputWidth % io.StaticInputWidth != 0 ||
            io.StaticOutputHeight % io.StaticInputHeight != 0)
        {
            return null;
        }

        int scaleX = io.StaticOutputWidth / io.StaticInputWidth;
        int scaleY = io.StaticOutputHeight / io.StaticInputHeight;
        return scaleX == scaleY && scaleX is >= 1 and <= 8 ? scaleX : null;
    }

    private SKBitmap InferTile(
        InferenceSession session,
        ModelIo io,
        SKBitmap tile,
        out int modelInputWidth,
        out int modelInputHeight)
    {
        SKBitmap? padded = null;
        modelInputWidth = tile.Width;
        modelInputHeight = tile.Height;

        try
        {
            SKBitmap modelInput = tile;
            int fixedWidth = _options.FixedInputWidth > 0
                ? _options.FixedInputWidth
                : io.StaticInputWidth;
            int fixedHeight = _options.FixedInputHeight > 0
                ? _options.FixedInputHeight
                : io.StaticInputHeight;
            if (fixedWidth > 0 && fixedHeight > 0 &&
                (tile.Width != fixedWidth || tile.Height != fixedHeight))
            {
                padded = PadTile(tile, fixedWidth, fixedHeight);
                modelInput = padded;
            }

            modelInputWidth = modelInput.Width;
            modelInputHeight = modelInput.Height;

            DenseTensor<float> tensor = TensorUtils.ToTensor(
                modelInput, _options.InputMinusOneToOne, CancellationToken.None);
            if (io.InputRank == 3)
            {
                // 去掉批维度，匹配 [C,H,W] 模型
                tensor = new DenseTensor<float>(
                    tensor.Buffer, new[] { 3, modelInputHeight, modelInputWidth });
            }

            NamedOnnxValue inputValue = NamedOnnxValue.CreateFromTensor(io.InputName, tensor);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                session.Run(new[] { inputValue }, new[] { io.OutputName });

            if (results.Count == 0)
            {
                throw new OnnxRunnerException("模型推理未返回任何输出。");
            }

            Tensor<float>? outputTensor = results[0].AsTensor<float>();
            if (outputTensor is null)
            {
                throw new OnnxRunnerException("模型输出无法转换为 float32 张量。");
            }

            return TensorUtils.ToBitmap(outputTensor, _options.OutputMinusOneToOne);
        }
        catch (OnnxRunnerException)
        {
            throw;
        }
        catch (OnnxRuntimeException ex)
        {
            throw new OnnxRunnerException(
                $"模型推理失败（{Path.GetFileName(_modelPath)}）：{ex.Message}。" +
                "若使用 CUDA，请检查显卡驱动与 CUDA/cuDNN 运行库，或改用 CPU 模型（int8）。",
                ex);
        }
        finally
        {
            padded?.Dispose();
        }
    }

    private static SKBitmap PadTile(SKBitmap tile, int targetWidth, int targetHeight)
    {
        if (tile.Width > targetWidth || tile.Height > targetHeight)
        {
            throw new OnnxRunnerException(
                $"分块尺寸 {tile.Width}×{tile.Height} 大于模型固定输入 {targetWidth}×{targetHeight}，" +
                "请减小分块尺寸或重叠后重试。");
        }

        var info = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        var padded = new SKBitmap(info);
        try
        {
            using (var canvas = new SKCanvas(padded))
            using (var paint = new SKPaint())
            {
                canvas.Clear(SKColors.Black);
                canvas.DrawBitmap(tile, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), paint);
                canvas.Flush();
            }

            return padded;
        }
        catch
        {
            padded.Dispose();
            throw;
        }
    }

    private static SKBitmap CropBitmap(SKBitmap source, TileRect rect)
    {
        if (rect.X < 0 || rect.Y < 0 ||
            rect.X + rect.Width > source.Width || rect.Y + rect.Height > source.Height)
        {
            throw new OnnxRunnerException("内部错误：分块区域越界。");
        }

        var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var dest = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(dest);
            using var paint = new SKPaint();
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
            canvas.DrawBitmap(
                source,
                new SKRect(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height),
                new SKRect(0, 0, rect.Width, rect.Height),
                sampling,
                paint);
            canvas.Flush();
            return dest;
        }
        catch
        {
            dest.Dispose();
            throw;
        }
    }

    private void ValidateOutputSize(int inputWidth, int inputHeight, int scale)
    {
        long outputWidth = (long)inputWidth * scale;
        long outputHeight = (long)inputHeight * scale;

        if (outputWidth <= 0 || outputHeight <= 0 ||
            outputWidth > _options.MaxDimension || outputHeight > _options.MaxDimension)
        {
            throw new OnnxRunnerException(
                $"输出尺寸超出上限（{outputWidth}×{outputHeight}，单边上限 {_options.MaxDimension}）。" +
                "请先缩小原图或降低放大倍率。");
        }

        long pixels = outputWidth * outputHeight;
        if (pixels > _options.MaxOutputPixels)
        {
            throw new OnnxRunnerException(
                $"输出像素过多（{outputWidth}×{outputHeight} = {pixels:N0}，上限 {_options.MaxOutputPixels:N0}）。" +
                "请先缩小原图或降低放大倍率（例如 4x 模型输出 2x）。");
        }
    }

    private static byte[] AllocateOutputBuffer(int width, int height)
    {
        long byteCount = (long)width * height * 4;
        if (byteCount > Array.MaxLength)
        {
            throw new OnnxRunnerException(
                $"输出图像数据过大（{byteCount:N0} 字节），无法分配内存。请降低倍率或先缩小原图。");
        }

        try
        {
            return new byte[(int)byteCount];
        }
        catch (OutOfMemoryException ex)
        {
            throw new OnnxRunnerException("输出图像内存分配失败，请降低倍率或先缩小原图。", ex);
        }
    }

    private static void ReportProgress(IProgress<double>? progress, double value)
    {
        try
        {
            progress?.Report(Math.Clamp(value, 0, 1));
        }
        catch
        {
            // UI 进度回调异常不得中断推理
        }
    }

    private static void ValidateOptions(OnnxRunnerOptions options)
    {
        if (options.CudaDeviceId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "CudaDeviceId 不能为负。");
        }

        if (options.TileSize is < 32 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TileSize 必须位于 32..4096。");
        }

        if (options.TileOverlap < 0 || (long)options.TileOverlap * 2 >= options.TileSize)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TileOverlap 必须 ≥0 且小于 TileSize 的一半。");
        }

        if ((options.FixedInputWidth > 0) != (options.FixedInputHeight > 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "FixedInputWidth 与 FixedInputHeight 必须同时设置或同时为 0。");
        }

        bool fixedWidthInvalid = options.FixedInputWidth != 0 &&
                                 (options.FixedInputWidth < 32 || options.FixedInputWidth > 4096);
        bool fixedHeightInvalid = options.FixedInputHeight != 0 &&
                                  (options.FixedInputHeight < 32 || options.FixedInputHeight > 4096);
        if (fixedWidthInvalid || fixedHeightInvalid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "固定输入边长必须位于 32..4096。");
        }

        if (options.ExpectedScale is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ExpectedScale 必须位于 1..8。");
        }

        if (options.IntraOpThreads < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "IntraOpThreads 不能为负。");
        }

        if (options.MaxInputPixels is <= 0 or > 400_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInputPixels 必须位于 1..4 亿。");
        }

        if (options.MaxOutputPixels is <= 0 or > 400_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxOutputPixels 必须位于 1..4 亿。");
        }

        if (options.MaxDimension is < 256 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDimension 必须位于 256..65535。");
        }

        if (options.MaxScale is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxScale 必须位于 1..16。");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class CachedSession
    {
        public required InferenceSession Session { get; init; }

        public required bool CudaActive { get; init; }

        public string? FallbackReason { get; init; }

        public int RefCount { get; set; }
    }

    private sealed record ModelIo(
        string InputName,
        string OutputName,
        int InputRank,
        int StaticInputWidth,
        int StaticInputHeight,
        int StaticOutputWidth,
        int StaticOutputHeight,
        int[] InputDimensions,
        int[] OutputDimensions);
}

/// <summary>分块矩形（输入像素坐标）。</summary>
internal readonly record struct TileRect(int X, int Y, int Width, int Height);

/// <summary>一个分块：Core 为最终采用的中心区域，Expanded 为带 overlap 的实际推理区域。</summary>
internal readonly record struct Tile(TileRect Core, TileRect Expanded);

/// <summary>
/// 分块计划：核心区域按 step = tileSize - 2×overlap 前进，四周扩展 overlap 作为上下文。
/// 边缘块自动裁剪到图像内。该算法与 Android / 文档中的 tile + overlap 约定一致。
/// </summary>
internal static class TilePlanner
{
    public static List<Tile> Build(int width, int height, int tileSize, int overlap)
    {
        int step = tileSize - 2 * overlap;
        if (step <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overlap), "重叠过大，导致分块步长非正。");
        }

        var tiles = new List<Tile>();
        for (int coreY = 0; coreY < height; coreY += step)
        {
            int coreHeight = Math.Min(step, height - coreY);
            for (int coreX = 0; coreX < width; coreX += step)
            {
                int coreWidth = Math.Min(step, width - coreX);

                int expandedX = Math.Max(0, coreX - overlap);
                int expandedY = Math.Max(0, coreY - overlap);
                int expandedRight = Math.Min(width, coreX + coreWidth + overlap);
                int expandedBottom = Math.Min(height, coreY + coreHeight + overlap);

                var core = new TileRect(coreX, coreY, coreWidth, coreHeight);
                var expanded = new TileRect(
                    expandedX,
                    expandedY,
                    expandedRight - expandedX,
                    expandedBottom - expandedY);
                tiles.Add(new Tile(core, expanded));
            }
        }

        return tiles;
    }
}
