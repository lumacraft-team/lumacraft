namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 手机 ↔ 电脑同步协议（v1）的固定常量，与 docs/phone-pc-sync.md 保持一致。
/// 所有数值集中在此，服务端与测试引用同一份定义，避免端口/上限漂移。
/// </summary>
public static class PhoneSyncProtocol
{
    /// <summary>发现与 HTTP 响应中的服务标识。</summary>
    public const string ServiceName = "lumacraft-sync";

    /// <summary>协议版本。</summary>
    public const int Version = 1;

    /// <summary>HTTP API 默认端口（TCP）。</summary>
    public const int DefaultHttpPort = 47821;

    /// <summary>UDP 广播发现端口。</summary>
    public const int DefaultDiscoveryPort = 47822;

    /// <summary>手机广播的发现请求文本（UTF-8）。</summary>
    public const string DiscoveryRequest = "LUMACRAFT_DISCOVER_V1";

    /// <summary>配对码长度（6 位十进制数字）。</summary>
    public const int PairingCodeLength = 6;

    /// <summary>配对码轮换周期（5 分钟）。</summary>
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>配对 token 的十六进制字符数（32 字节）。</summary>
    public const int TokenHexLength = 64;

    /// <summary>单个上传文件上限（4 GB，支持视频/计算机视觉数据集）。</summary>
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>HTTP 请求头最大字节数，防止慢速/超大请求头耗尽内存。</summary>
    public const int MaxHeaderBytes = 32 * 1024;

    /// <summary>配对请求体上限（仅含 code/device 字段）。</summary>
    public const int MaxPairBodyBytes = 16 * 1024;

    /// <summary>同一 IP 连续配对失败多少次后进入限流。</summary>
    public const int PairFailureLimit = 5;

    /// <summary>触发限流后的拒绝时长。</summary>
    public static readonly TimeSpan PairLockoutDuration = TimeSpan.FromMinutes(1);

    /// <summary>持久化的已配对设备上限，避免无限增长。</summary>
    public const int MaxPairedDevices = 64;
}
