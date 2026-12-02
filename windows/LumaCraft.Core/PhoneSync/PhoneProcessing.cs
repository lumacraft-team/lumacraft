namespace LumaCraft.Core.PhoneSync;

/// <summary>电脑端可供手机选择的工作流摘要。</summary>
public sealed record PhoneWorkflowInfo(string Id, string Name, string Description);

/// <summary>一次"手机发送照片 → 电脑工作流处理"任务。</summary>
public sealed record PhoneProcessingRequest(
    string JobId,
    string TransferId,
    string ImagePath,
    string WorkflowId,
    string OutputDirectory);

/// <summary>处理进度（Percent 为 0..100，Stage 供 UI 展示）。</summary>
public sealed record PhoneProcessingProgress(string JobId, double Percent, string Stage);

/// <summary>处理结果：结果文件由宿主持有，服务端负责分片回传。</summary>
public sealed record PhoneProcessingResult(
    string JobId,
    string FilePath,
    string FileName,
    long Size,
    string Sha256);

/// <summary>
/// 电脑处理宿主：列出白名单工作流并执行。P2P 服务端只依赖该接口，
/// 具体实现（Studio）负责加载工作流、替换输入/输出路径并串行化 GPU 任务。
/// </summary>
public interface IPhoneProcessingHost
{
    /// <summary>当前可执行的工作流（id = 文件名去掉 .json）。</summary>
    IReadOnlyList<PhoneWorkflowInfo> ListWorkflows();

    /// <summary>
    /// 执行工作流。实现必须在 <paramref name="cancellationToken"/> 取消时尽快停止；
    /// 失败抛出异常，服务端会转换为 JOB_ERROR。
    /// </summary>
    Task<PhoneProcessingResult> ProcessAsync(
        PhoneProcessingRequest request,
        IProgress<PhoneProcessingProgress>? progress,
        CancellationToken cancellationToken);
}
