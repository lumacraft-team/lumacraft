using SkiaSharp;

namespace LumaCraft.Core.Gpu;

/// <summary>RTX 视频增强效果类型。</summary>
public enum RtxVideoEffect
{
    /// <summary>RTX Video Super Resolution（视频超分）。</summary>
    SuperResolution,

    /// <summary>RTX Video Frame Generation（视频补帧）。</summary>
    FrameGeneration
}

/// <summary>RTX 适配器状态；不可用时 <see cref="Reason"/> 给出中文原因。</summary>
public sealed record RtxVideoAdapterStatus(bool Available, string Reason)
{
    /// <summary>可用的状态。</summary>
    public static RtxVideoAdapterStatus Ready { get; } = new(true, string.Empty);

    /// <summary>构造不可用状态。</summary>
    public static RtxVideoAdapterStatus Unavailable(string reason) => new(false, reason);
}

/// <summary>
/// NVIDIA RTX VFX / VSR 适配接口（可选、不随仓库分发）。
///
/// 产品边界：
/// - NVIDIA Video Effects SDK 及其模型为专有组件，LumaCraft 不打包任何 NVIDIA 二进制或模型；
/// - 默认实现是 <see cref="NoopRtxVideoAdapter"/>，所有操作返回 null 并给出不可用原因；
/// - 如用户自行安装 SDK 并接受 NVIDIA 许可，可提供实现该接口的适配器（例如通过反射加载本地程序集），
///   调用失败时必须返回 null/抛出可读异常，由上层回退到开源 ONNX 管线（Real-ESRGAN / RIFE）。
///
/// 输入/输出约定：传入位图归调用方所有，适配器不得释放；返回的位图所有权归调用方，
/// 调用方必须在使用完毕后 Dispose。
/// </summary>
public interface IRtxVideoAdapter : IDisposable
{
    /// <summary>展示名称，例如“NVIDIA RTX VFX（用户安装）”。</summary>
    string DisplayName { get; }

    /// <summary>当前是否可用。</summary>
    RtxVideoAdapterStatus Status { get; }

    /// <summary>
    /// 对单帧执行 RTX VSR 超分。不可用或失败时返回 null。
    /// </summary>
    /// <param name="frame">输入帧（不得为 null，适配器不释放）。</param>
    /// <param name="scaleFactor">放大倍率（2 或 4）。</param>
    Task<SKBitmap?> UpscaleFrameAsync(
        SKBitmap frame,
        int scaleFactor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 生成两张相邻帧之间的中间帧（RTX Video Frame Generation）。不可用或失败时返回 null。
    /// </summary>
    /// <param name="first">前一帧（不得为 null，适配器不释放）。</param>
    /// <param name="second">后一帧（不得为 null，适配器不释放）。</param>
    /// <param name="timestep">插帧时刻（0..1，0.5 表示正中间）。</param>
    Task<SKBitmap?> GenerateIntermediateFrameAsync(
        SKBitmap first,
        SKBitmap second,
        double timestep,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 默认空实现：明确报告不可用，所有处理请求返回 null。
/// 这样上层可以安全地持有接口并回退开源模型，不会因为缺少 NVIDIA SDK 而崩溃。
/// </summary>
public sealed class NoopRtxVideoAdapter : IRtxVideoAdapter
{
    /// <summary>不可用原因（UI 可直接展示）。</summary>
    public const string Reason =
        "未集成 NVIDIA RTX Video Effects SDK（专有组件，需用户自行安装并接受 NVIDIA 许可）；" +
        "LumaCraft 不打包其二进制或模型，视频增强回退开源 ONNX 管线。";

    private bool _disposed;

    /// <inheritdoc />
    public string DisplayName => "NVIDIA RTX VFX（未安装）";

    /// <inheritdoc />
    public RtxVideoAdapterStatus Status => RtxVideoAdapterStatus.Unavailable(Reason);

    /// <inheritdoc />
    public Task<SKBitmap?> UpscaleFrameAsync(
        SKBitmap frame,
        int scaleFactor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<SKBitmap?>(null);
    }

    /// <inheritdoc />
    public Task<SKBitmap?> GenerateIntermediateFrameAsync(
        SKBitmap first,
        SKBitmap second,
        double timestep,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<SKBitmap?>(null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>RTX 适配器工厂。默认始终返回 Noop；未来可在用户显式启用时返回本地原生适配器。</summary>
public static class RtxVideoAdapterFactory
{
    /// <summary>创建默认（空）适配器。</summary>
    public static IRtxVideoAdapter CreateDefault() => new NoopRtxVideoAdapter();

    /// <summary>
    /// 尝试创建 NVIDIA 原生适配器。首版不加载任何 NVIDIA 二进制，固定返回 null；
    /// 保留该入口，避免上层为“可选适配”写死分支。
    /// </summary>
    public static IRtxVideoAdapter? TryCreateNvidiaVfx(string? userSdkDirectory)
    {
        _ = userSdkDirectory;
        return null;
    }
}
