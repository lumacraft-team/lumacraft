namespace LumaCraft.Core.PhoneSync;

/// <summary>解析后的 12 字节 LCF2 帧头。</summary>
public readonly record struct P2PFrameHeader(byte Type, byte Flags, int PayloadLength)
{
    public bool Encrypted => (Flags & P2PProtocol.FlagEncrypted) != 0;

    public P2PMessageType MessageType => (P2PMessageType)Type;
}

/// <summary>
/// LCF2 帧头编解码（docs/p2p-v2.md 3.1）。帧头本身明文，AES-GCM 的 AAD 即这 12 字节。
/// 所有长度字段先按上限校验再分配内存。
/// </summary>
public static class P2PFrameCodec
{
    private static ReadOnlySpan<byte> Magic => "LCF2"u8;

    /// <summary>构造 12 字节帧头；payload 超过上限时抛 <see cref="P2PProtocolException"/>。</summary>
    public static byte[] EncodeHeader(P2PMessageType type, bool encrypted, int payloadLength)
    {
        if (payloadLength < 0 || payloadLength > P2PProtocol.MaxFramePayload)
        {
            throw new P2PProtocolException("frame_too_large", "帧 payload 超过上限。");
        }

        var header = new byte[P2PProtocol.FrameHeaderBytes];
        Magic.CopyTo(header);
        header[4] = (byte)type;
        header[5] = encrypted ? P2PProtocol.FlagEncrypted : (byte)0;
        // 6..7 保留，必须为 0
        header[8] = (byte)(payloadLength >> 24);
        header[9] = (byte)(payloadLength >> 16);
        header[10] = (byte)(payloadLength >> 8);
        header[11] = (byte)payloadLength;
        return header;
    }

    /// <summary>校验并解析帧头；魔数/保留位/长度非法返回 false。</summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> header, out P2PFrameHeader parsed, out string? error)
    {
        parsed = default;
        error = null;

        if (header.Length < P2PProtocol.FrameHeaderBytes)
        {
            error = "帧头长度不足。";
            return false;
        }

        if (header[0] != (byte)'L' || header[1] != (byte)'C' ||
            header[2] != (byte)'F' || header[3] != (byte)'2')
        {
            error = "帧魔数不是 LCF2。";
            return false;
        }

        if (header[6] != 0 || header[7] != 0)
        {
            error = "帧头保留位非 0。";
            return false;
        }

        uint length = ((uint)header[8] << 24) | ((uint)header[9] << 16) |
                      ((uint)header[10] << 8) | header[11];
        if (length > P2PProtocol.MaxFramePayload)
        {
            error = "帧 payload 超过上限。";
            return false;
        }

        parsed = new P2PFrameHeader(header[4], header[5], (int)length);
        return true;
    }

    /// <summary>读取并校验帧头；连接在读取任何字节前关闭时抛出 <see cref="EndOfStreamException"/>。</summary>
    public static async Task<P2PFrameHeader> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[P2PProtocol.FrameHeaderBytes];
        int read = 0;
        while (read < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0)
                {
                    throw new EndOfStreamException("连接已关闭。");
                }

                throw new P2PProtocolException("bad_frame", "帧头不完整。");
            }

            read += n;
        }

        if (!TryParseHeader(header, out P2PFrameHeader parsed, out string? error))
        {
            throw new P2PProtocolException("bad_frame", error ?? "帧头非法。");
        }

        return parsed;
    }

    /// <summary>按帧头长度读取 payload；提前结束视为坏帧。</summary>
    public static async Task<byte[]> ReadPayloadAsync(
        Stream stream,
        int length,
        CancellationToken cancellationToken)
    {
        if (length < 0 || length > P2PProtocol.MaxFramePayload)
        {
            throw new P2PProtocolException("frame_too_large", "帧 payload 超过上限。");
        }

        if (length == 0)
        {
            return [];
        }

        var payload = new byte[length];
        int read = 0;
        while (read < length)
        {
            int n = await stream.ReadAsync(payload.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new P2PProtocolException("bad_frame", "帧 payload 提前结束。");
            }

            read += n;
        }

        return payload;
    }

    /// <summary>读取一个明文帧（握手阶段）。收到加密帧视为协议错误。</summary>
    public static async Task<(P2PMessageType Type, byte[] Payload)> ReadPlainFrameAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maxPayload = P2PProtocol.MaxFramePayload)
    {
        P2PFrameHeader header = await ReadHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
        if (header.Encrypted)
        {
            throw new P2PProtocolException("bad_frame", "握手阶段不允许加密帧。");
        }

        if (header.PayloadLength > maxPayload)
        {
            throw new P2PProtocolException("frame_too_large", "握手消息过长。");
        }

        byte[] payload = await ReadPayloadAsync(stream, header.PayloadLength, cancellationToken)
            .ConfigureAwait(false);
        return (header.MessageType, payload);
    }

    /// <summary>写一个明文帧（flags=0）。</summary>
    public static async Task WritePlainFrameAsync(
        Stream stream,
        P2PMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length > P2PProtocol.MaxFramePayload)
        {
            throw new P2PProtocolException("frame_too_large", "明文帧超过上限。");
        }

        byte[] header = EncodeHeader(type, encrypted: false, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
