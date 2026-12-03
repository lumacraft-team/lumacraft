using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// LCT1：公共 MQTT broker 上的“小文件中继”隧道。
///
/// 设计目标：当局域网、IPv6、UDP 打洞、自建中继全部不可用时，仍能通过
/// 公共 MQTT broker 转发少量字节，让现有 LCP2 会话照常跑完。
///
/// - 每个方向一个主题，避免自己收到自己的消息：
///   phone → pc: lumacraft/p2p/v3/{deviceId}/lct1/up
///   pc → phone: lumacraft/p2p/v3/{deviceId}/lct1/down
/// - 整帧 AES-256-GCM（密钥由 p2pKey 派生），AAD 绑定主题；
///   公共 broker 只能看到密文与长度。
/// - 默认 4 KiB 分片、8 帧窗口；新客户端在 OPEN 中协商（最大 64 KiB / 32 帧），
///   旧客户端仍按 4 KiB/8 帧工作；
/// - 累计 ACK、超时重传；单会话上限 64 MiB；
/// - MQTT QoS0 不保证送达，可靠性由本层的 ACK/重传提供。
/// </summary>
public static class MqttTunnelProtocol
{
    /// <summary>单帧 payload 的协议上限（长度字段为 u16）。</summary>
    public const int MaxFramePayload = 65520;

    /// <summary>旧版默认分片；新客户端会在 OPEN 中协商更大的值。</summary>
    public const int DefaultChunkSize = 4096;

    public const int DefaultWindowFrames = 8;

    /// <summary>协商上限：64 KiB 分片、32 帧窗口，兼顾公共 broker 的 1 MB 报文上限。</summary>
    public const int MaxChunkSize = 64 * 1024;

    public const int MaxWindowFrames = 32;

    /// <summary>单会话上限；公共 broker 是共享资源，不宜无限占用。</summary>
    public const int MaxSessionBytes = 64 * 1024 * 1024;

    public const int CapabilityBytes = 4;

    /// <summary>新客户端发起会话时的提议值。</summary>
    public const int InitialChunkSize = 48 * 1024;

    public const int InitialWindowFrames = 32;

    public const int MaxFrameBytes = 4 + 1 + 12 + 15 + MaxFramePayload + 16;
    public const int MaxRetries = 8;
    public const int OpenRetryMs = 1200;
    public const int OpenTimeoutMs = 9000;

    public static readonly TimeSpan RetransmitTimeout = TimeSpan.FromMilliseconds(1200);

    // 帧类型。
    public const byte TypeOpen = 1;
    public const byte TypeOpenAck = 2;
    public const byte TypeData = 3;
    public const byte TypeAck = 4;
    public const byte TypeFin = 5;
    public const byte TypeReset = 6;

    /// <summary>发起方在 OPEN 中提议的分片/窗口：分片 KiB、窗口帧数。[可选] 追加手机所在 broker</summary>
    public static byte[] EncodeCapabilities(int chunkSize, int windowFrames, string? endpoint = null)
    {
        int chunkKb = Math.Clamp(chunkSize / 1024, 4, MaxChunkSize / 1024);
        int window = Math.Clamp(windowFrames, 1, MaxWindowFrames);
        byte[] endpointBytes = string.IsNullOrWhiteSpace(endpoint)
            ? []
            : Encoding.UTF8.GetBytes(endpoint.Trim());
        if (endpointBytes.Length > 64)
        {
            endpointBytes = endpointBytes[..64];
        }

        byte[] payload = new byte[CapabilityBytes + endpointBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0, 2), (ushort)chunkKb);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), (ushort)window);
        endpointBytes.CopyTo(payload.AsSpan(CapabilityBytes));
        return payload;
    }

    /// <summary>解析 OPEN 里可选的目标 broker（"host:port"）。</summary>
    public static bool TryParseTarget(
        ReadOnlySpan<byte> payload,
        out string host,
        out int port)
    {
        host = string.Empty;
        port = 0;
        if (payload.Length <= CapabilityBytes)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(payload[CapabilityBytes..]).Trim();
        int colon = text.LastIndexOf(':');
        if (colon <= 0 || colon >= text.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(text[(colon + 1)..], out port) || port is < 1 or > 65535)
        {
            port = 0;
            return false;
        }

        host = text[..colon].Trim();
        return host.Length is > 0 and <= 253;
    }

    /// <summary>
    /// 解析 OPEN/OPEN_ACK 的能力字段。空 payload 表示旧版客户端，使用 4 KiB/8 帧。
    /// </summary>
    public static bool TryNegotiate(
        ReadOnlySpan<byte> payload,
        out int chunkSize,
        out int windowFrames)
    {
        chunkSize = DefaultChunkSize;
        windowFrames = DefaultWindowFrames;
        if (payload.Length < CapabilityBytes)
        {
            return false;
        }

        int chunkKb = BinaryPrimitives.ReadUInt16BigEndian(payload[..2]);
        int window = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
        chunkSize = Math.Clamp(chunkKb, 4, MaxChunkSize / 1024) * 1024;
        windowFrames = Math.Clamp(window, 1, MaxWindowFrames);
        return true;
    }

    public static string UpTopic(string deviceId) =>
        $"lumacraft/p2p/v3/{deviceId.ToLowerInvariant()}/lct1/up";

    public static string DownTopic(string deviceId) =>
        $"lumacraft/p2p/v3/{deviceId.ToLowerInvariant()}/lct1/down";

    public static byte[] DeriveKey(string p2pKeyHex)
    {
        byte[] p2pKey = P2PKeyDerivation.HexToBytes(p2pKeyHex);
        return HMACSHA256.HashData(
            p2pKey,
            Encoding.UTF8.GetBytes("LumaCraft-P2P-Mqtt-Tunnel-Key-v1"));
    }

    public static byte[] EncodeFrame(
        byte[] key,
        string topic,
        byte type,
        uint session,
        uint seq,
        uint ack,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxFramePayload)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] body = new byte[1 + 4 + 4 + 4 + 2 + payload.Length];
        body[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1, 4), session);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(5, 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(9, 4), ack);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(13, 2), (ushort)payload.Length);
        payload.CopyTo(body.AsSpan(15));

        byte[] ciphertext = new byte[body.Length];
        byte[] tag = new byte[16];
        byte[] aad = Encoding.UTF8.GetBytes($"{topic}|1");
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, body, ciphertext, tag, aad);
        }

        byte[] frame = new byte[4 + 1 + 12 + ciphertext.Length + tag.Length];
        frame[0] = (byte)'L';
        frame[1] = (byte)'C';
        frame[2] = (byte)'T';
        frame[3] = (byte)'1';
        frame[4] = 1;
        nonce.CopyTo(frame.AsSpan(5, 12));
        ciphertext.CopyTo(frame.AsSpan(17));
        tag.CopyTo(frame.AsSpan(17 + ciphertext.Length));
        return frame;
    }

    public static bool TryDecodeFrame(
        byte[] key,
        string topic,
        byte[] frame,
        out MqttTunnelFrame result)
    {
        result = default;
        if (frame.Length < 4 + 1 + 12 + 15 + 16 ||
            frame.Length > MaxFrameBytes ||
            frame[0] != (byte)'L' ||
            frame[1] != (byte)'C' ||
            frame[2] != (byte)'T' ||
            frame[3] != (byte)'1' ||
            frame[4] != 1)
        {
            return false;
        }

        ReadOnlySpan<byte> nonce = frame.AsSpan(5, 12);
        int cipherLength = frame.Length - 17 - 16;
        if (cipherLength < 15)
        {
            return false;
        }

        byte[] plaintext = new byte[cipherLength];
        byte[] aad = Encoding.UTF8.GetBytes($"{topic}|1");
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(
                nonce,
                frame.AsSpan(17, cipherLength),
                frame.AsSpan(frame.Length - 16, 16),
                plaintext,
                aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        byte type = plaintext[0];
        uint session = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(1, 4));
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(5, 4));
        uint ack = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(9, 4));
        int length = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(13, 2));
        if (type is < TypeOpen or > TypeReset ||
            length > MaxFramePayload ||
            plaintext.Length != 15 + length)
        {
            return false;
        }

        result = new MqttTunnelFrame(
            type,
            session,
            seq,
            ack,
            plaintext.AsSpan(15, length).ToArray());
        return true;
    }
}

public readonly record struct MqttTunnelFrame(
    byte Type,
    uint Session,
    uint Seq,
    uint Ack,
    byte[] Payload);

/// <summary>MQTT 发布能力；测试可注入内存实现，生产使用 Mqtt311Client。</summary>
public interface IMqttTunnelPublisher
{
    Task PublishAsync(string topic, byte[] payload, CancellationToken cancellationToken);
}

/// <summary>
/// 把 MQTT 的离散报文伪装成一个可靠的双向字节流，供现有 LCP2 帧编解码直接使用。
/// </summary>
public sealed class MqttTunnelStream : Stream
{
    private sealed class Segment
    {
        public required byte[] Data;
        public long LastSentMs;
        public int Retries;
    }

    private readonly IMqttTunnelPublisher _mqtt;
    private readonly string _sendTopic;
    private readonly string _recvTopic;
    private readonly byte[] _key;
    private readonly uint _session;
    private readonly Action<string>? _diagnostic;
    private readonly Func<ValueTask>? _onDispose;
    private readonly string? _targetHost;
    private readonly int _targetPort;
    private volatile string? _replyHost;
    private volatile int _replyPort;
    private readonly Channel<byte[]> _readQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly SortedDictionary<uint, Segment> _unacked = [];
    private readonly SortedDictionary<uint, byte[]> _outOfOrder = [];
    private readonly SemaphoreSlim _window;
    private readonly int _chunkSize;
    private readonly int _windowFrames;
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _timerTask;
    private byte[]? _currentRead;
    private int _currentReadOffset;
    private uint _sendNext;
    private uint _recvNext;
    private uint? _finOffset;
    private bool _remoteFin;
    private bool _sentFin;
    private long _lastFinSentMs;
    private int _finRetries;
    private long _lastReceiveMs = Environment.TickCount64;
    private int _pendingAck = -1;
    private int _ackScheduled;
    private Exception? _fault;
    private int _disposed;

    public MqttTunnelStream(
        IMqttTunnelPublisher mqtt,
        string sendTopic,
        string recvTopic,
        byte[] key,
        uint session,
        Action<string>? diagnostic = null,
        Func<ValueTask>? onDispose = null,
        int chunkSize = MqttTunnelProtocol.DefaultChunkSize,
        int windowFrames = MqttTunnelProtocol.DefaultWindowFrames,
        string? targetHost = null,
        int targetPort = 0,
        string? replyHost = null,
        int replyPort = 0)
    {
        _mqtt = mqtt;
        _sendTopic = sendTopic;
        _recvTopic = recvTopic;
        _key = key;
        _session = session;
        _diagnostic = diagnostic;
        _onDispose = onDispose;
        _chunkSize = Math.Clamp(chunkSize, 1024, MqttTunnelProtocol.MaxChunkSize);
        _windowFrames = Math.Clamp(windowFrames, 1, MqttTunnelProtocol.MaxWindowFrames);
        _targetHost = targetHost;
        _targetPort = targetPort;
        _replyHost = replyHost;
        _replyPort = replyPort;
        _window = new SemaphoreSlim(_windowFrames, _windowFrames);
        _timerTask = Task.Run(TimerLoopAsync);
    }

    public uint Session => _session;

    /// <summary>
    /// 会话是否仍然活跃：未 fault，且最近 8 秒内收到过任意帧。
    /// 用于 OPEN 冲突判定：并行建链中落败的一方不得挤掉健康会话。
    /// </summary>
    public bool IsAlive =>
        Volatile.Read(ref _fault) is null &&
        Volatile.Read(ref _disposed) == 0 &&
        Environment.TickCount64 - Interlocked.Read(ref _lastReceiveMs) < 8_000;

    /// <summary>本会话协商后的分片大小（字节）。</summary>
    public int ChunkSize => _chunkSize;

    /// <summary>本会话协商后的窗口帧数。</summary>
    public int WindowFrames => _windowFrames;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>由底层 MQTT 读取循环调用；测试可直接注入帧。</summary>
    public void HandleFrame(MqttTunnelFrame frame) => HandleFrame(frame, null);

    /// <summary>
    /// 处理来自任意 broker 的帧。source 记录该帧的到达 broker，
    /// 后续 ACK/结果优先从同一 broker 回发；该 broker 掉线时选路器自动切换。
    /// </summary>
    public void HandleFrame(MqttTunnelFrame frame, MqttEndpoint? source)
    {
        if (frame.Session != _session)
        {
            return;
        }

        if (source is { } endpoint)
        {
            _replyHost = endpoint.Host;
            _replyPort = endpoint.Port;
        }

        Interlocked.Exchange(ref _lastReceiveMs, Environment.TickCount64);
        switch (frame.Type)
        {
            case MqttTunnelProtocol.TypeData:
                HandleData(frame.Seq, frame.Payload);
                break;
            case MqttTunnelProtocol.TypeAck:
                HandleAck(frame.Ack);
                break;
            case MqttTunnelProtocol.TypeFin:
                HandleFin(frame.Seq);
                break;
            case MqttTunnelProtocol.TypeReset:
                Fault(new P2PProtocolException("mqtt_tunnel_reset", "MQTT 中继被对方重置。"));
                break;
        }
    }

    private void HandleData(uint seq, byte[] payload)
    {
        bool ackNeeded = false;
        lock (_stateLock)
        {
            if (_fault is not null || _remoteFin)
            {
                return;
            }

            if (seq == _recvNext)
            {
                Deliver(payload);
                _recvNext += (uint)payload.Length;
                while (_outOfOrder.TryGetValue(_recvNext, out byte[]? next))
                {
                    _outOfOrder.Remove(_recvNext);
                    Deliver(next);
                    _recvNext += (uint)next.Length;
                }
            }
            else if (seq > _recvNext)
            {
                if (_outOfOrder.Count < 64 && !_outOfOrder.ContainsKey(seq))
                {
                    _outOfOrder[seq] = payload;
                }
            }
            // seq < _recvNext：重复包，只回 ACK。

            if (_recvNext > MqttTunnelProtocol.MaxSessionBytes)
            {
                Fault(new P2PProtocolException(
                    "mqtt_tunnel_too_large",
                    "MQTT 中继单次会话超过 64 MiB，已中止。"));
                return;
            }

            if (_finOffset is uint fin && _recvNext >= fin && _outOfOrder.Count == 0)
            {
                _remoteFin = true;
                _readQueue.Writer.TryComplete();
            }

            ackNeeded = true;
        }

        if (ackNeeded)
        {
            ScheduleAck(_recvNext);
        }
    }

    /// <summary>40ms 内只发一次累计 ACK，减少 MQTT 报文与 broker 限流压力。</summary>
    private void ScheduleAck(uint ack)
    {
        Volatile.Write(ref _pendingAck, (int)ack);
        if (Interlocked.Exchange(ref _ackScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(40).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 忽略
            }
            finally
            {
                Volatile.Write(ref _ackScheduled, 0);
            }

            int latest = Volatile.Read(ref _pendingAck);
            if (latest >= 0)
            {
                await SendControlAsync(MqttTunnelProtocol.TypeAck, 0, (uint)latest)
                    .ConfigureAwait(false);
            }
        });
    }

    private void Deliver(byte[] payload)
    {
        if (!_readQueue.Writer.TryWrite(payload))
        {
            Fault(new P2PProtocolException(
                "mqtt_tunnel_overflow",
                "MQTT 中继接收缓冲已满。"));
        }
    }

    private void HandleAck(uint ack)
    {
        List<Segment> released = [];
        lock (_stateLock)
        {
            while (_unacked.Count > 0)
            {
                KeyValuePair<uint, Segment> first = _unacked.First();
                if ((ulong)first.Key + (ulong)first.Value.Data.Length > ack)
                {
                    break;
                }

                _unacked.Remove(first.Key);
                released.Add(first.Value);
            }
        }

        for (int index = 0; index < released.Count; index++)
        {
            _window.Release();
        }
    }

    private void HandleFin(uint finSeq)
    {
        lock (_stateLock)
        {
            _finOffset = finSeq;
            if (_recvNext >= finSeq && _outOfOrder.Count == 0)
            {
                _remoteFin = true;
                _readQueue.Writer.TryComplete();
            }
        }
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_currentRead is null)
        {
            try
            {
                _currentRead = await _readQueue.Reader.ReadAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw _fault ?? new EndOfStreamException();
            }

            _currentReadOffset = 0;
        }

        int take = Math.Min(buffer.Length, _currentRead.Length - _currentReadOffset);
        _currentRead.AsSpan(_currentReadOffset, take).CopyTo(buffer.Span);
        _currentReadOffset += take;
        if (_currentReadOffset >= _currentRead.Length)
        {
            _currentRead = null;
            _currentReadOffset = 0;
        }

        return take;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_fault is not null)
        {
            throw _fault;
        }

        int offset = 0;
        while (offset < buffer.Length)
        {
            int length = Math.Min(_chunkSize, buffer.Length - offset);
            byte[] chunk = buffer.Slice(offset, length).ToArray();
            await _window.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_fault is not null)
            {
                _window.Release();
                throw _fault;
            }

            uint seq;
            lock (_stateLock)
            {
                seq = _sendNext;
                _sendNext += (uint)chunk.Length;
                _unacked[seq] = new Segment
                {
                    Data = chunk,
                    LastSentMs = Environment.TickCount64,
                };
            }

            try
            {
                await SendDataAsync(seq, chunk, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fault(ex);
                throw;
            }

            offset += length;
        }
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 优先从最近一帧到达的 broker 回发；该 broker 不可用时由连接池自动改走
    /// 下一条健康连接，因此任何一条链路存活都不会造成整条隧道中断。
    /// </summary>
    private Task PublishFrameAsync(string topic, byte[] frame, CancellationToken cancellationToken)
    {
        if (_mqtt is MqttBrokerPool pool)
        {
            string? host = _replyHost ?? _targetHost;
            int port = _replyPort > 0 ? _replyPort : _targetPort;
            return pool.PublishBestAsync(host, port, topic, frame, cancellationToken);
        }

        return _mqtt.PublishAsync(topic, frame, cancellationToken);
    }

    private async Task SendDataAsync(uint seq, byte[] payload, CancellationToken cancellationToken)
    {
        byte[] frame = MqttTunnelProtocol.EncodeFrame(
            _key,
            _sendTopic,
            MqttTunnelProtocol.TypeData,
            _session,
            seq,
            0,
            payload);
        // 大块 DATA 在多条健康 broker 间分散，ACK/控制帧仍走最近来源 broker。
        if (_mqtt is MqttBrokerPool pool)
        {
            await pool.PublishSpreadAsync(_sendTopic, frame, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await _mqtt.PublishAsync(_sendTopic, frame, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendControlAsync(byte type, uint seq, uint ack)
    {
        try
        {
            byte[] frame = MqttTunnelProtocol.EncodeFrame(
                _key,
                _sendTopic,
                type,
                _session,
                seq,
                ack,
                ReadOnlySpan<byte>.Empty);
            await PublishFrameAsync(_sendTopic, frame, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 连接已断：由定时器/读取方感知。
        }
    }

    private async Task TimerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long now = Environment.TickCount64;
            List<(uint Seq, byte[] Data)> resend = [];
            lock (_stateLock)
            {
                foreach (KeyValuePair<uint, Segment> entry in _unacked)
                {
                    if (now - entry.Value.LastSentMs <
                        (long)MqttTunnelProtocol.RetransmitTimeout.TotalMilliseconds)
                    {
                        continue;
                    }

                    if (entry.Value.Retries >= MqttTunnelProtocol.MaxRetries)
                    {
                        Fault(new P2PProtocolException(
                            "mqtt_tunnel_timeout",
                            "MQTT 中继重传失败，对端可能已离线。"));
                        break;
                    }

                    entry.Value.Retries++;
                    entry.Value.LastSentMs = now;
                    resend.Add((entry.Key, entry.Value.Data));
                }
            }

            foreach ((uint seq, byte[] data) in resend)
            {
                try
                {
                    await SendDataAsync(seq, data, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Fault(ex);
                    break;
                }
            }

            // 有未确认数据却 30 秒收不到任何帧：broker 半开或对端已掉线。
            // 必须主动失败，让上层重连并按 .part 续传，而不是无限等待。
            bool stalled;
            lock (_stateLock)
            {
                stalled = _unacked.Count > 0 &&
                    now - Interlocked.Read(ref _lastReceiveMs) > 30_000;
            }

            if (stalled)
            {
                Fault(new P2PProtocolException(
                    "mqtt_tunnel_stalled",
                    "MQTT 中继 30 秒无响应，正在重连。"));
                break;
            }

            if (_sentFin &&
                now - _lastFinSentMs >
                (long)MqttTunnelProtocol.RetransmitTimeout.TotalMilliseconds)
            {
                if (_finRetries++ >= MqttTunnelProtocol.MaxRetries)
                {
                    break;
                }

                _lastFinSentMs = now;
                await SendControlAsync(MqttTunnelProtocol.TypeFin, _sendNext, 0)
                    .ConfigureAwait(false);
            }
        }
    }

    private void Fault(Exception error)
    {
        lock (_stateLock)
        {
            if (_fault is not null)
            {
                return;
            }

            _fault = error;
        }

        _readQueue.Writer.TryComplete(error);
        // 唤醒卡在窗口等待的写线程；它们会在 WaitAsync 返回后读到 _fault。
        try
        {
            _window.Release(_windowFrames);
        }
        catch (Exception)
        {
            // 忽略：流已失效。
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放。
        }

        _diagnostic?.Invoke($"MQTT 中继会话结束：{error.Message}");
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 先告诉对端没有更多数据；给 FIN 一次发送机会，不等待 ACK。
        if (!_remoteFin)
        {
            _sentFin = true;
            _lastFinSentMs = Environment.TickCount64;
            await SendControlAsync(MqttTunnelProtocol.TypeFin, _sendNext, 0)
                .ConfigureAwait(false);
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已取消。
        }

        _readQueue.Writer.TryComplete();
        try
        {
            await _timerTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 停止。
        }

        _cts.Dispose();

        if (_onDispose is not null)
        {
            try
            {
                await _onDispose().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 连接已释放。
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// 电脑侧 MQTT 小文件中继服务：订阅每个已配对设备的 up 主题，
/// 收到 OPEN 后建立隧道并把流交给现有 LCP2 处理函数。
/// </summary>
public sealed class MqttTunnelServer : IAsyncDisposable
{
    private readonly IReadOnlyList<(string DeviceId, string P2PKey)> _devices;
    private readonly Func<Stream, string, Task> _onConnection;
    private readonly Action<string> _diagnostic;
    private readonly ConcurrentDictionary<string, MqttTunnelStream> _sessions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sessionLock = new();
    private MqttBrokerPool? _mqtt;
    private int _disposed;

    public MqttTunnelServer(
        IReadOnlyList<(string DeviceId, string P2PKey)> devices,
        Func<Stream, string, Task> onConnection,
        Action<string> diagnostic)
    {
        _devices = devices;
        _onConnection = onConnection;
        _diagnostic = diagnostic;
    }

    public bool Ready => _mqtt?.Ready == true;

    public void Start(CancellationToken cancellationToken)
    {
        if (_disposed != 0)
        {
            return;
        }

        string[] topics = _devices
            .Where(static device => P2PKeyDerivation.IsValidKey(device.P2PKey))
            .Select(static device => MqttTunnelProtocol.UpTopic(device.DeviceId))
            .ToArray();
        if (topics.Length == 0)
        {
            return;
        }

        var pool = new MqttBrokerPool(
            "lumacraft-mt-pc",
            topics,
            OnPayload,
            _diagnostic);
        _mqtt = pool;
        pool.Start(cancellationToken);
        _diagnostic("MQTT 小文件中继正在并行连接全部公共 broker。");
    }

    private void OnPayload(string topic, byte[] payload, MqttEndpoint source)
    {
        string deviceId = DeviceIdFromTopic(topic);
        if (deviceId.Length == 0)
        {
            return;
        }

        (string DeviceId, string P2PKey)? device = _devices.FirstOrDefault(
            item => string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device is null || !P2PKeyDerivation.IsValidKey(device.Value.P2PKey))
        {
            return;
        }

        byte[] key = MqttTunnelProtocol.DeriveKey(device.Value.P2PKey);
        if (!MqttTunnelProtocol.TryDecodeFrame(key, topic, payload, out MqttTunnelFrame frame))
        {
            _diagnostic($"MQTT 中继解码失败 topic={topic} len={payload.Length}");
            return;
        }


        if (frame.Type == MqttTunnelProtocol.TypeOpen)
        {
            HandleOpen(deviceId, key, frame, source);
            return;
        }

        if (_sessions.TryGetValue(deviceId, out MqttTunnelStream? stream))
        {
            stream.HandleFrame(frame, source);
        }
    }

    private void HandleOpen(
        string deviceId,
        byte[] key,
        MqttTunnelFrame frame,
        MqttEndpoint source)
    {
        // OPEN 会同时从多个 broker 到达：必须原子地“检查 + 创建”，
        // 否则两个线程都会看到 existing=none，失败的一方在 Dispose 时
        // 会向手机发 FIN(seq=0)，把刚建立的有效会话直接关掉。
        MqttTunnelStream? created = null;
        MqttTunnelStream? replaced = null;
        byte replyType;
        string? replyReason = null;
        byte[] replyPayload = [];
        bool negotiated = MqttTunnelProtocol.TryNegotiate(
            frame.Payload,
            out int chunkSize,
            out int windowFrames);
        MqttTunnelProtocol.TryParseTarget(frame.Payload, out string targetHost, out int targetPort);
        lock (_sessionLock)
        {
            MqttTunnelStream? existing = _sessions.GetValueOrDefault(deviceId);
            if (existing is not null && existing.Session != frame.Session)
            {
                // 并行建链时手机可能同时建立直连与 MQTT 隧道：
                // 健康会话优先，落败方的新 OPEN 直接 RESET，避免把正在使用的直连挤掉。
                // 旧会话已失效（fault 或 8 秒无帧）时才允许新会话替换，
                // 这样也保留了“旧版本残留会话不阻塞重连”的 1.2.7 修复。
                if (existing.IsAlive)
                {
                    replyType = MqttTunnelProtocol.TypeReset;
                    replyReason = "已有活跃会话";
                    replyPayload = [];
                    goto Reply;
                }

                if (_sessions.TryRemove(deviceId, out MqttTunnelStream? old))
                {
                    replaced = old;
                }

                existing = null;
            }

            if (existing is not null)
            {
                // 同一会话的重复 OPEN（多个 broker 同时投递）：只回 ACK，不重建。
                replyType = MqttTunnelProtocol.TypeOpenAck;
                replyPayload = MqttTunnelProtocol.EncodeCapabilities(
                    existing.ChunkSize,
                    existing.WindowFrames);
            }
            else
            {
                MqttBrokerPool? mqtt = _mqtt;
                if (mqtt is null || !mqtt.Connected)
                {
                    return;
                }

                var stream = new MqttTunnelStream(
                    mqtt,
                    MqttTunnelProtocol.DownTopic(deviceId),
                    MqttTunnelProtocol.UpTopic(deviceId),
                    key,
                    frame.Session,
                    _diagnostic,
                    onDispose: null,
                    chunkSize: chunkSize,
                    windowFrames: windowFrames,
                    targetHost: targetHost,
                    targetPort: targetPort,
                    replyHost: source.Host,
                    replyPort: source.Port);
                if (!_sessions.TryAdd(deviceId, stream))
                {
                    _ = stream.DisposeAsync();
                    return;
                }

                created = stream;
                replyType = MqttTunnelProtocol.TypeOpenAck;
                if (negotiated)
                {
                    replyPayload = MqttTunnelProtocol.EncodeCapabilities(chunkSize, windowFrames);
                }

                _diagnostic(
                    $"MQTT 小文件中继：手机 {deviceId[..Math.Min(8, deviceId.Length)]} 已建立隧道" +
                    $"（{chunkSize / 1024} KiB × {windowFrames} 帧）" +
                    (replaced is null ? "。" : "，已替换旧会话。"));
            }
        }

        Reply:
        if (replaced is not null)
        {
            _ = replaced.DisposeAsync();
        }

        _ = SendControlAsync(
            key,
            deviceId,
            replyType,
            frame.Session,
            replyReason,
            replyPayload,
            source);
        if (created is null)
        {
            return;
        }

        MqttTunnelStream active = created;
        _ = Task.Run(async () =>
        {
            try
            {
                await _onConnection(active, $"mqtt:{deviceId}").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _diagnostic($"MQTT 中继会话异常：{ex.Message}");
            }
            finally
            {
                // 只移除自己：旧会话的收尾不能误删刚替换上来的新会话。
                _ = ((ICollection<KeyValuePair<string, MqttTunnelStream>>)_sessions).Remove(
                    new KeyValuePair<string, MqttTunnelStream>(deviceId, active));
                await active.DisposeAsync().ConfigureAwait(false);
            }
        });
    }

    private async Task SendControlAsync(
        byte[] key,
        string deviceId,
        byte type,
        uint session,
        string? reason,
        byte[]? payload = null,
        MqttEndpoint? preferred = null)
    {
        MqttBrokerPool? mqtt = _mqtt;
        if (mqtt is null || !mqtt.Connected)
        {
            return;
        }

        try
        {
            byte[] frame = MqttTunnelProtocol.EncodeFrame(
                key,
                MqttTunnelProtocol.DownTopic(deviceId),
                type,
                session,
                0,
                0,
                payload ?? []);
            await mqtt.PublishBestAsync(
                preferred?.Host,
                preferred?.Port ?? 0,
                MqttTunnelProtocol.DownTopic(deviceId),
                frame,
                _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diagnostic($"MQTT 中继发送控制帧失败：{reason ?? ex.Message}");
        }
    }

    private void FaultAll(Exception error)
    {
        foreach (MqttTunnelStream stream in _sessions.Values)
        {
            stream.HandleFrame(new MqttTunnelFrame(
                MqttTunnelProtocol.TypeReset,
                stream.Session,
                0,
                0,
                []));
        }
    }

    private static string DeviceIdFromTopic(string topic)
    {
        const string prefix = "lumacraft/p2p/v3/";
        const string suffix = "/lct1/up";
        if (!topic.StartsWith(prefix, StringComparison.Ordinal) ||
            !topic.EndsWith(suffix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        int length = topic.Length - prefix.Length - suffix.Length;
        if (length <= 0)
        {
            return string.Empty;
        }

        string deviceId = topic.Substring(prefix.Length, length);
        return deviceId.Length is > 0 and <= 64 ? deviceId : string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        FaultAll(new P2PProtocolException(
            "mqtt_tunnel_stopped",
            "MQTT 小文件中继已停止。"));
        MqttBrokerPool? mqtt = Interlocked.Exchange(ref _mqtt, null);
        if (mqtt is not null)
        {
            await mqtt.DisposeAsync().ConfigureAwait(false);
        }

        _cts.Dispose();
    }
}

/// <summary>手机/电脑作为发起方，通过公共 broker 建立 LCT1 隧道。</summary>
public static class MqttTunnelConnector
{
    public static async Task<MqttTunnelStream> ConnectAsync(
        string deviceId,
        string p2pKeyHex,
        Action<string>? diagnostic,
        CancellationToken cancellationToken)
    {
        if (deviceId.Length != 32 || !P2PKeyDerivation.IsValidKey(p2pKeyHex))
        {
            throw new P2PProtocolException(
                "mqtt_tunnel_bad_device",
                "MQTT 中继需要有效的设备 ID 与配对密钥。");
        }

        byte[] key = MqttTunnelProtocol.DeriveKey(p2pKeyHex);
        string upTopic = MqttTunnelProtocol.UpTopic(deviceId);
        string downTopic = MqttTunnelProtocol.DownTopic(deviceId);

        Mqtt311Client mqtt;
        MqttEndpoint endpoint;
        try
        {
            (mqtt, endpoint) = await MqttBrokerRacer.ConnectAsync(
                "lumacraft-mt-ph",
                [downTopic],
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new P2PProtocolException(
                "mqtt_tunnel_unavailable",
                $"公共 MQTT 中继不可用：{ex.Message}",
                ex);
        }

        MqttTunnelStream? stream = null;
        try
        {
            uint session = BinaryPrimitives.ReadUInt32BigEndian(
                RandomNumberGenerator.GetBytes(4));
            if (session == 0)
            {
                session = 1;
            }

            var accepted = new TaskCompletionSource<byte[]>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new List<MqttTunnelFrame>();
            var pendingLock = new object();

            mqtt.StartReadLoop((topic, payload) =>
            {
                if (!string.Equals(topic, downTopic, StringComparison.Ordinal))
                {
                    return;
                }

                if (!MqttTunnelProtocol.TryDecodeFrame(key, topic, payload, out MqttTunnelFrame frame) ||
                    frame.Session != session)
                {
                    return;
                }

                if (frame.Type == MqttTunnelProtocol.TypeOpenAck)
                {
                    accepted.TrySetResult(frame.Payload);
                    return;
                }

                if (frame.Type == MqttTunnelProtocol.TypeReset)
                {
                    accepted.TrySetException(new P2PProtocolException(
                        "mqtt_tunnel_rejected",
                        "电脑拒绝建立 MQTT 中继会话。"));
                    return;
                }

                lock (pendingLock)
                {
                    if (stream is null)
                    {
                        if (pending.Count < 32)
                        {
                            pending.Add(frame);
                        }

                        return;
                    }
                }

                stream.HandleFrame(frame);
            });

            byte[] proposal = MqttTunnelProtocol.EncodeCapabilities(
                MqttTunnelProtocol.InitialChunkSize,
                MqttTunnelProtocol.InitialWindowFrames);
            byte[] ackPayload = await OpenAsync(
                mqtt,
                key,
                upTopic,
                session,
                proposal,
                accepted.Task,
                cancellationToken).ConfigureAwait(false);
            if (!MqttTunnelProtocol.TryNegotiate(ackPayload, out int chunkSize, out int windowFrames))
            {
                chunkSize = MqttTunnelProtocol.DefaultChunkSize;
                windowFrames = MqttTunnelProtocol.DefaultWindowFrames;
            }

            stream = new MqttTunnelStream(
                mqtt,
                upTopic,
                downTopic,
                key,
                session,
                diagnostic,
                () => mqtt.DisposeAsync(),
                chunkSize,
                windowFrames);
            lock (pendingLock)
            {
                foreach (MqttTunnelFrame frame in pending)
                {
                    stream.HandleFrame(frame);
                }

                pending.Clear();
            }

            diagnostic?.Invoke(
                $"MQTT 小文件中继已连接（{endpoint}，{chunkSize / 1024} KiB × {windowFrames} 帧）。");
            return stream;
        }
        catch (OperationCanceledException)
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            await mqtt.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            await mqtt.DisposeAsync().ConfigureAwait(false);
            throw new P2PProtocolException(
                "mqtt_tunnel_open_failed",
                $"MQTT 中继建立失败（{endpoint}）：{ex.Message}",
                ex);
        }
    }

    private static async Task<byte[]> OpenAsync(
        Mqtt311Client mqtt,
        byte[] key,
        string topic,
        uint session,
        byte[] proposal,
        Task<byte[]> accepted,
        CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + MqttTunnelProtocol.OpenTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] frame = MqttTunnelProtocol.EncodeFrame(
                key,
                topic,
                MqttTunnelProtocol.TypeOpen,
                session,
                0,
                0,
                proposal);
            await mqtt.PublishAsync(topic, frame, cancellationToken).ConfigureAwait(false);

            Task completed = await Task.WhenAny(
                accepted,
                Task.Delay(MqttTunnelProtocol.OpenRetryMs, cancellationToken))
                .ConfigureAwait(false);
            if (ReferenceEquals(completed, accepted))
            {
                return await accepted.ConfigureAwait(false);
            }
        }

        throw new P2PProtocolException(
            "mqtt_tunnel_open_timeout",
            "MQTT 中继等待电脑响应超时。");
    }
}
