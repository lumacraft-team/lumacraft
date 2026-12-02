using System.Runtime.InteropServices;

namespace LumaCraft.Core.Inference;

/// <summary>
/// CUDA Execution Provider 的运行库预检。
///
/// ONNX Runtime 在创建 CUDA 会话时只加载 provider DLL，并不会立即加载 cuDNN；
/// 直到第一个 Conv 节点才调用 cuDNN。缺少 cuDNN 时会出现“会话创建成功、
/// 推理时才失败”的假象（DescribeModel 也会误报 CUDA 可用）。
/// 这里在创建会话前探测关键 DLL，缺失就直接回退 CPU，避免运行期才抛错。
/// </summary>
public static class CudaRuntimeProbe
{
    private static readonly string[] CudnnCandidates = ["cudnn64_9.dll"];

    private static readonly string[] CublasCandidates =
    [
        "cublasLt64_13.dll",
        "cublasLt64_12.dll",
        "cublas64_13.dll",
        "cublas64_12.dll"
    ];

    /// <summary>返回不可用原因；为空表示关键运行库可加载。</summary>
    public static string? DetectIssue()
    {
        // 先注册用户运行库/便携目录/CUDA_PATH，再探测；否则放在
        // %LOCALAPPDATA%\LumaCraft\runtime\cuda\bin 的 cuDNN 不会被 LoadLibrary 找到。
        CudaRuntimeLocator.PrepareProcessSearchPath();

        if (!CanLoadAny(CudnnCandidates))
        {
            return "未找到 cuDNN 9（cudnn64_9.dll），CUDA 推理不可用；已回退 CPU。" +
                   "可运行 windows/scripts/install-cuda-runtime.ps1 下载匹配的 cuDNN 9，" +
                   "或把 cuDNN 的 bin 目录加入 LUMACRAFT_CUDA_DIR / PATH。";
        }

        if (!CanLoadAny(CublasCandidates))
        {
            return "未找到 CUDA cuBLAS（cublasLt64_13/12.dll），CUDA 推理不可用；已回退 CPU。";
        }

        return null;
    }

    private static bool CanLoadAny(string[] names)
    {
        foreach (string name in names)
        {
            if (NativeLibrary.TryLoad(name, out IntPtr handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
        }

        return false;
    }
}
