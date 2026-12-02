using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// LCU2：在 UDP 上提供有序、可靠字节流，供 LCP2（LCF2 帧）直接复用。
/// 包头 20 字节，大端；单个数据报 ≤ 1200 字节，避免 IP 分片。
/// </summary>
public static class P2PUdpProtocol
{
    public const int HeaderBytes = 20;
    public const int MaxPayload = 1180;
    public const uint Magic = 0x4C435532; // "LCU2"

    public const byte TypeSyn = 1;
    public const byte TypeSynAck = 2;
    public const byte TypeData = 3;
    public const byte TypeAck = 4;
    public const byte TypeFin = 5;
    public const byte TypeRst = 6;
    public const byte TypeProbe = 7;
    public const byte TypeProbeAck = 8;

    public const int MaxWindowSegments = 128;
    public const int MaxOutOfOrderSegments = 1024;
    public const int MaxReadQueue = 1024;

    public static byte[] Encode(
        byte type,
        ushort connectionId,
        uint seq,
        uint ack,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
        {
            throw new ArgumentException("LCU2 payload 超过上限。", nameof(payload));
        }

        var packet = new byte[HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), Magic);
        packet[4] = type;
        packet[5] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), connectionId);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), ack);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(16, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(18, 2), (ushort)payload.Length);
        payload.CopyTo(packet.AsSpan(HeaderBytes));
        return packet;
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out UdpDatagram parsed)
    {
        parsed = default;
        if (data.Length < HeaderBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(data[..4]) != Magic ||
            data[5] != 0)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(18, 2));
        if (length != data.Length - HeaderBytes || length > MaxPayload)
        {
            return false;
        }

        byte type = data[4];
        if (type is < TypeSyn or > TypeProbeAck)
        {
            return false;
        }

        parsed = new UdpDatagram(
            type,
            BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2)),
            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4)),
            data[HeaderBytes..].ToArray());
        return true;
    }
}

/// <summary>解析后的 LCU2 数据报。</summary>
public readonly record struct UdpDatagram(
    byte Type,
    ushort ConnectionId,
    uint Seq,
    uint Ack,
    byte[] Payload);

/// <summary>
/// 一个 UDP socket 上的连接分发器：处理 PROBE/STUN 之外的 SYN、按远端地址路由 LCU2 包，
/// 并维护每连接的 <see cref="ReliableUdpStream"/>。
/// </summary>
public sealed class UdpConnectionDispatcher : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<IPEndPoint, ReliableUdpStream> _connections = new();
    private readonly object _sendLock = new();
    private readonly Task _receiveTask;
    private int _disposed;

    /// <summary>收到 PROBE/PROBE_ACK（打洞）时触发，参数为远端地址与 16 字节 session。</summary>
    public event Action<IPEndPoint, byte[]>? ProbeReceived;

    /// <summary>接受一个 SYN 后触发；调用方负责读取/写入该流。</summary>
    public event Func<IPEndPoint, ReliableUdpStream, Task>? Accepted;

    public UdpConnectionDispatcher(Socket socket)
    {
        _socket = socket;
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public Socket Socket => _socket;

    public void Send(IPEndPoint remote, byte[] packet)
    {
        lock (_sendLock)
        {
            try
            {
                _socket.SendTo(packet, remote);
            }
            catch (SocketException)
            {
                // UDP 发送失败不终止整个监听；重传逻辑会再次尝试。
            }
            catch (ObjectDisposedException)
            {
                // 已停止。
            }
        }
    }

    public async Task<ReliableUdpStream> ConnectAsync(
        IPEndPoint remote,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ushort connectionId = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue + 1);
        var stream = new ReliableUdpStream(this, remote, connectionId, isClient: true);
        _connections[remote] = stream;
        try
        {
            await stream.StartClientAsync(timeout, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            _connections.TryRemove(remote, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal void Remove(ReliableUdpStream stream)
    {
        _connections.TryRemove(stream.Remote, out _);
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65535];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(
                    buffer,
                    SocketFlags.None,
                    any,
                    _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (_cts.IsCancellationRequested)
                {
                    break;
                }

                // ICMP 端口不可达等错误：短暂退避，不中断监听。
                _ = ex;
                await Task.Delay(20).ConfigureAwait(false);
                continue;
            }

            if (result.ReceivedBytes <= 0 ||
                !P2PUdpProtocol.TryParse(buffer.AsSpan(0, result.ReceivedBytes), out UdpDatagram datagram))
            {
                continue;
            }

            IPEndPoint remote = (IPEndPoint)result.RemoteEndPoint;
            if (datagram.Type is P2PUdpProtocol.TypeProbe or P2PUdpProtocol.TypeProbeAck)
            {
                ProbeReceived?.Invoke(remote, datagram.Payload);
                continue;
            }

            if (datagram.Type == P2PUdpProtocol.TypeSyn)
            {
                if (!_connections.ContainsKey(remote))
                {
                    var stream = new ReliableUdpStream(
                        this,
                        remote,
                        datagram.ConnectionId,
                        isClient: false);
                    if (_connections.TryAdd(remote, stream))
                    {
                        stream.AcceptSyn();
                        Func<IPEndPoint, ReliableUdpStream, Task>? accepted = Accepted;
                        if (accepted is not null)
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await accepted(remote, stream).ConfigureAwait(false);
                                }
                                finally
                                {
                                    await stream.DisposeAsync().ConfigureAwait(false);
                                }
                            });
                        }
                    }
                }
                else if (_connections.TryGetValue(remote, out ReliableUdpStream? existing))
                {
                    existing.AcceptSyn();
                }

                continue;
            }

            if (_connections.TryGetValue(remote, out ReliableUdpStream? connection))
            {
                connection.HandleDatagram(datagram);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        foreach (ReliableUdpStream stream in _connections.Values)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        _connections.Clear();
        try
        {
            await _receiveTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }

        _cts.Dispose();
    }
}

/// <summary>
/// 一个 LCU2 连接的可靠字节流。读端是有界 Channel，写端为滑动窗口 + 重传。
/// </summary>
public sealed class ReliableUdpStream : Stream
{
    private sealed class Segment
    {
        public required byte[] Data;
        public long LastSentMs;
        public int Retries;
    }

    private readonly UdpConnectionDispatcher _dispatcher;
    private readonly IPEndPoint _remote;
    private readonly ushort _connectionId;
    private readonly bool _isClient;
    private readonly Channel<byte[]> _readQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(P2PUdpProtocol.MaxReadQueue)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly SortedDictionary<uint, Segment> _unacked = new();
    private readonly SortedDictionary<uint, byte[]> _outOfOrder = new();
    private readonly SemaphoreSlim _ackSignal = new(0);
    private readonly object _stateLock = new();
    private readonly TaskCompletionSource<bool> _syn = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _timerTask;
    private byte[]? _currentRead;
    private int _currentReadOffset;
    private uint _sendNextSeq;
    private uint _recvNext;
    private uint? _finSeq;
    private long _lastReceiveMs = Environment.TickCount64;
    private long _lastSendMs = Environment.TickCount64;
    private Exception? _fault;
    private bool _remoteFin;
    private bool _established;
    private int _disposed;

    internal ReliableUdpStream(
        UdpConnectionDispatcher dispatcher,
        IPEndPoint remote,
        ushort connectionId,
        bool isClient)
    {
        _dispatcher = dispatcher;
        _remote = remote;
        _connectionId = connectionId;
        _isClient = isClient;
        _timerTask = Task.Run(TimerLoopAsync);
    }

    public IPEndPoint Remote => _remote;
    public ushort ConnectionId => _connectionId;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal async Task StartClientAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!_syn.Task.IsCompleted && Environment.TickCount64 < deadline)
        {
            Send(P2PUdpProtocol.TypeSyn, 0, 0, ReadOnlySpan<byte>.Empty);
            try
            {
                await _syn.Task.WaitAsync(TimeSpan.FromMilliseconds(300), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                // SYN 丢包：重发，直到总超时。
            }
        }

        throw new P2PProtocolException("syn_timeout", "UDP 打洞后连接电脑超时。");
    }

    internal void AcceptSyn()
    {
        lock (_stateLock)
        {
            if (_established)
            {
                Send(P2PUdpProtocol.TypeSynAck, 0, _recvNext, ReadOnlySpan<byte>.Empty);
                return;
            }

            _established = true;
        }

        Send(P2PUdpProtocol.TypeSynAck, 0, _recvNext, ReadOnlySpan<byte>.Empty);
    }

    internal void HandleDatagram(UdpDatagram datagram)
    {
        if (datagram.ConnectionId != _connectionId)
        {
            return;
        }

        _lastReceiveMs = Environment.TickCount64;
        switch (datagram.Type)
        {
            case P2PUdpProtocol.TypeSynAck when _isClient:
                lock (_stateLock)
                {
                    _established = true;
                }

                _syn.TrySetResult(true);
                break;

            case P2PUdpProtocol.TypeData:
                HandleData(datagram);
                break;

            case P2PUdpProtocol.TypeAck:
                HandleAck(datagram.Ack);
                break;

            case P2PUdpProtocol.TypeFin:
                HandleFin(datagram.Seq);
                break;

            case P2PUdpProtocol.TypeRst:
                Fault(new P2PProtocolException("peer_reset", "对方已重置 UDP 连接。"));
                break;
        }
    }

    private void HandleData(UdpDatagram datagram)
    {
        lock (_stateLock)
        {
            if (_fault is not null)
            {
                return;
            }

            if (datagram.Seq == _recvNext)
            {
                Deliver(datagram.Payload);
                _recvNext += (uint)datagram.Payload.Length;
                while (_outOfOrder.TryGetValue(_recvNext, out byte[]? next))
                {
                    _outOfOrder.Remove(_recvNext);
                    Deliver(next);
                    _recvNext += (uint)next.Length;
                }
            }
            else if (datagram.Seq > _recvNext)
            {
                if (_outOfOrder.Count < P2PUdpProtocol.MaxOutOfOrderSegments &&
                    !_outOfOrder.ContainsKey(datagram.Seq))
                {
                    _outOfOrder[datagram.Seq] = datagram.Payload;
                }
            }
            // seq < _recvNext：重复包，只回 ACK。

            if (_finSeq is uint finSeq && _recvNext >= finSeq && _outOfOrder.Count == 0)
            {
                _remoteFin = true;
                _readQueue.Writer.TryComplete();
            }
        }

        Send(P2PUdpProtocol.TypeAck, 0, _recvNext, ReadOnlySpan<byte>.Empty);
    }

    private void Deliver(byte[] payload)
    {
        if (payload.Length == 0)
        {
            return;
        }

        if (!_readQueue.Writer.TryWrite(payload))
        {
            // 读端落后：丢弃，依靠重传恢复（发送端未收到 ACK 会重发）。
            _outOfOrder.Clear();
            Fault(new P2PProtocolException("receive_overflow", "UDP 接收缓冲溢出。"));
        }
    }

    private void HandleAck(uint ack)
    {
        lock (_stateLock)
        {
            List<uint>? remove = null;
            foreach ((uint seq, Segment segment) in _unacked)
            {
                if (seq + (uint)segment.Data.Length <= ack)
                {
                    (remove ??= []).Add(seq);
                }
                else
                {
                    break;
                }
            }

            if (remove is not null)
            {
                foreach (uint seq in remove)
                {
                    _unacked.Remove(seq);
                }

                _ackSignal.Release();
            }
        }
    }

    private void HandleFin(uint seq)
    {
        lock (_stateLock)
        {
            _finSeq = seq;
            if (_recvNext >= seq && _outOfOrder.Count == 0)
            {
                _remoteFin = true;
                _readQueue.Writer.TryComplete();
            }
        }

        Send(P2PUdpProtocol.TypeAck, 0, _recvNext, ReadOnlySpan<byte>.Empty);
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

        _syn.TrySetException(error);
        _readQueue.Writer.TryComplete(error);
        _ackSignal.Release();
        try
        {
            Send(P2PUdpProtocol.TypeRst, _sendNextSeq, _recvNext, ReadOnlySpan<byte>.Empty);
        }
        catch (Exception)
        {
            // 对方可能已离线。
        }

        _cts.Cancel();
    }

    private void Send(byte type, uint seq, uint ack, ReadOnlySpan<byte> payload)
    {
        _lastSendMs = Environment.TickCount64;
        _dispatcher.Send(_remote, P2PUdpProtocol.Encode(type, _connectionId, seq, ack, payload));
    }

    private async Task TimerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(50, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long now = Environment.TickCount64;
            var resend = new List<(uint Seq, Segment Segment)>();
            lock (_stateLock)
            {
                if (_fault is not null)
                {
                    break;
                }

                foreach ((uint seq, Segment segment) in _unacked)
                {
                    long rto = Math.Min(2000, 300L << Math.Min(segment.Retries, 3));
                    if (now - segment.LastSentMs >= rto)
                    {
                        if (segment.Retries >= 10)
                        {
                            Fault(new P2PProtocolException("retry_exceeded", "UDP 重传超过上限。"));
                            break;
                        }

                        segment.Retries++;
                        segment.LastSentMs = now;
                        resend.Add((seq, segment));
                    }
                }

                if (_unacked.Count == 0 && now - _lastSendMs >= 10_000)
                {
                    Send(P2PUdpProtocol.TypeAck, 0, _recvNext, ReadOnlySpan<byte>.Empty);
                }

                if (now - _lastReceiveMs >= 60_000)
                {
                    Fault(new P2PProtocolException("idle_timeout", "UDP 连接空闲超时。"));
                }
            }

            foreach ((uint seq, Segment segment) in resend)
            {
                Send(P2PUdpProtocol.TypeData, seq, _recvNext, segment.Data);
            }
        }
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_currentRead is not null && _currentReadOffset < _currentRead.Length)
            {
                int count = Math.Min(buffer.Length, _currentRead.Length - _currentReadOffset);
                _currentRead.AsSpan(_currentReadOffset, count).CopyTo(buffer.Span);
                _currentReadOffset += count;
                if (_currentReadOffset >= _currentRead.Length)
                {
                    _currentRead = null;
                    _currentReadOffset = 0;
                }

                return count;
            }

            if (_fault is not null)
            {
                throw _fault;
            }

            // 先尝试取出已排队数据，再判断 FIN；否则 FIN 早到会丢掉末尾数据。
            if (_readQueue.Reader.TryRead(out byte[]? pending))
            {
                _currentRead = pending;
                _currentReadOffset = 0;
                continue;
            }

            if (_remoteFin)
            {
                return 0;
            }

            try
            {
                _currentRead = await _readQueue.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                _currentReadOffset = 0;
            }
            catch (ChannelClosedException)
            {
                if (_fault is not null)
                {
                    throw _fault;
                }

                return 0;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (!_established)
        {
            await _syn.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        int offset = 0;
        while (offset < buffer.Length)
        {
            if (_fault is not null)
            {
                throw _fault;
            }

            while (true)
            {
                lock (_stateLock)
                {
                    if (_fault is not null)
                    {
                        throw _fault;
                    }

                    if (_unacked.Count < P2PUdpProtocol.MaxWindowSegments)
                    {
                        break;
                    }
                }

                try
                {
                    await _ackSignal.WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 窗口仍满：继续等待；定时器负责重传与超限报错。
                }
            }

            int count = Math.Min(P2PUdpProtocol.MaxPayload, buffer.Length - offset);
            byte[] segment = buffer.Slice(offset, count).ToArray();
            uint seq;
            lock (_stateLock)
            {
                if (_fault is not null)
                {
                    throw _fault;
                }

                seq = _sendNextSeq;
                _sendNextSeq += (uint)count;
                _unacked[seq] = new Segment
                {
                    Data = segment,
                    LastSentMs = Environment.TickCount64,
                };
            }

            Send(P2PUdpProtocol.TypeData, seq, _recvNext, segment);
            offset += count;

            if (_unacked.Count >= P2PUdpProtocol.MaxWindowSegments)
            {
                try
                {
                    await _ackSignal.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 继续重试窗口检查；定时器负责重传与超限报错。
                }
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    public override void Flush()
    {
        // LCU2 每个数据报立即发送；Flush 无需等待。
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                Send(P2PUdpProtocol.TypeFin, _sendNextSeq, _recvNext, ReadOnlySpan<byte>.Empty);
            }
            catch (Exception)
            {
                // 尽力而为。
            }

            _cts.Cancel();
            _readQueue.Writer.TryComplete();
            _dispatcher.Remove(this);
            _cts.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // 先等未确认数据排空（最多 2 秒），否则最后一帧可能因关闭而丢失。
            long deadline = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < deadline)
            {
                lock (_stateLock)
                {
                    if (_unacked.Count == 0 || _fault is not null)
                    {
                        break;
                    }
                }

                await Task.Delay(20).ConfigureAwait(false);
            }

            try
            {
                Send(P2PUdpProtocol.TypeFin, _sendNextSeq, _recvNext, ReadOnlySpan<byte>.Empty);
                await Task.Delay(80).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 尽力而为。
            }

            _cts.Cancel();
            _readQueue.Writer.TryComplete();
            _dispatcher.Remove(this);
            try
            {
                await _timerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }

            _cts.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>STUN（RFC 5389）绑定请求客户端，只依赖 BCL。</summary>
public static class StunClient
{
    public static readonly (string Host, int Port)[] DefaultServers =
    [
        ("stun.miwifi.com", 3478),
        ("stun.qq.com", 3478),
        ("stun.chat.bilibili.com", 3478),
        ("stun.l.google.com", 19302),
        ("stun.cloudflare.com", 3478),
        ("stun.nextcloud.com", 443),
    ];

    private const uint MagicCookie = 0x2112A442;

    public static async Task<IPEndPoint?> DiscoverAsync(
        Socket socket,
        IReadOnlyList<(string Host, int Port)>? servers,
        TimeSpan totalTimeout,
        CancellationToken cancellationToken)
    {
        servers ??= DefaultServers;
        long deadline = Environment.TickCount64 + (long)totalTimeout.TotalMilliseconds;
        foreach ((string host, int port) in servers)
        {
            if (Environment.TickCount64 >= deadline)
            {
                break;
            }

            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                continue;
            }

            IPAddress? address = addresses.FirstOrDefault(
                static item => item.AddressFamily == AddressFamily.InterNetwork);
            if (address is null)
            {
                continue;
            }

            byte[] transactionId = RandomNumberGenerator.GetBytes(12);
            byte[] request = BuildBindingRequest(transactionId);
            IPEndPoint server = new(address, port);
            try
            {
                await socket.SendToAsync(request, SocketFlags.None, server, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SocketException)
            {
                continue;
            }

            long serverDeadline = Math.Min(deadline, Environment.TickCount64 + 800);
            var buffer = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (Environment.TickCount64 < serverDeadline)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromMilliseconds(
                    Math.Max(50, serverDeadline - Environment.TickCount64)));
                try
                {
                    SocketReceiveFromResult result = await socket.ReceiveFromAsync(
                        buffer,
                        SocketFlags.None,
                        any,
                        cts.Token).ConfigureAwait(false);
                    if (TryParseBindingResponse(
                        buffer.AsSpan(0, result.ReceivedBytes),
                        transactionId,
                        out IPEndPoint? mapped))
                    {
                        return mapped;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
            }
        }

        return null;
    }

    /// <summary>发送一个不等待响应的 STUN 请求，保持 NAT 映射活跃（响应由 UDP 分发器忽略）。</summary>
    public static async Task SendKeepAliveAsync(
        Socket socket,
        CancellationToken cancellationToken)
    {
        foreach ((string host, int port) in DefaultServers)
        {
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken)
                    .ConfigureAwait(false);
                IPAddress? address = addresses.FirstOrDefault(
                    static item => item.AddressFamily == AddressFamily.InterNetwork);
                if (address is null)
                {
                    continue;
                }

                byte[] request = BuildBindingRequest(RandomNumberGenerator.GetBytes(12));
                await socket.SendToAsync(
                    request,
                    SocketFlags.None,
                    new IPEndPoint(address, port),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                // 尝试下一个服务器。
            }
        }
    }

    private static byte[] BuildBindingRequest(byte[] transactionId)
    {
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));
        return packet;
    }

    private static bool TryParseBindingResponse(
        ReadOnlySpan<byte> data,
        byte[] transactionId,
        out IPEndPoint? mapped)
    {
        mapped = null;
        if (data.Length < 20 ||
            BinaryPrimitives.ReadUInt16BigEndian(data[..2]) != 0x0101 ||
            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)) != MagicCookie ||
            !data.Slice(8, 12).SequenceEqual(transactionId))
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        int end = Math.Min(data.Length, 20 + length);
        int offset = 20;
        while (offset + 4 <= end)
        {
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            int attributeLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            int valueOffset = offset + 4;
            if (valueOffset + attributeLength > end)
            {
                break;
            }

            ReadOnlySpan<byte> value = data.Slice(valueOffset, attributeLength);
            if ((type == 0x0020 || type == 0x0001) &&
                TryParseMappedAddress(value, type == 0x0020, transactionId, out mapped))
            {
                return true;
            }

            offset = valueOffset + ((attributeLength + 3) & ~3);
        }

        return false;
    }

    private static bool TryParseMappedAddress(
        ReadOnlySpan<byte> value,
        bool xor,
        byte[] transactionId,
        out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (value.Length < 8)
        {
            return false;
        }

        int family = value[1];
        int port = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2, 2));
        if (xor)
        {
            port ^= 0x2112;
        }

        if (family == 0x01 && value.Length >= 8)
        {
            Span<byte> address = stackalloc byte[4];
            value.Slice(4, 4).CopyTo(address);
            if (xor)
            {
                address[0] ^= 0x21;
                address[1] ^= 0x12;
                address[2] ^= 0xA4;
                address[3] ^= 0x42;
            }

            endpoint = new IPEndPoint(new IPAddress(address), port);
            return endpoint.Port is > 0 and <= 65535;
        }

        if (family == 0x02 && value.Length >= 20)
        {
            Span<byte> address = stackalloc byte[16];
            value.Slice(4, 16).CopyTo(address);
            if (xor)
            {
                ReadOnlySpan<byte> mask = [
                    0x21, 0x12, 0xA4, 0x42,
                    transactionId[0], transactionId[1], transactionId[2], transactionId[3],
                    transactionId[4], transactionId[5], transactionId[6], transactionId[7],
                    transactionId[8], transactionId[9], transactionId[10], transactionId[11],
                ];
                for (int i = 0; i < 16; i++)
                {
                    address[i] ^= mask[i];
                }
            }

            endpoint = new IPEndPoint(new IPAddress(address), port);
            return endpoint.Port is > 0 and <= 65535;
        }

        return false;
    }
}
