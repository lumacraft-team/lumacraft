using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LumaCraft.Core.Video;

/// <summary>视频源基本信息（由 ffmpeg -i 的 stderr 解析）。</summary>
public sealed record VideoSourceInfo(
    double DurationSeconds,
    double Fps,
    int Width,
    int Height,
    bool HasAudio);

/// <summary>
/// 用 ffmpeg.exe 探测视频时长/帧率/尺寸/音轨。
/// 不依赖 ffprobe：执行 `ffmpeg -hide_banner -i input`，解析 stderr 后关闭进程。
/// </summary>
public static class VideoProbe
{
    private static readonly Regex DurationPattern = new(
        @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FpsPattern = new(
        @"([0-9]+(?:\.[0-9]+)?)\s*fps",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SizePattern = new(
        @"Video:.*?\s(\d{2,5})x(\d{2,5})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex AudioPattern = new(
        @"Stream #\d+:\d+.*Audio:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static async Task<VideoSourceInfo> ProbeAsync(
        string ffmpegExecutable,
        string inputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegExecutable) || !File.Exists(ffmpegExecutable))
        {
            throw new VideoProcessingException($"FFmpeg 不存在：{ffmpegExecutable}");
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            throw new VideoProcessingException($"视频不存在：{inputPath}");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(Path.GetFullPath(inputPath));

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new VideoProcessingException("无法启动 FFmpeg 探测视频信息。");
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            double duration = 0;
            Match durationMatch = DurationPattern.Match(stderr);
            if (durationMatch.Success)
            {
                int hours = int.Parse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                int minutes = int.Parse(durationMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                double seconds = double.Parse(durationMatch.Groups[3].Value, CultureInfo.InvariantCulture);
                duration = hours * 3600 + minutes * 60 + seconds;
            }

            double fps = 0;
            Match fpsMatch = FpsPattern.Match(stderr);
            if (fpsMatch.Success)
            {
                fps = double.Parse(fpsMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            }

            int width = 0;
            int height = 0;
            Match sizeMatch = SizePattern.Match(stderr);
            if (sizeMatch.Success)
            {
                width = int.Parse(sizeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                height = int.Parse(sizeMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            }

            bool hasAudio = AudioPattern.IsMatch(stderr);
            if (duration <= 0 && fps <= 0 && width <= 0)
            {
                throw new VideoProcessingException(
                    $"无法识别视频信息：{Path.GetFileName(inputPath)}。请确认格式受 FFmpeg 支持。");
            }

            return new VideoSourceInfo(duration, fps, width, height, hasAudio);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (VideoProcessingException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new VideoProcessingException($"探测视频信息失败：{ex.Message}", ex);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // 已退出
        }
    }
}
