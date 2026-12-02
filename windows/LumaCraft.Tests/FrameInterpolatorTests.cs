using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Gpu;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Video;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>视频补帧管线：帧数/帧率/填充、GPU 门控、失败回退、取消/超时与临时文件清理。</summary>
public sealed class FrameInterpolatorTests
{
    private sealed class FakeExtractor : IVideoFrameExtractor
    {
        public SourceVideoInfo Info { get; set; } = new(8, 8, 30, 1, 30);

        public int FrameCount { get; set; } = 3;

        public Exception? ProbeError { get; set; }

        public Exception? ExtractError { get; set; }

        public int ProbeCalls { get; private set; }

        public int ExtractCalls { get; private set; }

        public FrameExtractionRequest? LastRequest { get; private set; }

        public Task<SourceVideoInfo> ProbeAsync(string inputPath, CancellationToken cancellationToken)
        {
            ProbeCalls++;
            return ProbeError is null
                ? Task.FromResult(Info)
                : Task.FromException<SourceVideoInfo>(ProbeError);
        }

        public Task<IReadOnlyList<string>> ExtractAsync(
            FrameExtractionRequest request,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            ExtractCalls++;
            LastRequest = request;
            if (ExtractError is not null)
            {
                return Task.FromException<IReadOnlyList<string>>(ExtractError);
            }

            Directory.CreateDirectory(request.OutputDirectory);
            var files = new List<string>(FrameCount);
            for (int i = 0; i < FrameCount; i++)
            {
                using SKBitmap bitmap = TestData.CreateTinyBitmap(8, 8);
                string path = Path.Combine(request.OutputDirectory, $"frame_{i:D6}.png");
                SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png);
                files.Add(path);
            }

            progress?.Report(1.0);
            return Task.FromResult<IReadOnlyList<string>>(files);
        }
    }

    private sealed class FakeGeneratorFactory : IRifeFrameGeneratorFactory
    {
        public List<double> Timesteps { get; } = [];

        public int CreateCalls { get; private set; }

        public bool ThrowOnGenerate { get; set; }

        public bool WaitUntilCancelled { get; set; }

        public IRifeFrameGenerator Create(string modelPath, bool preferCuda)
        {
            CreateCalls++;
            return new FakeGenerator(this);
        }

        private sealed class FakeGenerator : IRifeFrameGenerator
        {
            private readonly FakeGeneratorFactory _factory;

            public FakeGenerator(FakeGeneratorFactory factory)
            {
                _factory = factory;
            }

            public bool CudaActive => false;

            public string? FallbackReason => null;

            public async Task<SKBitmap> GenerateAsync(
                SKBitmap first,
                SKBitmap second,
                double timestep,
                CancellationToken cancellationToken)
            {
                _factory.Timesteps.Add(timestep);
                if (_factory.ThrowOnGenerate)
                {
                    throw new FrameInterpolationException("模拟推理失败");
                }

                if (_factory.WaitUntilCancelled)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return TestData.CreateTinyBitmap(first.Width, first.Height);
            }

            public void Dispose()
            {
            }
        }
    }

    private sealed class FakeEncoder : IVideoFrameEncoder
    {
        public FrameEncodeRequest? LastRequest { get; private set; }

        public bool ThrowOnEncode { get; set; }

        public bool CreateOutput { get; set; } = true;

        public Task EncodeAsync(
            FrameEncodeRequest request,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (ThrowOnEncode)
            {
                return Task.FromException(new FfmpegException("模拟编码失败"));
            }

            if (CreateOutput)
            {
                File.WriteAllBytes(request.OutputPath, [1, 2, 3, 4]);
            }

            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private static FrameInterpolationRequest CreateRequest(
        TempDirectory temp,
        int multiplier = 2,
        GpuTier tier = GpuTier.Rtx40,
        bool allowUnsupportedGpu = false,
        bool sourceFpsProvided = true,
        bool createModel = true)
    {
        string input = Path.Combine(temp.Path, "输入 视频.mp4");
        File.WriteAllBytes(input, [1, 2, 3]);

        string model = Path.Combine(temp.Path, "rife-v425-lite.onnx");
        if (createModel && !File.Exists(model))
        {
            File.WriteAllBytes(model, [1, 2, 3]);
        }

        return new FrameInterpolationRequest
        {
            InputPath = input,
            OutputPath = Path.Combine(temp.Path, "输出 目录", "out.mp4"),
            ModelPath = model,
            Multiplier = multiplier,
            SourceFps = sourceFpsProvided ? 30 : null,
            GpuTier = tier,
            AllowUnsupportedGpu = allowUnsupportedGpu,
            TemporaryDirectory = Path.Combine(temp.Path, "work"),
            OverwriteExisting = true
        };
    }

    private static FrameInterpolator CreateInterpolator(
        FakeExtractor extractor,
        FakeGeneratorFactory generator,
        FakeEncoder encoder,
        FrameInterpolatorOptions? options = null)
    {
        return new FrameInterpolator(extractor, encoder, generator, options);
    }

    [Fact]
    public async Task ProbeAsync_MissingFfmpeg_ThrowsFfmpegNotFoundException()
    {
        using var temp = new TempDirectory();
        string missingFfmpeg = Path.Combine(temp.Path, "missing-ffmpeg.exe");

        await Assert.ThrowsAsync<FfmpegNotFoundException>(() =>
            FrameInterpolator.ProbeAsync(missingFfmpeg, Path.Combine(temp.Path, "input.mp4")));
    }

    [Fact]
    public async Task ProbeAsync_EmptyInputPath_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            FrameInterpolator.ProbeAsync("ffmpeg.exe", string.Empty));
    }

    [Fact]
    public async Task InterpolateAsync_2x_WritesExpectedFrameCountAndTargetFps()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 3 };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(CreateRequest(temp));

        Assert.True(result.Success, result.Error);
        Assert.Equal(5, result.OutputFrameCount); // 3 帧 × 2x → 5 帧
        Assert.Equal(30, result.SourceFps, 3);
        Assert.Equal(60, result.TargetFps, 3);
        Assert.True(File.Exists(result.OutputPath));
        Assert.NotNull(encoder.LastRequest);
        Assert.Equal(60, encoder.LastRequest!.FrameRate, 3);
        Assert.Equal(5, encoder.LastRequest.FrameCount);
        Assert.Equal(2, generator.Timesteps.Count);
        Assert.All(generator.Timesteps, static t => Assert.Equal(0.5, t, 6));
        Assert.Empty(Directory.GetDirectories(
            Path.Combine(temp.Path, "work"), "interpolate-*"));
    }

    [Fact]
    public async Task InterpolateAsync_4x_UsesQuarterTimesteps()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 2 };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(
            CreateRequest(temp, multiplier: 4));

        Assert.True(result.Success, result.Error);
        Assert.Equal(5, result.OutputFrameCount); // 1 + (2-1)*4
        Assert.Equal(120, result.TargetFps, 3);
        Assert.Equal(new[] { 0.25, 0.5, 0.75 }, generator.Timesteps);
        Assert.Equal(120, encoder.LastRequest!.FrameRate, 3);
    }

    [Fact]
    public async Task InterpolateAsync_Below40Series_IsDisabledByDefault()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor();
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(
            CreateRequest(temp, tier: GpuTier.Rtx30));

        Assert.False(result.Success);
        Assert.True(result.FallbackToOriginal);
        Assert.Contains("40 系", result.Error);
        Assert.Equal(0, extractor.ExtractCalls);
        Assert.Equal(0, generator.CreateCalls);
        Assert.Null(encoder.LastRequest);
    }

    [Fact]
    public async Task InterpolateAsync_Below40SeriesWithManualAllow_Proceeds()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 2 };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(
            CreateRequest(temp, tier: GpuTier.Rtx30, allowUnsupportedGpu: true));

        Assert.True(result.Success, result.Error);
        Assert.Equal(3, result.OutputFrameCount);
    }

    [Fact]
    public async Task InterpolateAsync_MissingModel_ReturnsFallbackBeforeExtraction()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor();
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(
            CreateRequest(temp, createModel: false));

        Assert.False(result.Success);
        Assert.Contains("RIFE 模型不存在", result.Error);
        Assert.Equal(0, extractor.ExtractCalls);
    }

    [Fact]
    public async Task InterpolateAsync_ExtractionFailure_ReturnsFallbackAndCleansTemp()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor
        {
            ExtractError = new FfmpegException("模拟抽帧失败")
        };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(CreateRequest(temp));

        Assert.False(result.Success);
        Assert.Contains("模拟抽帧失败", result.Error);
        Assert.True(result.FallbackToOriginal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(temp.Path, "work"), "interpolate-*"));
        Assert.False(File.Exists(Path.Combine(temp.Path, "输出 目录", "out.mp4")));
    }

    [Fact]
    public async Task InterpolateAsync_EncodingFailure_DoesNotLeaveFinalOutput()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 2 };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder { ThrowOnEncode = true };
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(CreateRequest(temp));

        Assert.False(result.Success);
        Assert.Contains("模拟编码失败", result.Error);
        string outputDirectory = Path.Combine(temp.Path, "输出 目录");
        Assert.False(File.Exists(Path.Combine(outputDirectory, "out.mp4")));
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.part.mp4"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(temp.Path, "work"), "interpolate-*"));
    }

    [Fact]
    public async Task InterpolateAsync_Cancellation_ThrowsAndCleansTemp()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 2 };
        var generator = new FakeGeneratorFactory { WaitUntilCancelled = true };
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.InterpolateAsync(CreateRequest(temp), cancellationToken: cancellation.Token));

        Assert.Empty(Directory.GetDirectories(Path.Combine(temp.Path, "work"), "interpolate-*"));
        Assert.False(File.Exists(Path.Combine(temp.Path, "输出 目录", "out.mp4")));
    }

    [Fact]
    public async Task InterpolateAsync_OverallTimeout_ReturnsTimedOutFallback()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor { FrameCount = 2 };
        var generator = new FakeGeneratorFactory { WaitUntilCancelled = true };
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(
            extractor,
            generator,
            encoder,
            new FrameInterpolatorOptions { OverallTimeout = TimeSpan.FromMilliseconds(200) });

        FrameInterpolationResult result = await pipeline.InterpolateAsync(CreateRequest(temp));

        Assert.False(result.Success);
        Assert.True(result.TimedOut);
        Assert.Contains("超时", result.Error);
        Assert.Empty(Directory.GetDirectories(Path.Combine(temp.Path, "work"), "interpolate-*"));
    }

    [Fact]
    public async Task InterpolateAsync_ProbeUsedWhenSourceFpsMissing()
    {
        using var temp = new TempDirectory();
        var extractor = new FakeExtractor
        {
            FrameCount = 2,
            Info = new SourceVideoInfo(8, 8, 24, 1, 24)
        };
        var generator = new FakeGeneratorFactory();
        var encoder = new FakeEncoder();
        FrameInterpolator pipeline = CreateInterpolator(extractor, generator, encoder);

        FrameInterpolationResult result = await pipeline.InterpolateAsync(
            CreateRequest(temp, sourceFpsProvided: false));

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, extractor.ProbeCalls);
        Assert.Equal(48, result.TargetFps, 3);
    }

    [Fact]
    public async Task InterpolateAsync_InvalidMultiplier_Throws()
    {
        using var temp = new TempDirectory();
        FrameInterpolator pipeline = CreateInterpolator(
            new FakeExtractor(), new FakeGeneratorFactory(), new FakeEncoder());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            pipeline.InterpolateAsync(CreateRequest(temp, multiplier: 3)));
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1088)]
    [InlineData(1280, 720, 1280, 768)]
    [InlineData(64, 64, 64, 64)]
    [InlineData(1, 1, 64, 64)]
    [InlineData(100, 100, 128, 128)]
    public void ComputePaddedSize_RoundsUpTo64(
        int width,
        int height,
        int expectedWidth,
        int expectedHeight)
    {
        (int paddedWidth, int paddedHeight) = FrameInterpolator.ComputePaddedSize(width, height);

        Assert.Equal(expectedWidth, paddedWidth);
        Assert.Equal(expectedHeight, paddedHeight);
    }

    [Fact]
    public void ComputePaddedSize_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameInterpolator.ComputePaddedSize(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameInterpolator.ComputePaddedSize(10, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameInterpolator.ComputePaddedSize(10, 10, 0));
    }

    [Fact]
    public void BuildImageSequenceToVideo_HasFramerateAndEncodingArguments()
    {
        using var temp = new TempDirectory();
        string frames = Path.Combine(temp.Path, "帧 序列");
        Directory.CreateDirectory(frames);
        string output = Path.Combine(temp.Path, "输出 视频.mp4");

        IReadOnlyList<string> args = FfmpegArgumentBuilder.BuildImageSequenceToVideo(
            new FfmpegImageSequenceOptions
            {
                InputDirectory = frames,
                FileNamePattern = "frame_%06d.png",
                OutputPath = output,
                InputFrameRate = 59.94,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.H264,
                Crf = 20,
                Preset = "medium"
            });

        Assert.Contains("-f", args);
        Assert.Contains("image2", args);
        Assert.Contains("-framerate", args);
        int rateIndex = args.ToList().IndexOf("-framerate");
        Assert.Equal("59.94", args[rateIndex + 1]);
        Assert.Contains(Path.GetFullPath(Path.Combine(frames, "frame_%06d.png")), args);
        Assert.Contains("libx264", args);
        Assert.Contains("20", args);
        Assert.Contains("+faststart", args);
        Assert.Contains(Path.GetFullPath(output), args);
    }

    [Theory]
    [InlineData("frame.png", 60, 20, "medium")]
    [InlineData("frame_%06d.png", 500, 20, "medium")]
    [InlineData("frame_%06d.png", 60, 99, "medium")]
    [InlineData("frame_%06d.png", 60, 20, "invalid-preset")]
    public void BuildImageSequenceToVideo_InvalidOptions_Throw(
        string pattern,
        double fps,
        int crf,
        string preset)
    {
        using var temp = new TempDirectory();
        string frames = Path.Combine(temp.Path, "frames");
        Directory.CreateDirectory(frames);

        Assert.Throws<FfmpegException>(() => FfmpegArgumentBuilder.BuildImageSequenceToVideo(
            new FfmpegImageSequenceOptions
            {
                InputDirectory = frames,
                FileNamePattern = pattern,
                OutputPath = Path.Combine(temp.Path, "out.mp4"),
                InputFrameRate = fps,
                Crf = crf,
                Preset = preset
            }));
    }
}
