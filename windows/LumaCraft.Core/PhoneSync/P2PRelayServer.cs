using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LumaCraft.Core.PhoneSync;

/// <summary>中继服务配置。</summary>
public sealed class P2PRelayServerOptions
{
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    public int Port { get; init; } = P2PProtocol.DefaultRelayPort;

    public int MaxRooms { get; init; } = P2PProtocol.MaxRelayRooms;

    public TimeSpan RoomWaitTimeout { get; init; } = P2PProtocol.RelayRoomWaitTimeout;

    public TimeSpan HandshakeTimeout { get; init; } = P2PProtocol.RelayHandshakeTimeout;
}

/// <summary>
/// 中继首行解析：<c>LCP2-RELAY &lt;room&gt; &lt;role&gt;\n</c>。
/// room 为 8 位十六进制（规范化为小写），role 只能是 pc / phone。
/// </summary>
public static class RelayHandshakeParser
{
    public const string Prefix = "LCP2-RELAY";

    /// <summary>解析首行；失败时 error 给出原因。</summary>
    public static bool TryParse(string? line, out string room, out string role, out string? error)
    {
        room = string.Empty;
        role = string.Empty;
        error = null;

        string value = (line ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "中继首行为空。";
            return false;
        }

        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            error = "中继首行格式必须是 LCP2-RELAY <room> <role>。";
            return false;
        }

        if (!P2PKeyDerivation.IsHex(parts[1], P2PProtocol.RelayRoomHexLength))
        {
            error = "中继房间号必须是 8 位十六进制。";
            return false;
        }

        string parsedRole = parts[2].ToLowerInvariant();
        if (parsedRole is not ("pc" or "phone"))
        {
            error = "中继角色只能是 pc 或 phone。";
            return false;
        }

        room = parts[1].ToLowerInvariant();
        role = parsedRole;
        return true;
    }

    /// <summary>
    /// 逐字节读取一行（不预读 LCP2 帧），最多 <paramref name="maxBytes"/> 字节：
    /// 忽略 CR，遇 LF 结束。连接断开抛出 <see cref="IOException"/>。
    /// </summary>
    public static async Task<string> ReadLineAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        var builder = new StringBuilder(32);
        var single = new byte[1];
        int count = 0;

        while (true)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("中继连接在首行结束前断开。");
            }

            count++;
            if (count > maxBytes)
            {
                throw new P2PProtocolException("relay_line_too_long", "中继首行过长。");
            }

            byte value = single[0];
            if (value == (byte)'\n')
            {
                break;
            }

            if (value != (byte)'\r')
            {
                builder.Append((char)value);
            }
        }

        return builder.ToString();
    }
}

/// <summary>
/// LCP2 中继服务（docs/p2p-v2.md 4）：只按房间号转发字节，不解析 LCP2 明文。
/// 每个房间最多两个连接（pc / phone）；先到者收到 WAIT，配对成功后双方收到 OK。
/// 房间 60 秒没有第二方加入即关闭；每房间最多两个连接。
/// </summary>
public sealed class P2PRelayServer : IDisposable
{
    private readonly object _sync = new();
    private readonly P2PRelayServerOptions _options;
    private readonly Dictionary<string, RelayRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<TcpClient> _clients = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private bool _running;
    private bool _disposed;

    public P2PRelayServer(P2PRelayServerOptions? options = null)
    {
        _options = options ?? new P2PRelayServerOptions();
        if (_options.Port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "中继端口必须位于 0..65535。");
        }
    }

    /// <summary>实际监听端口（Start 之前为配置值；端口 0 时 Start 后为系统分配值）。</summary>
    public int Port { get; private set; }

    /// <summary>非致命诊断信息。</summary>
    public event Action<string>? Diagnostic;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _running;
            }
        }
    }

    /// <summary>启动监听；失败返回 false 并给出原因，不抛异常。</summary>
    public bool Start(out string? error)
    {
        error = null;
        lock (_sync)
        {
            if (_disposed)
            {
                error = "中继服务已释放。";
                return false;
            }

            if (_running)
            {
                return true;
            }

            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(_options.BindAddress, _options.Port);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _listener = listener;
                _cts = new CancellationTokenSource();
                _running = true;
                CancellationToken token = _cts.Token;
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
            {
                error = $"无法监听中继端口 {_options.Port}：{ex.Message}";
                try
                {
                    listener?.Stop();
                }
                catch (Exception)
                {
                    // 已停止
                }

                _listener = null;
                _running = false;
                return false;
            }
        }
    }

    /// <summary>停止监听并关闭所有房间连接。</summary>
    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;
        var clients = new List<TcpClient>();

        lock (_sync)
        {
            if (!_running && _listener is null)
            {
                return;
            }

            _running = false;
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            acceptTask = _acceptTask;
            _acceptTask = null;
            clients.AddRange(_clients);
            _clients.Clear();

            foreach (RelayRoom room in _rooms.Values)
            {
                room.Second.TrySetResult(null);
                room.SessionCompleted.TrySetResult();
            }

            _rooms.Clear();
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        try
        {
            listener?.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // 已停止
        }

        foreach (TcpClient client in clients)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 关闭失败忽略
            }
        }

        try
        {
            acceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 停止期间的取消/IO 异常属于预期
        }

        cts?.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex)
            {
                RaiseDiagnostic($"接受中继连接失败：{ex.Message}");
                try
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            lock (_sync)
            {
                if (!_running)
                {
                    client.Dispose();
                    break;
                }

                _clients.Add(client);
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        NetworkStream? stream = null;
        try
        {
            client.NoDelay = true;
            stream = client.GetStream();

            string line;
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                handshakeCts.CancelAfter(_options.HandshakeTimeout);
                try
                {
                    line = await RelayHandshakeParser.ReadLineAsync(
                        stream, P2PProtocol.MaxRelayLineBytes, handshakeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await TryWriteLineAsync(stream, "LCP2-RELAY ERROR timeout\n").ConfigureAwait(false);
                    return;
                }
                catch (P2PProtocolException)
                {
                    await TryWriteLineAsync(stream, "LCP2-RELAY ERROR bad_request\n").ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (!RelayHandshakeParser.TryParse(line, out string roomCode, out string role, out _))
            {
                await TryWriteLineAsync(stream, "LCP2-RELAY ERROR bad_request\n").ConfigureAwait(false);
                return;
            }

            bool isFirst = false;
            bool rejected = false;
            RelayRoom? room = null;
            lock (_sync)
            {
                if (_rooms.TryGetValue(roomCode, out RelayRoom? existing))
                {
                    if (existing.SecondAttached || existing.Closed)
                    {
                        rejected = true;
                    }
                    else
                    {
                        existing.SecondAttached = true;
                        room = existing;
                    }
                }
                else if (_rooms.Count >= _options.MaxRooms)
                {
                    rejected = true;
                }
                else
                {
                    room = new RelayRoom(roomCode);
                    room.First = client;
                    _rooms[roomCode] = room;
                    isFirst = true;
                }
            }

            if (rejected || room is null)
            {
                await TryWriteLineAsync(stream, "LCP2-RELAY ERROR full\n").ConfigureAwait(false);
                return;
            }

            if (!isFirst)
            {
                if (room.Closed || room.First is null)
                {
                    await TryWriteLineAsync(stream, "LCP2-RELAY ERROR full\n").ConfigureAwait(false);
                    return;
                }

                await TryWriteLineAsync(stream, "LCP2-RELAY OK\n").ConfigureAwait(false);
                room.Second.TrySetResult(client);
                try
                {
                    await room.SessionCompleted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 服务停止
                }

                return;
            }

            await TryWriteLineAsync(stream, "LCP2-RELAY WAIT\n").ConfigureAwait(false);

            TcpClient? second;
            try
            {
                second = await room.Second.Task.WaitAsync(_options.RoomWaitTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                second = null;
            }
            catch (OperationCanceledException)
            {
                second = null;
            }

            if (second is null)
            {
                CloseRoom(room);
                return;
            }

            await TryWriteLineAsync(stream, "LCP2-RELAY OK\n").ConfigureAwait(false);

            NetworkStream secondStream;
            try
            {
                secondStream = second.GetStream();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                CloseRoom(room);
                return;
            }

            await PumpAsync(stream, secondStream, cancellationToken).ConfigureAwait(false);
            CloseRoom(room);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException or P2PProtocolException)
        {
            // 客户端断开 / 服务停止属于正常路径
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"中继连接处理失败：{ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                _clients.Remove(client);
            }

            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 关闭失败忽略
            }
        }
    }

    private void CloseRoom(RelayRoom room)
    {
        lock (_sync)
        {
            room.Closed = true;
            if (_rooms.TryGetValue(room.Room, out RelayRoom? existing) && ReferenceEquals(existing, room))
            {
                _rooms.Remove(room.Room);
            }
        }

        room.Second.TrySetResult(null);
        room.SessionCompleted.TrySetResult();
    }

    private static async Task PumpAsync(
        NetworkStream first,
        NetworkStream second,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task forward = CopyAsync(first, second, linked.Token);
        Task backward = CopyAsync(second, first, linked.Token);

        await Task.WhenAny(forward, backward).ConfigureAwait(false);
        linked.Cancel();

        // 关闭两端 socket 以唤醒另一方向阻塞中的读取
        try
        {
            first.Close();
        }
        catch (Exception)
        {
            // 已关闭
        }

        try
        {
            second.Close();
        }
        catch (Exception)
        {
            // 已关闭
        }

        try
        {
            await Task.WhenAll(forward, backward).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException
                                       or IOException or SocketException or ObjectDisposedException)
        {
            // 对端关闭 / 取消
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                       or ObjectDisposedException)
        {
            // 任一方向结束都会关闭两端
        }
    }

    private static async Task TryWriteLineAsync(NetworkStream stream, string line)
    {
        try
        {
            byte[] bytes = Encoding.ASCII.GetBytes(line);
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // 客户端已断开
        }
    }

    private void RaiseDiagnostic(string message)
    {
        Action<string>? handler = Diagnostic;
        if (handler is null)
        {
            return;
        }

        foreach (Action<string> subscriber in handler.GetInvocationList().Cast<Action<string>>())
        {
            try
            {
                subscriber(message);
            }
            catch (Exception)
            {
                // 诊断回调不得影响中继
            }
        }
    }

    private sealed class RelayRoom
    {
        public RelayRoom(string room)
        {
            Room = room;
        }

        public string Room { get; }

        public TcpClient? First { get; set; }

        public bool SecondAttached { get; set; }

        public bool Closed { get; set; }

        public TaskCompletionSource<TcpClient?> Second { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SessionCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
