using LumaCraft.Core.Ffmpeg;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>FFmpeg 参数构建、进度解析、定位优先级与路径校验（不实际启动 ffmpeg）。</summary>
public sealed class FfmpegTests
{
    private static string CreateFakeExe(string directory, string content = "fake")
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FfmpegService.ExecutableName);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void BuildFrameExtraction_ChineseAndSpacePaths_StaySingleArguments()
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "输入 视频.mp4");
        File.WriteAllBytes(input, [1, 2, 3]);
        string outputDirectory = Path.Combine(temp.Path, "输出 帧");

        IReadOnlyList<string> args = FfmpegArgumentBuilder.BuildFrameExtraction(new FfmpegFrameOptions
        {
            InputPath = input,
            OutputDirectory = outputDirectory,
            FileNamePattern = "帧_%04d",
            Format = FrameImageFormat.Jpeg,
            Fps = 2,
            StartSeconds = 1.5,
            DurationSeconds = 3,
            Width = 320,
            JpegQuality = 3
        });

        Assert.Contains(Path.GetFullPath(input), args);
        Assert.Contains(Path.GetFullPath(Path.Combine(outputDirectory, "帧_%04d.jpg")), args);
        Assert.Contains("-progress", args);
        Assert.Contains("pipe:1", args);
        Assert.Contains("-vf", args);
        string filter = args[args.ToList().IndexOf("-vf") + 1];
        Assert.Contains("fps=2", filter);
        Assert.Contains("scale=320:-2", filter);
        Assert.Contains("-ss", args);
        Assert.Contains("1.5", args);
        Assert.Contains("-t", args);
        Assert.Contains("3", args);
        Assert.DoesNotContain(args, static a => a.Contains('"'));
    }

    [Fact]
    public void BuildFrameExtraction_DefaultsToPngAndAutoPattern()
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "clip.mkv");
        File.WriteAllBytes(input, [1]);
        string output = Path.Combine(temp.Path, "frames");

        IReadOnlyList<string> args = FfmpegArgumentBuilder.BuildFrameExtraction(new FfmpegFrameOptions
        {
            InputPath = input,
            OutputDirectory = output,
            FileNamePattern = "frame"
        });

        Assert.Contains(Path.GetFullPath(Path.Combine(output, "frame_%06d.png")), args);
        Assert.Contains("png", args);
    }

    [Fact]
    public void BuildTranscode_H265Mp4_HasExpectedArguments()
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "视频 空格.mp4");
        File.WriteAllBytes(input, [1]);
        string output = Path.Combine(temp.Path, "输出 dir", "结果.mp4");

        IReadOnlyList<string> args = FfmpegArgumentBuilder.BuildTranscode(new FfmpegTranscodeOptions
        {
            InputPath = input,
            OutputPath = output,
            Container = VideoContainer.Mp4,
            Codec = VideoCodec.H265,
            Crf = 28,
            Preset = "slow"
        });

        Assert.Contains("libx265", args);
        Assert.Contains("28", args);
        Assert.Contains("slow", args);
        Assert.Contains("hvc1", args);
        Assert.Contains("+faststart", args);
        Assert.Contains(Path.GetFullPath(output), args);
        Assert.Contains(Path.GetFullPath(input), args);
    }

    [Fact]
    public void BuildTranscode_Webm_UsesVp9AndOpus()
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "clip.mp4");
        File.WriteAllBytes(input, [1]);
        string output = Path.Combine(temp.Path, "clip.webm");

        IReadOnlyList<string> args = FfmpegArgumentBuilder.BuildTranscode(new FfmpegTranscodeOptions
        {
            InputPath = input,
            OutputPath = output,
            Container = VideoContainer.Webm,
            Codec = VideoCodec.H264,
            Crf = 32
        });

        Assert.Contains("libvpx-vp9", args);
        Assert.Contains("libopus", args);
        Assert.DoesNotContain("libx264", args);
        Assert.DoesNotContain("libx265", args);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("missing")]
    [InlineData("extension")]
    [InlineData("preset")]
    public void BuildTranscode_InvalidInputs_Throw(string scenario)
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "clip.mp4");
        File.WriteAllBytes(input, [1]);

        var options = new FfmpegTranscodeOptions
        {
            InputPath = input,
            OutputPath = Path.Combine(temp.Path, "out.mp4"),
            Container = VideoContainer.Mp4
        };

        switch (scenario)
        {
            case "same":
                options = new FfmpegTranscodeOptions
                {
                    InputPath = input,
                    OutputPath = input,
                    Container = VideoContainer.Mp4
                };
                break;
            case "missing":
                options = new FfmpegTranscodeOptions
                {
                    InputPath = Path.Combine(temp.Path, "missing.mp4"),
                    OutputPath = Path.Combine(temp.Path, "out.mp4"),
                    Container = VideoContainer.Mp4
                };
                break;
            case "extension":
                options = new FfmpegTranscodeOptions
                {
                    InputPath = input,
                    OutputPath = Path.Combine(temp.Path, "out.webm"),
                    Container = VideoContainer.Mp4
                };
                break;
            case "preset":
                options = new FfmpegTranscodeOptions
                {
                    InputPath = input,
                    OutputPath = Path.Combine(temp.Path, "out.mp4"),
                    Container = VideoContainer.Mp4,
                    Preset = "turbo"
                };
                break;
        }

        Assert.Throws<FfmpegException>(() => FfmpegArgumentBuilder.BuildTranscode(options));
    }

    [Fact]
    public void BuildFrameExtraction_RelativeOutputDirectory_Throws()
    {
        using var temp = new TempDirectory();
        string input = Path.Combine(temp.Path, "clip.mp4");
        File.WriteAllBytes(input, [1]);

        Assert.Throws<FfmpegException>(() => FfmpegArgumentBuilder.BuildFrameExtraction(new FfmpegFrameOptions
        {
            InputPath = input,
            OutputDirectory = "relative/frames"
        }));
    }

    [Fact]
    public void ProgressParser_ParsesFieldsAndPercent()
    {
        var parser = new FfmpegProgressParser(10);

        Assert.Null(parser.FeedLine("frame=42"));
        Assert.Null(parser.FeedLine("fps=25.5"));
        Assert.Null(parser.FeedLine("out_time_us=2500000"));
        Assert.Null(parser.FeedLine("total_size=12345"));
        Assert.Null(parser.FeedLine("speed=1.5x"));

        FfmpegProgressSnapshot? snapshot = parser.FeedLine("progress=continue");
        Assert.NotNull(snapshot);
        Assert.Equal(42, snapshot.Frame);
        Assert.Equal(25.5, snapshot.Fps!.Value, 3);
        Assert.Equal(TimeSpan.FromSeconds(2.5), snapshot.OutTime);
        Assert.Equal(12345, snapshot.TotalSizeBytes);
        Assert.Equal(1.5, snapshot.Speed!.Value, 3);
        Assert.Equal(0.25, snapshot.Percent!.Value, 3);
        Assert.False(snapshot.IsCompleted);

        FfmpegProgressSnapshot? end = parser.FeedLine("progress=end");
        Assert.NotNull(end);
        Assert.True(end.IsCompleted);
        Assert.Equal(1, end.Percent!.Value, 3);
    }

    [Fact]
    public void ProgressParser_OutTimeStringAndGarbage()
    {
        var parser = new FfmpegProgressParser(20);
        Assert.Null(parser.FeedLine("not a progress line"));
        Assert.Null(parser.FeedLine("=missing-key"));
        Assert.Null(parser.FeedLine("out_time=00:00:05.500000"));

        FfmpegProgressSnapshot? snapshot = parser.FeedLine("progress=continue");
        Assert.NotNull(snapshot);
        Assert.Equal(TimeSpan.FromSeconds(5.5), snapshot.OutTime);
        Assert.Equal(0.275, snapshot.Percent!.Value, 3);
    }

    [Fact]
    public void Locator_PrefersConfiguredThenPathThenLocalTools()
    {
        using var temp = new TempDirectory();
        string configuredDir = Path.Combine(temp.Path, "configured");
        string pathDir = Path.Combine(temp.Path, "path");
        string toolsDir = Path.Combine(temp.Path, "tools");
        string configuredExe = CreateFakeExe(configuredDir, "configured");
        string pathExe = CreateFakeExe(pathDir, "path");
        string toolsExe = CreateFakeExe(toolsDir, "tools");

        var locator = new FfmpegLocator(configuredDir, toolsDir, pathDir);
        FfmpegLocationResult result = locator.Locate();
        Assert.True(result.Usable);
        Assert.Equal(FfmpegLocationSource.Configured, result.Source);
        Assert.Equal(Path.GetFullPath(configuredExe), result.ExecutablePath);

        var pathOnly = new FfmpegLocator(string.Empty, toolsDir, pathDir);
        FfmpegLocationResult fromPath = pathOnly.Locate();
        Assert.Equal(FfmpegLocationSource.PathEnvironment, fromPath.Source);
        Assert.Equal(Path.GetFullPath(pathExe), fromPath.ExecutablePath);

        var toolsOnly = new FfmpegLocator(string.Empty, toolsDir, string.Empty);
        FfmpegLocationResult fromTools = toolsOnly.Locate();
        Assert.Equal(FfmpegLocationSource.LocalTools, fromTools.Source);
        Assert.Equal(Path.GetFullPath(toolsExe), fromTools.ExecutablePath);
    }

    [Fact]
    public void Locator_Missing_ReturnsGuidanceAndConfiguredError()
    {
        using var temp = new TempDirectory();
        string toolsDir = Path.Combine(temp.Path, "tools");
        string configuredMissing = Path.Combine(temp.Path, "no-such", "ffmpeg.exe");

        var locator = new FfmpegLocator(configuredMissing, toolsDir, string.Empty);
        FfmpegLocationResult result = locator.Locate();

        Assert.False(result.Found);
        Assert.Equal(FfmpegLocationSource.NotFound, result.Source);
        Assert.False(string.IsNullOrWhiteSpace(result.Guidance));
        Assert.Contains("设置中的 FFmpeg 路径不可用", result.Error);
    }

    [Fact]
    public void Locator_ConfiguredExeFile_IsAccepted()
    {
        using var temp = new TempDirectory();
        string exe = CreateFakeExe(Path.Combine(temp.Path, "bin"));
        var locator = new FfmpegLocator(exe, Path.Combine(temp.Path, "tools"), string.Empty);

        FfmpegLocationResult result = locator.Locate();

        Assert.True(result.Found);
        Assert.Equal(FfmpegLocationSource.Configured, result.Source);
    }

    [Fact]
    public void ArgumentBuilder_Display_QuotesSpacesButIsOnlyForLogs()
    {
        string display = FfmpegArgumentBuilder.FormatForLog(["ffmpeg", "-i", @"C:\中文 目录\视频.mp4"]);

        Assert.Contains("\"C:\\中文 目录\\视频.mp4\"", display);
    }
}
