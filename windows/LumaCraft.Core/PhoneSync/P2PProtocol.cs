namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// P2P v2（LCP2）协议常量。与 docs/p2p-v2.md 及各端实现保持一致：
/// 帧头 12 字节、64 KiB 分片、AES-256-GCM、中继首行 128 字节。
/// </summary>
public static class P2PProtocol
{
    /// <summary>手机直连电脑的 P2P 端口。</summary>
    public const int DefaultPort = 47823;

    /// <summary>中继服务默认端口。</summary>
    public const int DefaultRelayPort = 47824;

    /// <summary>明文帧头长度。</summary>
    public const int FrameHeaderBytes = 12;

    /// <summary>单帧 payload 上限：1 MiB + 64（与帧头的 uint32 长度校验一致）。</summary>
    public const int MaxFramePayload = (1024 * 1024) + 64;

    /// <summary>上传/结果分片的默认大小。</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>PUT_BEGIN 允许声明的最大分片大小（协议约定 64 KiB，留出兼容空间）。</summary>
    public const int MaxChunkSize = 1024 * 1024;

    /// <summary>每接收多少个分片回一次 ACK。</summary>
    public const int AckIntervalChunks = 8;

    /// <summary>AES-GCM nonce 长度。</summary>
    public const int NonceBytes = 12;

    /// <summary>nonce 中发送方前缀长度。</summary>
    public const int NoncePrefixBytes = 4;

    /// <summary>AES-GCM 认证标签长度。</summary>
    public const int TagBytes = 16;

    /// <summary>p2pKey / clientKey / serverKey 的十六进制字符数（32 字节）。</summary>
    public const int KeyHexLength = 64;

    /// <summary>nonce 的十六进制字符数（16 字节）。</summary>
    public const int NonceHexLength = 32;

    /// <summary>transferId 的十六进制字符数（SHA-256 前 16 字节）。</summary>
    public const int TransferIdHexLength = 32;

    /// <summary>手机安装级设备 ID 的十六进制字符数（16 字节）。</summary>
    public const int DeviceIdHexLength = 32;

    /// <summary>BLE 配对票据的十六进制字符数（8 字节）。</summary>
    public const int TicketHexLength = 16;

    /// <summary>中继房间号十六进制字符数（4 字节）。</summary>
    public const int RelayRoomHexLength = 8;

    /// <summary>单个上传文件上限（4 GB，支持视频/计算机视觉数据集）。</summary>
    public const long MaxTransferBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>电脑回传结果文件上限（4 GB，支持视频）。</summary>
    public const long MaxResultBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>单次 WORKFLOWS 响应最多返回的工作流数。</summary>
    public const int MaxWorkflows = 100;

    /// <summary>连接建立超时。</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>LCP2 握手超时。</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>认证后空闲超时。</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>BLE 配对票据有效期。</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(10);

    /// <summary>中继等待第二方加入的最长时间。</summary>
    public static readonly TimeSpan RelayRoomWaitTimeout = TimeSpan.FromSeconds(60);

    /// <summary>中继首行握手超时。</summary>
    public static readonly TimeSpan RelayHandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>中继首行最大字节数。</summary>
    public const int MaxRelayLineBytes = 128;

    /// <summary>中继同时存在的最大房间数。</summary>
    public const int MaxRelayRooms = 64;

    /// <summary>帧 flags 的加密位。</summary>
    public const byte FlagEncrypted = 1;

    /// <summary>BLE Manufacturer Data 的 Company ID（测试用，不注册）。</summary>
    public const ushort BleCompanyId = 0xFFFF;

    /// <summary>BLE 广播魔数。</summary>
    public const string BleMagic = "L2B1";

    /// <summary>p2pKey 前 8 位，仅用于日志/界面展示。</summary>
    public static string KeyId(string? p2pKeyHex)
    {
        string value = (p2pKeyHex ?? string.Empty).Trim();
        return value.Length >= 8 ? value[..8].ToLowerInvariant() : string.Empty;
    }
}

/// <summary>LCP2 帧类型（docs/p2p-v2.md 3.4）。</summary>
public enum P2PMessageType : byte
{
    Hello = 1,
    Challenge = 2,
    Auth = 3,
    AuthOk = 4,
    Error = 5,
    ListWorkflows = 10,
    Workflows = 11,
    ListResults = 12,
    PcResults = 13,
    GetResult = 14,
    ListAlbum = 15,
    AlbumFiles = 16,
    GetAlbumFile = 17,
    /// <summary>低清缩略图：kind=album/result，返回 JPEG 小图，用于手机端网格预览。</summary>
    GetThumb = 18,
    PutBegin = 20,
    PutChunk = 21,
    PutEnd = 22,
    Ack = 23,
    JobAccepted = 30,
    JobProgress = 31,
    ResultBegin = 32,
    ResultChunk = 33,
    ResultEnd = 34,
    JobError = 35,
    Cancel = 40,
}

/// <summary>P2P 协议错误；<see cref="Code"/> 会原样写入 ERROR 帧的 code 字段。</summary>
public sealed class P2PProtocolException : Exception
{
    public P2PProtocolException(string code, string message, bool fatal = true)
        : base(message)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "protocol_error" : code;
        Fatal = fatal;
    }

    public P2PProtocolException(string code, string message, Exception? innerException, bool fatal = true)
        : base(message, innerException)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "protocol_error" : code;
        Fatal = fatal;
    }

    /// <summary>ERROR 帧中的机器可读错误码。</summary>
    public string Code { get; }

    /// <summary>是否应立即关闭连接（认证失败、帧损坏等）。</summary>
    public bool Fatal { get; }
}
