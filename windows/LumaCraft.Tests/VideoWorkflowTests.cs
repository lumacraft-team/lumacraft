using System.Diagnostics;
using System.Text.Json;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Video;
using LumaCraft.Core.Workflow;
using Xunit;

namespace LumaCraft.Tests;

public sealed class VideoWorkflowTests
{
    private static string? FindFfmpeg()
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(entry.Trim().Trim('"'), "ffmpeg.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string CreateTestVideo(TempDirectory temp, string ffmpeg)
    {
        string output = Path.Combine(temp.Path, "input.mp4");
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        string[] args =
        [
            "-hide_banner", "-y",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=10:duration=1",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest", output
        ];
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 ffmpeg");
        process.WaitForExit(60_000);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"测试视频生成失败：{process.StandardError.ReadToEnd()}");
        }

        return output;
    }

    [Fact]
    public async Task Processor_AppliesNodesPerStageAndReusesFrames()
    {
        string? ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            return;
        }

        using var temp = new TempDirectory();
        string input = CreateTestVideo(temp, ffmpeg);
        string output = Path.Combine(temp.Path, "output.mp4");
        var service = new FfmpegService(ffmpeg);

        const string json = """
            {
              "name": "视频测试",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"lut","type":"lut","params":{"lut":"film","strength":0.5}},
                {"id":"curves","type":"curves","params":{"luma":"0,0;0.5,0.55;1,1"}},
                {"id":"save","type":"save","params":{}}
              ],
              "edges": [["load","lut"],["lut","curves"],["curves","save"]]
            }
            """;

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var logs = new List<string>();
        var processor = new VideoWorkflowProcessor(registry, service);
        VideoProcessingResult result = await processor.ProcessAsync(
            graph,
            input,
            output,
            new WorkflowServices(),
            new VideoProcessingOptions
            {
                Fps = 10,
                Width = 160,
                MaxParallelFrames = 2,
                Preset = "ultrafast",
                Crf = 28
            },
            log: message => logs.Add(message));

        Assert.True(File.Exists(output));
        Assert.Equal(2, result.ProcessedNodes);
        VideoSourceInfo info = await VideoProbe.ProbeAsync(ffmpeg, output);
        Assert.Equal(160, info.Width);
        Assert.Equal(120, info.Height);
        Assert.True(info.HasAudio);
        Assert.Contains(logs, message => message.Contains("并行", StringComparison.Ordinal));
    }
}
