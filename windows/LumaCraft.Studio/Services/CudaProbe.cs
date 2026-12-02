using System.Diagnostics;

namespace LumaCraft.Studio.Services;

/// <summary>CUDA 探测结果。</summary>
public sealed record CudaProbeResult(bool Detected, string Summary);

/// <summary>
/// CUDA 可用性探测（仅探测 NVIDIA 驱动是否就绪）。
///
/// 为什么只查 nvidia-smi：ONNX Runtime 的 CUDA EP 能否真正创建取决于驱动、CUDA/cuDNN
/// 运行库与显卡算力，无法在不加载模型的前提下可靠判断。因此这里明确标注为“驱动探测”，
/// 真正的执行提供程序由 OnnxRunner 在会话创建时尝试 CUDA 并自动回退 CPU。
/// 本方法带超时，探测失败一律降级为 CPU 提示，绝不阻塞 UI。
/// </summary>
public static class CudaProbe
{
    public static async Task<CudaProbeResult> DetectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--query-gpu=name,driver_version,memory.total");
            startInfo.ArgumentList.Add("--format=csv,noheader");

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return new CudaProbeResult(false, "未检测到 NVIDIA 驱动（将使用 CPU 推理）");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            string output = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                return new CudaProbeResult(false, "NVIDIA 驱动探测超时（将使用 CPU 推理）");
            }

            if (process.ExitCode != 0)
            {
                return new CudaProbeResult(false, "未检测到可用的 NVIDIA 驱动（将使用 CPU 推理）");
            }

            string line = output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;

            return line.Length > 0
                ? new CudaProbeResult(true, $"NVIDIA 驱动已就绪：{line}（推理时优先 CUDA，失败自动回退 CPU）")
                : new CudaProbeResult(false, "未检测到 NVIDIA 显卡（将使用 CPU 推理）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"CUDA 驱动探测失败：{ex.Message}");
            return new CudaProbeResult(false, "未检测到 NVIDIA 驱动（将使用 CPU 推理）");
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 进程已退出或无权结束，忽略
        }
    }
}
