using System.Security.Cryptography;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// LCP2 认证后的加密通道（docs/p2p-v2.md 3.3）。
///
/// 加密帧 payload = 12 字节 nonce（4 字节发送方前缀 + 8 字节计数器 BE）+
/// AES-256-GCM 密文 + 16 字节标签；AAD 为 12 字节帧头。
/// 收发计数器从 1 开始，接收方拒绝计数器不递增的帧（重放）。
/// 本类不是线程安全的：同一个通道的所有写入必须由调用方串行化。
/// </summary>
public sealed class P2PSecureChannel
{
    private readonly byte[] _transferKey;
    private readonly byte[] _sendPrefix;
    private readonly byte[] _receivePrefix;
    private ulong _sendCounter;
    private ulong _lastReceiveCounter;

    /// <summary>以原始字节创建通道；isClient 决定发送前缀来自 clientNonce 还是 serverNonce。</summary>
    public P2PSecureChannel(byte[] transferKey, byte[] clientNonce, byte[] serverNonce, bool isClient)
    {
        ArgumentNullException.ThrowIfNull(transferKey);
        ArgumentNullException.ThrowIfNull(clientNonce);
        ArgumentNullException.ThrowIfNull(serverNonce);

        if (transferKey.Length != 32)
        {
            throw new ArgumentException("transferKey 必须是 32 字节。", nameof(transferKey));
        }

        if (clientNonce.Length != 16 || serverNonce.Length != 16)
        {
            throw new ArgumentException("nonce 必须是 16 字节。");
        }

        _transferKey = (byte[])transferKey.Clone();
        _sendPrefix = (isClient ? clientNonce : serverNonce)[..P2PProtocol.NoncePrefixBytes].ToArray();
        _receivePrefix = (isClient ? serverNonce : clientNonce)[..P2PProtocol.NoncePrefixBytes].ToArray();
    }

    /// <summary>从会话派生结果创建通道。</summary>
    public static P2PSecureChannel FromSessionKeys(
        P2PSessionKeys keys,
        string clientNonceHex,
        string serverNonceHex,
        bool isClient)
    {
        ArgumentNullException.ThrowIfNull(keys);
        byte[] transferKey = P2PKeyDerivation.HexToBytes(keys.TransferKeyHex);
        byte[] clientNonce = P2PKeyDerivation.HexToBytes(clientNonceHex);
        byte[] serverNonce = P2PKeyDerivation.HexToBytes(serverNonceHex);
        return new P2PSecureChannel(transferKey, clientNonce, serverNonce, isClient);
    }

    /// <summary>最近一次成功接收的计数器（测试与诊断用，不包含密钥信息）。</summary>
    public ulong LastReceivedCounter => _lastReceiveCounter;

    /// <summary>写一个加密帧；计数器耗尽前必须重新握手。</summary>
    public async Task WriteAsync(
        Stream stream,
        P2PMessageType type,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        int encryptedLength = P2PProtocol.NonceBytes + plaintext.Length + P2PProtocol.TagBytes;
        if (encryptedLength > P2PProtocol.MaxFramePayload)
        {
            throw new P2PProtocolException("frame_too_large", "加密帧超过上限。");
        }

        if (_sendCounter == ulong.MaxValue)
        {
            throw new P2PProtocolException("counter_exhausted", "帧计数器耗尽，需要重新握手。");
        }

        _sendCounter++;
        byte[] header = P2PFrameCodec.EncodeHeader(type, encrypted: true, encryptedLength);
        byte[] payload = EncryptPayload(_transferKey, _sendPrefix, _sendCounter, plaintext.Span, header);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>读取一个加密帧；明文帧、前缀不符、认证失败与重放都会被拒绝。</summary>
    public async Task<(P2PMessageType Type, byte[] Payload)> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        P2PFrameHeader header = await P2PFrameCodec.ReadHeaderAsync(stream, cancellationToken)
            .ConfigureAwait(false);
        if (!header.Encrypted)
        {
            throw new P2PProtocolException("bad_frame", "认证后收到未加密帧。");
        }

        byte[] payload = await P2PFrameCodec.ReadPayloadAsync(stream, header.PayloadLength, cancellationToken)
            .ConfigureAwait(false);
        if (payload.Length < P2PProtocol.NonceBytes + P2PProtocol.TagBytes)
        {
            throw new P2PProtocolException("bad_frame", "加密帧过短。");
        }

        if (!payload.AsSpan(0, P2PProtocol.NoncePrefixBytes).SequenceEqual(_receivePrefix))
        {
            throw new P2PProtocolException("bad_nonce", "加密帧 nonce 前缀不匹配。");
        }

        ulong counter = ReadCounter(payload);
        if (counter <= _lastReceiveCounter)
        {
            throw new P2PProtocolException("replay", "检测到重放帧，连接已拒绝。");
        }

        byte[] headerBytes = P2PFrameCodec.EncodeHeader(
            header.MessageType, encrypted: true, header.PayloadLength);
        byte[] plaintext = DecryptPayload(
            _transferKey, _receivePrefix, counter, payload, headerBytes);
        _lastReceiveCounter = counter;
        return (header.MessageType, plaintext);
    }

    /// <summary>
    /// 加密 payload（nonce || ciphertext || tag）。counter 从 1 开始，aad 必须是实际写入的 12 字节帧头。
    /// </summary>
    public static byte[] EncryptPayload(
        byte[] transferKey,
        ReadOnlySpan<byte> noncePrefix,
        ulong counter,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad)
    {
        ValidateKeyAndPrefix(transferKey, noncePrefix);
        if (counter == 0)
        {
            throw new P2PProtocolException("bad_nonce", "帧计数器必须从 1 开始。");
        }

        if (aad.Length != P2PProtocol.FrameHeaderBytes)
        {
            throw new ArgumentException("AAD 必须是 12 字节帧头。", nameof(aad));
        }

        var output = new byte[P2PProtocol.NonceBytes + plaintext.Length + P2PProtocol.TagBytes];
        Span<byte> nonce = output.AsSpan(0, P2PProtocol.NonceBytes);
        WriteNonce(nonce, noncePrefix, counter);
        Span<byte> ciphertext = output.AsSpan(P2PProtocol.NonceBytes, plaintext.Length);
        Span<byte> tag = output.AsSpan(P2PProtocol.NonceBytes + plaintext.Length, P2PProtocol.TagBytes);

        using var aes = new AesGcm(transferKey, P2PProtocol.TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    /// <summary>解密并校验 nonce 前缀/计数器；失败抛 <see cref="P2PProtocolException"/>。</summary>
    public static byte[] DecryptPayload(
        byte[] transferKey,
        ReadOnlySpan<byte> expectedPrefix,
        ulong expectedCounter,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> aad)
    {
        ValidateKeyAndPrefix(transferKey, expectedPrefix);
        if (expectedCounter == 0)
        {
            throw new P2PProtocolException("bad_nonce", "帧计数器必须从 1 开始。");
        }

        if (aad.Length != P2PProtocol.FrameHeaderBytes)
        {
            throw new ArgumentException("AAD 必须是 12 字节帧头。", nameof(aad));
        }

        if (payload.Length < P2PProtocol.NonceBytes + P2PProtocol.TagBytes)
        {
            throw new P2PProtocolException("bad_frame", "加密帧过短。");
        }

        ReadOnlySpan<byte> nonce = payload[..P2PProtocol.NonceBytes];
        if (!nonce[..P2PProtocol.NoncePrefixBytes].SequenceEqual(expectedPrefix))
        {
            throw new P2PProtocolException("bad_nonce", "加密帧 nonce 前缀不匹配。");
        }

        ulong counter = ReadCounter(payload);
        if (counter != expectedCounter)
        {
            throw new P2PProtocolException("replay", "帧计数器不匹配。");
        }

        int cipherLength = payload.Length - P2PProtocol.NonceBytes - P2PProtocol.TagBytes;
        ReadOnlySpan<byte> ciphertext = payload.Slice(P2PProtocol.NonceBytes, cipherLength);
        ReadOnlySpan<byte> tag = payload[^P2PProtocol.TagBytes..];
        var plaintext = new byte[cipherLength];

        try
        {
            using var aes = new AesGcm(transferKey, P2PProtocol.TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            throw new P2PProtocolException("auth_failed", "加密帧认证失败。", ex);
        }
    }

    /// <summary>从加密 payload 中读取 8 字节大端计数器。</summary>
    public static ulong ReadCounter(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < P2PProtocol.NonceBytes)
        {
            throw new P2PProtocolException("bad_frame", "加密帧过短。");
        }

        ulong value = 0;
        for (int i = 4; i < 12; i++)
        {
            value = (value << 8) | payload[i];
        }

        return value;
    }

    private static void WriteNonce(Span<byte> nonce, ReadOnlySpan<byte> prefix, ulong counter)
    {
        prefix.CopyTo(nonce[..P2PProtocol.NoncePrefixBytes]);
        for (int i = 0; i < 8; i++)
        {
            nonce[4 + i] = (byte)(counter >> ((7 - i) * 8));
        }
    }

    private static void ValidateKeyAndPrefix(byte[] transferKey, ReadOnlySpan<byte> prefix)
    {
        ArgumentNullException.ThrowIfNull(transferKey);
        if (transferKey.Length != 32)
        {
            throw new ArgumentException("transferKey 必须是 32 字节。", nameof(transferKey));
        }

        if (prefix.Length != P2PProtocol.NoncePrefixBytes)
        {
            throw new ArgumentException("nonce 前缀必须是 4 字节。", nameof(prefix));
        }
    }
}
