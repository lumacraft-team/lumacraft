using System.Runtime.InteropServices;

namespace LumaCraft.Core.Inference;

/// <summary>
/// 查找并注册 CUDA / cuDNN 运行库目录。
///
/// ONNX Runtime 的 CUDA provider 通过 Windows LoadLibrary 查找 cuDNN/cuBLAS；
/// 这些库不一定在 PATH 中。这里按“显式覆盖 → 用户运行库 → 便携目录 → CUDA_PATH →
/// 系统 cuDNN 安装”的顺序收集目录，并把它们前置到进程 PATH，重启后不影响系统。
/// </summary>
public static class CudaRuntimeLocator
{
    private static readonly object Sync = new();
    private static int _initialized;
    private static IReadOnlyList<string> _directories = Array.Empty<string>();

    /// <summary>收集并注册搜索目录；可重复调用。</summary>
    public static IReadOnlyList<string> PrepareProcessSearchPath()
    {
        lock (Sync)
        {
            if (_initialized != 0)
            {
                return _directories;
            }

            var candidates = new List<string>();
            void Add(string? directory)
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                {
                    return;
                }

                string full;
                try
                {
                    full = Path.GetFullPath(directory);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return;
                }

                if (!candidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(full);
                }
            }

            // 1. 显式覆盖：LUMACRAFT_CUDA_DIR 可指向 bin 或安装根目录，支持分号分隔多个。
            foreach (string part in (Environment.GetEnvironmentVariable("LUMACRAFT_CUDA_DIR") ?? string.Empty)
                         .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                Add(part);
                Add(Path.Combine(part, "bin"));
                Add(Path.Combine(part, "cuda", "bin"));
            }

            // 2. 用户运行库（安装脚本下载到此处，不随主安装包分发）。
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Add(Path.Combine(local, "LumaCraft", "runtime", "cuda", "bin"));
            Add(Path.Combine(local, "LumaCraft", "runtime", "cuda"));

            // 3. 便携版：程序目录旁的 cuda\bin。
            Add(Path.Combine(AppContext.BaseDirectory, "cuda", "bin"));
            Add(Path.Combine(AppContext.BaseDirectory, "cuda"));

            // 4. CUDA Toolkit。
            string cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH") ?? string.Empty;
            Add(Path.Combine(cudaPath, "bin"));
            Add(Path.Combine(cudaPath, "bin", "x64"));

            // 5. NVIDIA 官方 cuDNN 安装目录（v9.x 的 bin 或 bin\13.0\x64）。
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string cudnnRoot = Path.Combine(programFiles, "NVIDIA", "CUDNN");
            try
            {
                if (Directory.Exists(cudnnRoot))
                {
                    foreach (string versionDir in Directory.EnumerateDirectories(cudnnRoot, "v9*"))
                    {
                        Add(Path.Combine(versionDir, "bin"));
                        Add(Path.Combine(versionDir, "bin", "13.0", "x64"));
                        Add(Path.Combine(versionDir, "bin", "12.9", "x64"));

                        try
                        {
                            foreach (string dll in Directory.EnumerateFiles(
                                         versionDir, "cudnn64_9.dll", SearchOption.AllDirectories))
                            {
                                Add(Path.GetDirectoryName(dll));
                                break;
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // 无权限扫描的目录直接跳过。
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Program Files 不可读时忽略。
            }

            if (candidates.Count > 0)
            {
                string existing = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                Environment.SetEnvironmentVariable(
                    "PATH",
                    string.Join(';', candidates) + ";" + existing,
                    EnvironmentVariableTarget.Process);
            }

            _directories = candidates;
            _initialized = 1;
            return _directories;
        }
    }
}
