using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// P2P v3 信令加密：signalKey = HMAC-SHA256(p2pKey, "LumaCraft-P2P-Signal-Key-v3")，
/// 载荷 = version(3) || nonce(12) || AES-256-GCM 密文 || tag(16)，Base64 后走 MQTT。
/// AAD 绑定主题，防止把某设备的候选挪到另一个主题。
/// </summary>
public static class P2PSignalCrypto
{
    private const byte Version = 3;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public static byte[] DeriveSignalKey(string p2pKeyHex)
    {
        byte[] p2pKey = P2PKeyDerivation.HexToBytes(p2pKeyHex);
        return HMACSHA256.HashData(
            p2pKey,
            Encoding.UTF8.GetBytes("LumaCraft-P2P-Signal-Key-v3"));
    }

    public static string EncryptSignal(byte[] signalKey, string topic, string json)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] plaintext = Encoding.UTF8.GetBytes(json);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagBytes];
        byte[] aad = Encoding.UTF8.GetBytes($"{topic}|{Version}");
        using (var aes = new AesGcm(signalKey, TagBytes))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }

        byte[] payload = new byte[1 + NonceBytes + ciphertext.Length + TagBytes];
        payload[0] = Version;
        nonce.CopyTo(payload.AsSpan(1, NonceBytes));
        ciphertext.CopyTo(payload.AsSpan(1 + NonceBytes));
        tag.CopyTo(payload.AsSpan(1 + NonceBytes + ciphertext.Length));
        return Convert.ToBase64String(payload);
    }

    public static bool TryDecryptSignal(
        byte[] signalKey,
        string topic,
        string base64,
        out string json)
    {
        json = string.Empty;
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (payload.Length < 1 + NonceBytes + TagBytes || payload[0] != Version)
        {
            return false;
        }

        ReadOnlySpan<byte> nonce = payload.AsSpan(1, NonceBytes);
        ReadOnlySpan<byte> ciphertext = payload.AsSpan(
            1 + NonceBytes,
            payload.Length - 1 - NonceBytes - TagBytes);
        ReadOnlySpan<byte> tag = payload.AsSpan(payload.Length - TagBytes);
        byte[] plaintext = new byte[ciphertext.Length];
        byte[] aad = Encoding.UTF8.GetBytes($"{topic}|{Version}");
        try
        {
            using var aes = new AesGcm(signalKey, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        json = Encoding.UTF8.GetString(plaintext);
        return true;
    }
}

/// <summary>候选地址。</summary>
public readonly record struct P2PCandidate(string Ip, int Port, string Kind)
{
    public IPEndPoint ToEndPoint()
    {
        return new IPEndPoint(IPAddress.Parse(Ip), Port);
    }
}

/// <summary>信令明文。</summary>
public sealed class P2PSignalMessage
{
    public int V { get; set; } = 3;
    /// <summary>candidates / discover / endpoints；旧版本缺失时按 candidates 处理。</summary>
    public string Type { get; set; } = "candidates";
    public string Role { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string Session { get; set; } = string.Empty;
    public long Ts { get; set; }
    public int HttpPort { get; set; }
    // camelCase 策略会把 P2PPort 写成 "p2PPort"，与手机端约定的 "p2pPort" 不一致。
    [JsonPropertyName("p2pPort")]
    public int P2PPort { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public List<P2PCandidate> Candidates { get; set; } = [];
}

/// <summary>
/// 极简 MQTT 3.1.1 客户端（QoS0、clean session、无用户名）。
/// 只实现信令所需：CONNECT、SUBSCRIBE、PUBLISH、PINGREQ，避免引入第三方依赖。
/// </summary>
public sealed class Mqtt311Client : IAsyncDisposable, IMqttTunnelPublisher
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _client;
    private Stream? _stream;
    private Task? _readTask;
    private Task? _pingTask;
    private int _packetId;
    private int _disposed;
    private long _lastReceivedMs = Environment.TickCount64;
    private volatile bool _readLoopStarted;
    private volatile bool _readLoopRunning;

    public bool Connected => _stream is not null && _client?.Connected == true &&
        (!_readLoopStarted || _readLoopRunning);

    /// <summary>最近一次收到任意 MQTT 报文的时间（用于判断连接是否假活）。</summary>
    public long LastReceivedMs => Interlocked.Read(ref _lastReceivedMs);

    public Task ConnectAsync(
        string host,
        int port,
        string clientId,
        CancellationToken cancellationToken)
    {
        return ConnectAsync(host, port, clientId, false, TimeSpan.FromSeconds(6), cancellationToken);
    }

    public Task ConnectAsync(
        string host,
        int port,
        string clientId,
        bool useTls,
        CancellationToken cancellationToken)
    {
        return ConnectAsync(host, port, clientId, useTls, TimeSpan.FromSeconds(6), cancellationToken);
    }

    public async Task ConnectAsync(
        string host,
        int port,
        string clientId,
        bool useTls,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        _client = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(connectTimeout);
        await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        client.NoDelay = true;
        client.Client.SendTimeout = 5000;
        Stream stream = client.GetStream();
        if (useTls)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                },
                timeout.Token).ConfigureAwait(false);
            stream = ssl;
        }

        _stream = stream;
        await SendPacketAsync(BuildConnect(clientId), timeout.Token).ConfigureAwait(false);
        byte[] connack = await ReadPacketAsync(timeout.Token).ConfigureAwait(false);
        if (connack.Length < 3 || (connack[0] >> 4) != 2 || connack[2] != 0)
        {
            throw new IOException("MQTT CONNACK 失败。");
        }
    }

    public Task SubscribeAsync(
        IReadOnlyList<string> topics,
        CancellationToken cancellationToken)
    {
        return SubscribeAsync(topics, TimeSpan.FromSeconds(10), cancellationToken);
    }

    public async Task SubscribeAsync(
        IReadOnlyList<string> topics,
        TimeSpan subscribeTimeout,
        CancellationToken cancellationToken)
    {
        if (topics.Count == 0)
        {
            return;
        }

        int packetId = Interlocked.Increment(ref _packetId);
        ByteArrayBuilder body = new();
        WriteUInt16(body, (ushort)packetId);
        foreach (string topic in topics)
        {
            WriteUtf8(body, topic);
            body.Add(0);
        }

        await SendPacketAsync(BuildPacket(0x82, body.ToArray()), cancellationToken)
            .ConfigureAwait(false);

        // broker 可能在 SUBACK 前发 PUBLISH/PINGRESP；循环读到 SUBACK，
        // 而不是把下一个报文直接当订阅确认。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(subscribeTimeout);
        byte[]? suback = null;
        try
        {
            while (true)
            {
                byte[] packet = await ReadPacketAsync(timeout.Token).ConfigureAwait(false);
                int type = packet[0] >> 4;
                if (type == 9)
                {
                    suback = packet;
                    break;
                }

                if (type == 14)
                {
                    throw new IOException("MQTT broker 已断开连接。");
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(
                $"MQTT SUBACK 超时：{subscribeTimeout.TotalSeconds:0} 秒内未收到订阅确认。");
        }

        // [固定头][packetId 2 字节][每个主题 1 字节 returnCode]
        if (suback is null || suback.Length < 3 + topics.Count)
        {
            throw new IOException("MQTT SUBACK 失败（未收到订阅确认）。");
        }

        int returnedId = (suback[1] << 8) | suback[2];
        if (returnedId != (packetId & 0xFFFF))
        {
            throw new IOException($"MQTT SUBACK packetId 不匹配（{returnedId}）。");
        }

        for (int index = 0; index < topics.Count; index++)
        {
            if (suback[3 + index] >= 0x80)
            {
                throw new IOException(
                    $"MQTT SUBACK 拒绝：broker 不允许订阅该主题（code={suback[3 + index]}）。");
            }
        }
    }

    public async Task PublishAsync(string topic, byte[] payload, CancellationToken cancellationToken)
    {
        ByteArrayBuilder body = new();
        WriteUtf8(body, topic);
        body.AddRange(payload);
        await SendPacketAsync(BuildPacket(0x30, body.ToArray()), cancellationToken)
            .ConfigureAwait(false);
    }

    public void StartReadLoop(Action<string, byte[]> onPublish)
    {
        if (_readTask is not null)
        {
            return;
        }

        _readLoopStarted = true;
        _readLoopRunning = true;
        _readTask = Task.Run(async () =>
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    byte[] packet = await ReadPacketAsync(_cts.Token).ConfigureAwait(false);
                    if (packet.Length == 0)
                    {
                        break;
                    }

                    Interlocked.Exchange(ref _lastReceivedMs, Environment.TickCount64);
                    if ((packet[0] >> 4) == 3)
                    {
                        int qos = (packet[0] >> 1) & 0x03;
                        int offset = 1;
                        if (packet.Length < offset + 2)
                        {
                            continue;
                        }

                        int topicLength = BinaryPrimitives.ReadUInt16BigEndian(
                            packet.AsSpan(offset, 2));
                        offset += 2;
                        if (topicLength <= 0 || packet.Length < offset + topicLength + (qos > 0 ? 2 : 0))
                        {
                            continue;
                        }

                        string topic = Encoding.UTF8.GetString(packet, offset, topicLength);
                        offset += topicLength;
                        if (qos > 0)
                        {
                            offset += 2;
                        }

                        byte[] payload = packet[offset..];
                        try
                        {
                            onPublish(topic, payload);
                        }
                        catch (Exception)
                        {
                            // 单条信令失败不影响连接。
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 连接断开：由上层打洞超时/回退处理。
            }
            finally
            {
                _readLoopRunning = false;
            }
        });

        _pingTask = Task.Run(async () =>
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token).ConfigureAwait(false);
                    await SendPacketAsync([0xC0, 0x00], _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 停止。
            }
        });
    }

    private async Task SendPacketAsync(byte[] packet, CancellationToken cancellationToken)
    {
        Stream stream = _stream ?? throw new IOException("MQTT 未连接。");
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task<byte[]> ReadPacketAsync(CancellationToken cancellationToken)
    {
        Stream stream = _stream ?? throw new IOException("MQTT 未连接。");
        var header = new byte[1];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int multiplier = 1;
        int remaining = 0;
        int bytes = 0;
        while (true)
        {
            var encoded = new byte[1];
            await stream.ReadExactlyAsync(encoded, cancellationToken).ConfigureAwait(false);
            remaining += (encoded[0] & 0x7F) * multiplier;
            multiplier *= 128;
            if (++bytes > 4)
            {
                throw new IOException("MQTT 剩余长度非法。");
            }

            if ((encoded[0] & 0x80) == 0)
            {
                break;
            }
        }

        var packet = new byte[1 + remaining];
        packet[0] = header[0];
        if (remaining > 0)
        {
            await stream.ReadExactlyAsync(packet.AsMemory(1, remaining), cancellationToken)
                .ConfigureAwait(false);
        }

        return packet;
    }

    private static byte[] BuildConnect(string clientId)
    {
        ByteArrayBuilder body = new();
        WriteUtf8(body, "MQTT");
        body.Add(4); // protocol level 3.1.1
        body.Add(0x02); // clean session
        body.Add(0);
        body.Add(60); // keepalive 60s
        WriteUtf8(body, clientId);
        return BuildPacket(0x10, body.ToArray());
    }

    private static byte[] BuildPacket(byte first, byte[] body)
    {
        ByteArrayBuilder packet = new();
        packet.Add(first);
        int remaining = body.Length;
        do
        {
            int digit = remaining % 128;
            remaining /= 128;
            if (remaining > 0)
            {
                digit |= 0x80;
            }

            packet.Add((byte)digit);
        }
        while (remaining > 0);

        packet.AddRange(body);
        return packet.ToArray();
    }

    private static void WriteUtf8(ByteArrayBuilder target, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteUInt16(target, (ushort)bytes.Length);
        target.AddRange(bytes);
    }

    private static void WriteUInt16(ByteArrayBuilder target, ushort value)
    {
        target.Add((byte)(value >> 8));
        target.Add((byte)value);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _stream?.Dispose();
        }
        catch (Exception)
        {
            // 忽略。
        }

        _client?.Dispose();
        Task?[] pending = [_readTask, _pingTask];
        foreach (Task? task in pending)
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 停止。
            }
        }

        _cts.Dispose();
    }

    private sealed class ByteArrayBuilder
    {
        private readonly List<byte> _items = [];

        public void Add(byte value) => _items.Add(value);

        public void AddRange(ReadOnlySpan<byte> values)
        {
            foreach (byte value in values)
            {
                _items.Add(value);
            }
        }

        public byte[] ToArray() => [.. _items];
    }
}

/// <summary>
/// 电脑侧 P2P v3 UDP 通道：STUN 发现公网映射、MQTT 交换加密候选、UDP 打洞，
/// 收到 LCU2 SYN 后交给现有 LCP2 处理函数。打洞失败不影响 TCP/中继路径。
/// </summary>
public sealed class P2PUdpTransport : IAsyncDisposable
{
    public const int PunchTimeoutMs = 12_000;

    private readonly int _port;
    private readonly int _httpPort;
    private readonly string _serverName;
    private readonly IReadOnlyList<(string DeviceId, string P2PKey)> _devices;
    private readonly Func<Stream, string, Task> _onConnection;
    private readonly Action<string> _diagnostic;
    private static readonly JsonSerializerOptions SignalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly CancellationTokenSource _cts = new();
    private Socket? _socket;
    private UdpConnectionDispatcher? _dispatcher;
    private MqttBrokerPool? _mqtt;
    private Task? _publishLoop;
    private Task? _stunKeepAliveTask;
    private Task? _punchTask;
    private readonly byte[] _session = RandomNumberGenerator.GetBytes(16);
    private readonly ConcurrentDictionary<string, (byte[] Bytes, long ExpiresMs)> _probeSessions = new();
    private IPEndPoint? _mapped;
    private IReadOnlyList<P2PCandidate> _localCandidates = [];
    private int _disposed;

    public P2PUdpTransport(
        int port,
        int httpPort,
        string serverName,
        IReadOnlyList<(string DeviceId, string P2PKey)> devices,
        Func<Stream, string, Task> onConnection,
        Action<string> diagnostic)
    {
        _port = port;
        _httpPort = httpPort;
        _serverName = serverName;
        _devices = devices;
        _onConnection = onConnection;
        _diagnostic = diagnostic;
    }

    public bool MqttConnected => _mqtt?.Connected == true;
    public bool MqttReady => _mqtt?.Ready == true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _cts.Token);
        try
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Any, _port));
            _mapped = await StunClient.DiscoverAsync(
                _socket,
                StunClient.DefaultServers,
                TimeSpan.FromMilliseconds(2500),
                linked.Token).ConfigureAwait(false);
            _localCandidates = BuildLocalCandidates(_mapped, _port);
            _dispatcher = new UdpConnectionDispatcher(_socket);
            _dispatcher.ProbeReceived += OnProbeReceived;
            _dispatcher.Accepted += OnAcceptedAsync;
            if (_mapped is null)
            {
                _diagnostic("P2P v3：STUN 未取得公网映射，仅使用局域网候选。");
            }

            await StartSignalingAsync(linked.Token).ConfigureAwait(false);
            _publishLoop = Task.Run(() => PublishLoopAsync(_cts.Token));
            _stunKeepAliveTask = Task.Run(() => StunKeepAliveLoopAsync(_cts.Token));
            _diagnostic($"P2P v3：UDP {_port} 已启动，候选 {_localCandidates.Count} 个，" +
                        $"MQTT {(MqttConnected ? "已连接" : "未连接")}。");
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            _diagnostic($"P2P v3 启动失败：{SafeText(ex.Message)}");
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task StartSignalingAsync(CancellationToken cancellationToken)
    {
        if (_devices.Count == 0)
        {
            return Task.CompletedTask;
        }

        string[] topics = _devices
            .Where(static device => P2PKeyDerivation.IsValidKey(device.P2PKey))
            .Select(static device => TopicFor(device.DeviceId))
            .ToArray();
        if (topics.Length == 0)
        {
            return Task.CompletedTask;
        }

        var pool = new MqttBrokerPool(
            "lumacraft-sig-pc",
            topics,
            (topic, payload, _) => OnSignalPayload(topic, payload),
            _diagnostic,
            () => _ = PublishCandidatesAsync(_cts.Token));
        _mqtt = pool;
        pool.Start(cancellationToken);
        _diagnostic("P2P v3：MQTT 信令正在并行连接全部公共 broker。");
        return Task.CompletedTask;
    }

    private async Task StunKeepAliveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                if (_socket is not null)
                {
                    await StunClient.SendKeepAliveAsync(_socket, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // 保活失败不影响数据通道。
            }
        }
    }

    private async Task PublishLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                await PublishCandidatesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // 信令失败不影响 UDP 监听；手机可能会重发候选。
            }
        }
    }

    private async Task PublishCandidatesAsync(CancellationToken cancellationToken)
    {
        MqttBrokerPool? mqtt = _mqtt;
        if (mqtt is null || !mqtt.Connected || _localCandidates.Count == 0)
        {
            return;
        }

        foreach ((string deviceId, string p2pKey) in _devices)
        {
            if (!P2PKeyDerivation.IsValidKey(p2pKey))
            {
                continue;
            }

            string topic = TopicFor(deviceId);
            try
            {
                byte[] key = P2PSignalCrypto.DeriveSignalKey(p2pKey);
                string json = JsonSerializer.Serialize(new P2PSignalMessage
                {
                    Type = "candidates",
                    Role = "pc",
                    DeviceId = deviceId,
                    Session = Convert.ToHexString(_session).ToLowerInvariant(),
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    HttpPort = _httpPort,
                    P2PPort = _port,
                    ServerName = _serverName,
                    Candidates = _localCandidates.ToList(),
                }, SignalJsonOptions);
                string body = P2PSignalCrypto.EncryptSignal(key, topic, json);
                await mqtt.PublishAsync(
                    topic,
                    Encoding.UTF8.GetBytes(body),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 单设备失败继续下一个。
            }
        }
    }

    private async Task PublishEndpointsAsync(
        string deviceId,
        string p2pKey,
        string topic,
        CancellationToken cancellationToken)
    {
        MqttBrokerPool? mqtt = _mqtt;
        if (mqtt is null || !mqtt.Connected)
        {
            return;
        }

        byte[] key = P2PSignalCrypto.DeriveSignalKey(p2pKey);
        string json = JsonSerializer.Serialize(new P2PSignalMessage
        {
            Type = "endpoints",
            Role = "pc",
            DeviceId = deviceId,
            Session = Convert.ToHexString(_session).ToLowerInvariant(),
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            HttpPort = _httpPort,
            P2PPort = _port,
            ServerName = _serverName,
            Candidates = _localCandidates.ToList(),
        }, SignalJsonOptions);
        string body = P2PSignalCrypto.EncryptSignal(key, topic, json);
        await mqtt.PublishAsync(topic, Encoding.UTF8.GetBytes(body), cancellationToken)
            .ConfigureAwait(false);
    }

    private void OnSignalPayload(string topic, byte[] payload)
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

        string body = Encoding.UTF8.GetString(payload).Trim();
        byte[] key = P2PSignalCrypto.DeriveSignalKey(device.Value.P2PKey);
        if (!P2PSignalCrypto.TryDecryptSignal(key, topic, body, out string json))
        {
            return;
        }

        P2PSignalMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<P2PSignalMessage>(json, SignalJsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (message is null ||
            message.V != 3 ||
            !string.Equals(message.Role, "phone", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(message.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (message.Ts <= 0 || Math.Abs(now - message.Ts) > 120_000)
        {
            return;
        }

        // 手机请求“当前电脑地址”：即使跨网段/广播不可达，也能通过已配对的 MQTT 信令拿到
        // 真实 LAN IPv4 + HTTP/P2P 端口，用于自动连接，不再需要手输 IP。
        if (string.Equals(message.Type, "discover", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await PublishEndpointsAsync(deviceId, device.Value.P2PKey, topic, _cts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 手机侧超时后会重试或回退手动地址。
                }
            });
            return;
        }

        var candidates = new List<P2PCandidate>();
        foreach (P2PCandidate candidate in message.Candidates ?? [])
        {
            if (IPAddress.TryParse(candidate.Ip, out IPAddress? address) &&
                address.AddressFamily == AddressFamily.InterNetwork &&
                candidate.Port is > 0 and <= 65535)
            {
                candidates.Add(candidate);
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        StartPunching(candidates, message.Session);
        // 手机可能比电脑晚启动；收到候选后立即回发，缩短打洞等待。
        _ = Task.Run(async () =>
        {
            try
            {
                await PublishCandidatesAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 15 秒周期发布仍会重试。
            }
        });
    }

    private void StartPunching(IReadOnlyList<P2PCandidate> candidates, string sessionHex)
    {
        byte[] session;
        try
        {
            session = sessionHex.Length == 32 ? Convert.FromHexString(sessionHex) : [];
        }
        catch (FormatException)
        {
            session = [];
        }

        if (session.Length != 16)
        {
            session = RandomNumberGenerator.GetBytes(16);
        }

        _probeSessions[Convert.ToHexString(session)] =
            (session, Environment.TickCount64 + 60_000);

        _punchTask = Task.Run(async () =>
        {
            long deadline = Environment.TickCount64 + PunchTimeoutMs;
            while (!_cts.IsCancellationRequested && Environment.TickCount64 < deadline)
            {
                foreach (P2PCandidate candidate in candidates)
                {
                    try
                    {
                        _dispatcher?.Send(
                            candidate.ToEndPoint(),
                            P2PUdpProtocol.Encode(
                                P2PUdpProtocol.TypeProbe,
                                0,
                                0,
                                0,
                                session));
                    }
                    catch (Exception)
                    {
                        // 候选不可达：继续尝试其他候选。
                    }
                }

                await Task.Delay(250, _cts.Token).ConfigureAwait(false);
            }
        });
    }

    private void OnProbeReceived(IPEndPoint remote, byte[] payload)
    {
        if (payload.Length != 16)
        {
            return;
        }

        long now = Environment.TickCount64;
        bool matched = false;
        foreach (KeyValuePair<string, (byte[] Bytes, long ExpiresMs)> entry in _probeSessions)
        {
            if (entry.Value.ExpiresMs <= now)
            {
                _probeSessions.TryRemove(entry.Key, out _);
                continue;
            }

            if (payload.AsSpan().SequenceEqual(entry.Value.Bytes))
            {
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            return;
        }

        try
        {
            _dispatcher?.Send(
                remote,
                P2PUdpProtocol.Encode(
                    P2PUdpProtocol.TypeProbeAck,
                    0,
                    0,
                    0,
                    payload));
        }
        catch (Exception)
        {
            // 忽略。
        }
    }

    private async Task OnAcceptedAsync(IPEndPoint remote, ReliableUdpStream stream)
    {
        try
        {
            await _onConnection(stream, remote.Address.ToString()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diagnostic($"P2P v3 会话异常：{SafeText(ex.Message)}");
        }
    }

    private static IReadOnlyList<P2PCandidate> BuildLocalCandidates(IPEndPoint? mapped, int port)
    {
        var result = new List<P2PCandidate>();
        if (mapped is not null && mapped.Port is > 0 and <= 65535)
        {
            result.Add(new P2PCandidate(
                mapped.Address.ToString(),
                mapped.Port,
                "stun"));
        }

        try
        {
            foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in network.GetIPProperties().UnicastAddresses)
                {
                    if (!LanAddress.IsUsableIPv4(unicast.Address))
                    {
                        continue;
                    }

                    // LAN 候选使用与 UDP 监听一致的端口。
                    if (!result.Any(item => string.Equals(item.Ip, unicast.Address.ToString(),
                            StringComparison.Ordinal)))
                    {
                        result.Add(new P2PCandidate(unicast.Address.ToString(), port, "lan"));
                    }
                }
            }
        }
        catch (Exception)
        {
            // 网络接口枚举失败时仅保留 STUN 候选。
        }

        return result;
    }

    private static string TopicFor(string deviceId) => $"lumacraft/p2p/v3/{deviceId.ToLowerInvariant()}";

    private static string DeviceIdFromTopic(string topic)
    {
        const string prefix = "lumacraft/p2p/v3/";
        if (!topic.StartsWith(prefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        string deviceId = topic[prefix.Length..].Trim().ToLowerInvariant();
        return P2PKeyDerivation.IsHex(deviceId, P2PProtocol.DeviceIdHexLength)
            ? deviceId
            : string.Empty;
    }

    private static string SafeText(string text)
    {
        return text.Length <= 120 ? text : text[..120];
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        if (_mqtt is not null)
        {
            await _mqtt.DisposeAsync().ConfigureAwait(false);
        }

        if (_dispatcher is not null)
        {
            await _dispatcher.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            _socket?.Dispose();
        }
        catch (Exception)
        {
            // 忽略。
        }

        _socket = null;
        _cts.Dispose();
    }
}
