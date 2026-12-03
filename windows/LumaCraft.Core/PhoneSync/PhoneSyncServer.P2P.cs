using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// PhoneSyncServer 的 P2P v2 部分：
/// - TCP 47823 上的 LCP2 服务端（HELLO/CHALLENGE/AUTH/AUTH_OK 握手，全部已配对密钥定长比较）；
/// - LIST_WORKFLOWS、PUT_BEGIN/CHUNK/END（.part 断点续传、CRC32、SHA-256、唯一文件名）；
/// - JOB_ACCEPTED/PROGRESS、RESULT_BEGIN/CHUNK/END、JOB_ERROR、CANCEL；
/// - 远程中继客户端模式（主动连接中继并扮演 LCP2 服务端）；
/// - BLE 配对票据轮换与广播桥接。
/// </summary>
public sealed partial class PhoneSyncServer
{
    private static readonly JsonSerializerOptions P2PJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly BlePairingTicketManager _bleTickets;
    private TcpListener? _p2pListener;
    private Task? _p2pAcceptTask;
    private Task? _bleTicketTask;
    private readonly HashSet<Task> _p2pClients = [];
    private int _boundP2PPort;
    private string? _p2pError;
    private string _bleStatus = "蓝牙广播未启动";
    private string? _bleError;
    private Task? _relayTask;
    private P2PUdpTransport? _udpTransport;
    private MqttTunnelServer? _mqttTunnel;
    private CancellationTokenSource? _relayCts;
    private volatile bool _relayActive;
    private string? _relayError;
    private IPhoneProcessingHost? _processingHost;
    private IPairingBeacon? _pairingBeacon;

    /// <summary>电脑处理宿主；未设置时 LIST_WORKFLOWS 返回空、带 workflowId 的上传报错。</summary>
    public IPhoneProcessingHost? ProcessingHost
    {
        get
        {
            lock (_sync)
            {
                return _processingHost;
            }
        }
        set
        {
            bool notify = false;
            lock (_sync)
            {
                _processingHost = value;
                notify = _running;
            }

            if (notify)
            {
                PublishSnapshot();
            }
        }
    }

    /// <summary>BLE 广播实现（Studio 注入）；未设置时只显示诊断，不影响其他路径。</summary>
    public IPairingBeacon? PairingBeacon
    {
        get
        {
            lock (_sync)
            {
                return _pairingBeacon;
            }
        }
        set
        {
            bool notify;
            lock (_sync)
            {
                _pairingBeacon = value;
                notify = _running;
                if (notify)
                {
                    SyncPairingBeaconLocked();
                }
            }

            if (notify)
            {
                PublishSnapshot();
            }
        }
    }

    /// <summary>当前可执行工作流；宿主未设置或异常时返回空列表。</summary>
    public IReadOnlyList<PhoneWorkflowInfo> GetAvailableWorkflows()
    {
        IPhoneProcessingHost? host;
        lock (_sync)
        {
            host = _processingHost;
        }

        if (host is null)
        {
            return [];
        }

        try
        {
            return host.ListWorkflows();
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"列出电脑工作流失败：{ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// 保存远程中继设置（持久化）。运行中会重建中继连接；房间号为空时自动生成。
    /// </summary>
    public bool TrySetRelaySettings(bool enabled, string? host, int port, string? room, out string? error)
    {
        error = null;
        string normalizedHost = (host ?? string.Empty).Trim();
        string normalizedRoom = (room ?? string.Empty).Trim().ToLowerInvariant();

        if (enabled)
        {
            if (!IsValidRelayHost(normalizedHost))
            {
                error = "中继地址无效（只允许字母、数字、.、-、_）。";
                return false;
            }

            if (port is < 1 or > 65535)
            {
                error = "中继端口必须位于 1..65535。";
                return false;
            }
        }

        if (normalizedRoom.Length > 0 &&
            !P2PKeyDerivation.IsHex(normalizedRoom, P2PProtocol.RelayRoomHexLength))
        {
            error = "中继房间号必须是 8 位十六进制。";
            return false;
        }

        lock (_sync)
        {
            _settings.RelayEnabled = enabled;
            _settings.RelayHost = normalizedHost;
            _settings.RelayPort = port is >= 1 and <= 65535 ? port : P2PProtocol.DefaultRelayPort;
            _settings.RelayRoom = normalizedRoom;

            if (enabled && _settings.RelayRoom.Length == 0)
            {
                _settings.RelayRoom = GenerateRelayRoom();
            }

            SaveSettingsLocked();

            if (_running && _cts is not null)
            {
                StartRelayLocked(_cts.Token);
            }
            else
            {
                _relayError = null;
                _relayActive = false;
            }
        }

        PublishSnapshot();
        return true;
    }

    // ============================ 生命周期钩子 ============================

    /// <summary>Start 在持有 _sync 时调用：启动 P2P 监听、中继、BLE 票据轮换。</summary>
    private void StartP2PServicesLocked(CancellationToken cancellationToken)
    {
        _p2pError = null;
        _bleError = null;
        _relayError = null;
        _relayActive = false;
        _bleTickets.EnsureFresh();

        if (_options.EnableP2P)
        {
            try
            {
                IPAddress bindAddress = _options.P2PBindAddress ?? _options.BindAddress;
                // 默认双栈：同一 P2P 端口同时接受 IPv4 与公网 IPv6，手机可按“LAN → IPv6”顺序直连。
                bool dualStack = bindAddress.Equals(IPAddress.Any) ||
                                 bindAddress.Equals(IPAddress.IPv6Any);
                IPAddress listenAddress = dualStack ? IPAddress.IPv6Any : bindAddress;
                var listener = new TcpListener(listenAddress, _options.P2PPort);
                if (dualStack)
                {
                    try
                    {
                        listener.Server.DualMode = true;
                    }
                    catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
                    {
                        // 部分系统禁用 IPv6：回退纯 IPv4。
                        listener = new TcpListener(bindAddress, _options.P2PPort);
                        dualStack = false;
                    }
                }
                listener.Start();
                _p2pListener = listener;
                _boundP2PPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _p2pAcceptTask = Task.Run(
                    () => P2PAcceptLoopAsync(listener, cancellationToken),
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
            {
                _p2pError = $"无法监听 P2P 端口 {_options.P2PPort}：{ex.Message}";
                RaiseDiagnostic(_p2pError);
            }

            // UDP 打洞通道与 TCP 共用端口号；失败只影响跨网络直连，不影响 TCP/中继。
            StartUdpTransportLocked(cancellationToken);
            // 公共 MQTT 小文件中继是最后兜底：不依赖公网 IP，只适合小图。
            StartMqttTunnelLocked(cancellationToken);
            StartRelayLocked(cancellationToken);
        }
        else
        {
            _boundP2PPort = 0;
        }

        _bleTicketTask = Task.Run(() => BleTicketLoopAsync(cancellationToken), CancellationToken.None);
        SyncPairingBeaconLocked();
    }

    /// <summary>Stop 在持有 _sync 时调用：停止监听并把任务交给 Stop 统一等待。</summary>
    private void StopP2PServicesLocked(List<Task> tasks)
    {
        TcpListener? listener = _p2pListener;
        _p2pListener = null;
        _boundP2PPort = 0;
        _p2pError = null;

        if (_p2pAcceptTask is not null)
        {
            tasks.Add(_p2pAcceptTask);
            _p2pAcceptTask = null;
        }

        tasks.AddRange(_p2pClients);
        _p2pClients.Clear();

        P2PUdpTransport? udp = _udpTransport;
        _udpTransport = null;
        if (udp is not null)
        {
            tasks.Add(udp.DisposeAsync().AsTask());
        }

        MqttTunnelServer? mqttTunnel = _mqttTunnel;
        _mqttTunnel = null;
        if (mqttTunnel is not null)
        {
            tasks.Add(mqttTunnel.DisposeAsync().AsTask());
        }

        if (_bleTicketTask is not null)
        {
            tasks.Add(_bleTicketTask);
            _bleTicketTask = null;
        }

        if (_relayTask is not null)
        {
            tasks.Add(_relayTask);
            _relayTask = null;
        }

        StopRelayLocked();
        _relayActive = false;
        _relayError = null;

        try
        {
            listener?.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // 已停止
        }
    }

    /// <summary>Stop 在释放锁之后调用：停止 BLE 广播并更新状态。</summary>
    private void StopPairingBeacon()
    {
        IPairingBeacon? beacon;
        lock (_sync)
        {
            beacon = _pairingBeacon;
        }

        try
        {
            beacon?.Stop();
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"停止蓝牙广播失败：{ex.Message}");
        }

        lock (_sync)
        {
            _bleStatus = "蓝牙广播已停止";
            _bleError = null;
        }
    }

    // ============================ 配对扩展（P2P 密钥 / BLE 票据） ============================

    /// <summary>配对请求解析结果；code 与 bleTicket 至少一个。</summary>
    private sealed record PairRequest(
        string? Code,
        string Device,
        string? ClientKey,
        string? BleTicket,
        string? DeviceId);

    /// <summary>把移动端提交的 clientKey 或旧客户端兼容公式转换为 p2pKey。</summary>
    private static string DerivePairingP2PKey(string token, string? clientKey)
    {
        if (!string.IsNullOrWhiteSpace(clientKey) && P2PKeyDerivation.IsValidKey(clientKey))
        {
            string serverKey = P2PKeyDerivation.NewKeyHex();
            return P2PKeyDerivation.DeriveP2PKey(token, clientKey, serverKey);
        }

        // 旧客户端未提供 clientKey：与 Android/Harmony 的 deriveLegacyP2pKey 完全一致。
        return P2PKeyDerivation.DeriveLegacyP2PKey(token);
    }

    /// <summary>配对响应里的 p2pPort：优先实际监听端口。</summary>
    private int GetP2PPortForResponseLocked()
    {
        return _boundP2PPort > 0 ? _boundP2PPort : _options.P2PPort;
    }

    /// <summary>
    /// 配对响应里的直连候选地址（就近原则）：
    /// 局域网 IPv4 优先，其次是本机公网/全局 IPv6（同链路或跨网络都可能直连）。
    /// 不返回 fe80 链路本地地址（手机侧需要 scope id，跨平台不可靠）。
    /// </summary>
    private string[] GetP2PHostsForResponseLocked()
    {
        var hosts = new List<string>(8);
        // 首选当前发现/绑定使用的地址；它可能是 fake-IP 时必须跳过。
        if (LanAddress.IsUsableIPv4(_localAddress))
        {
            hosts.Add(_localAddress.ToString());
        }

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!LanAddress.IsCandidateInterface(nic))
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress candidate = address.Address;
                    bool usable = candidate.AddressFamily switch
                    {
                        AddressFamily.InterNetwork => LanAddress.IsUsableIPv4(candidate),
                        AddressFamily.InterNetworkV6 =>
                            !candidate.Equals(IPAddress.IPv6Loopback) &&
                            !candidate.IsIPv6LinkLocal &&
                            !candidate.IsIPv6SiteLocal &&
                            !candidate.IsIPv6Multicast,
                        _ => false,
                    };
                    if (!usable)
                    {
                        continue;
                    }

                    string text = candidate.ToString();
                    if (!hosts.Contains(text, StringComparer.OrdinalIgnoreCase))
                    {
                        hosts.Add(text);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // 读取网卡信息失败时只保留 IPv4，配对/直连仍可用。
        }

        // 绑定回环（测试/单机）时，回环也是有效候选；真实 P2P 默认绑定 Any，不会进入这里。
        if (IPAddress.IsLoopback(_localAddress) ||
            (_options.BindAddress is not null && IPAddress.IsLoopback(_options.BindAddress)))
        {
            string loopback = IPAddress.Loopback.ToString();
            if (!hosts.Contains(loopback, StringComparer.OrdinalIgnoreCase))
            {
                hosts.Add(loopback);
            }
        }

        // 没有任何可用物理网卡时，回退到实际绑定地址，保证配对响应仍有候选。
        if (hosts.Count == 0 && !_localAddress.Equals(IPAddress.Any))
        {
            hosts.Add(_localAddress.ToString());
        }

        return hosts.ToArray();
    }

    /// <summary>配对响应里的 relay 对象；未启用/未配置时返回空值（手机端据此回退直连）。</summary>
    private (string Host, int Port, string Room) GetRelayInfoLocked()
    {
        if (!_settings.RelayEnabled ||
            !IsValidRelayHost(_settings.RelayHost) ||
            !P2PKeyDerivation.IsHex(_settings.RelayRoom, P2PProtocol.RelayRoomHexLength))
        {
            return (string.Empty, 0, string.Empty);
        }

        int port = _settings.RelayPort is >= 1 and <= 65535
            ? _settings.RelayPort
            : P2PProtocol.DefaultRelayPort;
        return (_settings.RelayHost, port, _settings.RelayRoom);
    }

    /// <summary>构建 UI/快照使用的 P2P 状态。</summary>
    private PhoneSyncP2PInfo BuildP2PInfoLocked()
    {
        return new PhoneSyncP2PInfo(
            GetP2PPortForResponseLocked(),
            _p2pListener is not null,
            _p2pError,
            _bleTickets.CurrentTicket,
            _bleTickets.ExpiresAt,
            _bleStatus,
            _bleError,
            _settings.RelayEnabled,
            _settings.RelayHost,
            _settings.RelayPort is >= 1 and <= 65535 ? _settings.RelayPort : P2PProtocol.DefaultRelayPort,
            _settings.RelayRoom,
            _relayActive,
            _relayError);
    }

    // ============================ BLE 票据与广播 ============================

    private async Task BleTicketLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                bool rotated;
                lock (_sync)
                {
                    rotated = _bleTickets.EnsureFresh();
                    if (rotated)
                    {
                        SyncPairingBeaconLocked();
                    }
                }

                if (rotated)
                {
                    PublishSnapshot();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 服务停止
        }
    }

    /// <summary>把当前票据与 HTTP 地址推给 BLE 广播实现；异常只记诊断。</summary>
    private void SyncPairingBeaconLocked()
    {
        if (!_running)
        {
            return;
        }

        IPairingBeacon? beacon = _pairingBeacon;
        if (beacon is null)
        {
            _bleStatus = "当前环境未启用蓝牙广播";
            _bleError = null;
            return;
        }

        try
        {
            string ticket = _bleTickets.CurrentTicket;
            string ip = _localAddress.ToString();
            int port = _boundHttpPort > 0 ? _boundHttpPort : _options.HttpPort;
            if (beacon.Update(ticket, ip, port, out string? error))
            {
                _bleStatus = "蓝牙广播中";
                _bleError = null;
            }
            else
            {
                _bleStatus = "蓝牙广播不可用";
                _bleError = string.IsNullOrWhiteSpace(error) ? "蓝牙适配器不可用。" : error;
                RaiseDiagnostic($"蓝牙广播不可用：{_bleError}");
            }
        }
        catch (Exception ex)
        {
            _bleStatus = "蓝牙广播不可用";
            _bleError = ex.Message;
            RaiseDiagnostic($"蓝牙广播异常：{ex.Message}");
        }
    }

    // ============================ 中继客户端（PC 角色） ============================

    private static string GenerateRelayRoom()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    }

    /// <summary>中继地址允许 IPv4 或普通主机名（与移动端校验一致）。</summary>
    private static bool IsValidRelayHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        foreach (char c in host)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private void StartRelayLocked(CancellationToken serverToken)
    {
        StopRelayLocked();
        _relayActive = false;
        _relayError = null;

        if (!_options.EnableP2P || !_settings.RelayEnabled)
        {
            return;
        }

        string host = _settings.RelayHost;
        if (!IsValidRelayHost(host))
        {
            _relayError = "中继地址无效，未连接中继。";
            return;
        }

        int port = _settings.RelayPort is >= 1 and <= 65535
            ? _settings.RelayPort
            : P2PProtocol.DefaultRelayPort;

        if (!P2PKeyDerivation.IsHex(_settings.RelayRoom, P2PProtocol.RelayRoomHexLength))
        {
            _settings.RelayRoom = GenerateRelayRoom();
            SaveSettingsLocked();
        }

        string room = _settings.RelayRoom;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        _relayCts = cts;
        _relayTask = Task.Run(() => RelayLoopAsync(host, port, room, cts.Token), CancellationToken.None);
    }

    private void StopRelayLocked()
    {
        CancellationTokenSource? cts = _relayCts;
        _relayCts = null;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        cts?.Dispose();
    }

    private async Task RelayLoopAsync(string host, int port, string room, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                using var client = new TcpClient();
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectCts.CancelAfter(P2PProtocol.ConnectTimeout);
                    await client.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
                }

                client.NoDelay = true;
                NetworkStream stream = client.GetStream();

                byte[] hello = Encoding.ASCII.GetBytes($"LCP2-RELAY {room} pc\n");
                await stream.WriteAsync(hello, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

                using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    waitCts.CancelAfter(P2PProtocol.RelayRoomWaitTimeout + P2PProtocol.RelayHandshakeTimeout);
                    bool paired = false;
                    while (!paired)
                    {
                        string line = await RelayHandshakeParser.ReadLineAsync(
                            stream, P2PProtocol.MaxRelayLineBytes, waitCts.Token).ConfigureAwait(false);
                        string status = line.Trim();
                        if (string.Equals(status, "LCP2-RELAY WAIT", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (string.Equals(status, "LCP2-RELAY OK", StringComparison.Ordinal))
                        {
                            paired = true;
                            break;
                        }

                        throw new P2PProtocolException("relay_error", $"中继响应异常：{SafeTruncate(status, 40)}");
                    }
                }

                lock (_sync)
                {
                    _relayActive = true;
                    _relayError = null;
                }

                PublishSnapshot();
                connected = true;

                await HandleP2PConnectionAsync(stream, $"relay:{room}", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                           or P2PProtocolException or ArgumentException
                                           or InvalidOperationException)
            {
                lock (_sync)
                {
                    _relayError = $"中继连接失败：{SafeTruncate(ex.Message, 120)}";
                }

                RaiseDiagnostic($"P2P 中继：{SafeTruncate(ex.Message, 160)}");
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _relayError = $"中继连接异常：{SafeTruncate(ex.Message, 120)}";
                }

                RaiseDiagnostic($"P2P 中继异常：{SafeTruncate(ex.Message, 160)}");
            }
            finally
            {
                if (connected)
                {
                    lock (_sync)
                    {
                        _relayActive = false;
                    }

                    PublishSnapshot();
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (_sync)
        {
            _relayActive = false;
        }

        PublishSnapshot();
    }

    // ============================ P2P 监听与握手 ============================

    /// <summary>按当前已配对设备快照启动 UDP 打洞通道（调用方持有 _sync）。</summary>
    private void StartUdpTransportLocked(CancellationToken cancellationToken)
    {
        if (!_options.EnableP2P)
        {
            return;
        }

        var devices = _settings.Devices
            .Where(static device => !string.IsNullOrEmpty(device.DeviceId) &&
                                    P2PKeyDerivation.IsValidKey(device.P2PKey))
            .Select(static device => (device.DeviceId, device.P2PKey))
            .ToArray();
        int udpPort = _boundP2PPort > 0 ? _boundP2PPort : _options.P2PPort;
        var transport = new P2PUdpTransport(
            udpPort,
            _boundHttpPort > 0 ? _boundHttpPort : _options.HttpPort,
            _settings.ServerName,
            devices,
            (stream, remote) => HandleP2PConnectionAsync(stream, remote, cancellationToken),
            RaiseDiagnostic);
        _udpTransport = transport;
        _ = Task.Run(() => transport.StartAsync(cancellationToken));
    }

    /// <summary>启动公共 MQTT 小文件中继（调用方持有 _sync）。</summary>
    private void StartMqttTunnelLocked(CancellationToken cancellationToken)
    {
        if (!_options.EnableP2P)
        {
            return;
        }

        var devices = _settings.Devices
            .Where(static device => !string.IsNullOrEmpty(device.DeviceId) &&
                                    P2PKeyDerivation.IsValidKey(device.P2PKey))
            .Select(static device => (device.DeviceId, device.P2PKey))
            .ToArray();
        if (devices.Length == 0)
        {
            return;
        }

        var tunnel = new MqttTunnelServer(
            devices,
            (stream, remote) => HandleP2PConnectionAsync(stream, remote, cancellationToken),
            RaiseDiagnostic);
        _mqttTunnel = tunnel;
        tunnel.Start(cancellationToken);
    }

    /// <summary>
    /// 新设备配对后重建 UDP 通道：MQTT 主题按 deviceId 订阅，旧快照不会自动包含新设备。
    /// 先异步释放旧 socket，再绑定同一 UDP 端口，避免端口占用。
    /// </summary>
    private void RestartUdpTransportLocked()
    {
        P2PUdpTransport? old = _udpTransport;
        _udpTransport = null;
        MqttTunnelServer? oldTunnel = _mqttTunnel;
        _mqttTunnel = null;
        CancellationToken token = _cts?.Token ?? CancellationToken.None;
        bool enabled = _options.EnableP2P && _running;
        _ = Task.Run(async () =>
        {
            if (old is not null)
            {
                try
                {
                    await old.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 旧通道释放失败不阻塞新通道。
                }
            }

            if (oldTunnel is not null)
            {
                try
                {
                    await oldTunnel.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 旧 MQTT 中继释放失败不阻塞新通道。
                }
            }

            if (!enabled || token.IsCancellationRequested)
            {
                return;
            }

            lock (_sync)
            {
                if (!_running || _udpTransport is not null)
                {
                    return;
                }

                StartUdpTransportLocked(token);
                StartMqttTunnelLocked(token);
            }
        });
    }

    private async Task P2PAcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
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
                RaiseDiagnostic($"接受 P2P 连接失败：{ex.Message}");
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

            Task task = Task.Run(async () =>
            {
                try
                {
                    client.NoDelay = true;
                    string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    await HandleP2PConnectionAsync(client.GetStream(), remote, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                               or OperationCanceledException)
                {
                    // 手机断开 / 服务停止
                }
                catch (Exception ex)
                {
                    RaiseDiagnostic($"处理 P2P 连接失败：{SafeTruncate(ex.Message, 160)}");
                }
                finally
                {
                    try
                    {
                        client.Dispose();
                    }
                    catch (Exception)
                    {
                        // 释放失败忽略
                    }
                }
            }, CancellationToken.None);

            lock (_sync)
            {
                _p2pClients.RemoveWhere(static existing => existing.IsCompleted);
                _p2pClients.Add(task);
            }

            _ = task.ContinueWith(
                static (completed, state) =>
                {
                    var server = (PhoneSyncServer)state!;
                    lock (server._sync)
                    {
                        server._p2pClients.Remove(completed);
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed record P2PHandshakeSession(string DeviceName, P2PSecureChannel Channel);

    private async Task HandleP2PConnectionAsync(
        Stream stream,
        string remote,
        CancellationToken cancellationToken)
    {
        P2PHandshakeSession? session = null;
        try
        {
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                handshakeCts.CancelAfter(P2PProtocol.HandshakeTimeout);
                session = await P2PHandshakeAsync(stream, handshakeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (EndOfStreamException)
        {
            return;
        }
        catch (P2PProtocolException ex)
        {
            await TrySendPlainErrorAsync(stream, ex).ConfigureAwait(false);
            RaiseDiagnostic($"P2P 握手失败（{remote}，{ex.Code}）：{SafeTruncate(ex.Message, 120)}");
            return;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return;
        }
        catch (JsonException)
        {
            await TrySendPlainErrorAsync(
                stream, new P2PProtocolException("bad_frame", "握手 JSON 无效。")).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"P2P 握手异常（{remote}）：{SafeTruncate(ex.Message, 160)}");
            await TrySendPlainErrorAsync(
                stream, new P2PProtocolException("internal_error", "握手失败。")).ConfigureAwait(false);
            return;
        }

        RaiseDiagnostic($"P2P 会话已认证：{SafeTruncate(session.DeviceName, 40)}（{remote}）。");
        var gate = new SemaphoreSlim(1, 1);
        var state = new P2PConnectionState();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 任务处理期间客户端只会等待结果，不能按 5 分钟空闲超时断开。
                (P2PMessageType type, byte[] payload) = state.ActiveJobCts is null
                    ? await ReadEncryptedWithIdleAsync(session.Channel, stream, cancellationToken)
                        .ConfigureAwait(false)
                    : await session.Channel.ReadAsync(stream, cancellationToken).ConfigureAwait(false);

                if (type is P2PMessageType.ListWorkflows or P2PMessageType.ListResults
                    or P2PMessageType.ListAlbum or P2PMessageType.GetResult)
                {
                    RaiseDiagnostic($"P2P 收到请求 {type}（{payload.Length} 字节）。");
                }

                switch (type)
                {
                    case P2PMessageType.ListWorkflows:
                        await HandleListWorkflowsAsync(stream, session.Channel, gate, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.ListResults:
                        await HandleListResultsAsync(stream, session.Channel, gate, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.GetResult:
                        await HandleGetResultAsync(
                            stream, session.Channel, gate, payload, cancellationToken).ConfigureAwait(false);
                        break;

                    case P2PMessageType.ListAlbum:
                        await HandleListAlbumAsync(stream, session.Channel, gate, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.GetAlbumFile:
                        await HandleGetAlbumFileAsync(
                            stream, session.Channel, gate, payload, cancellationToken).ConfigureAwait(false);
                        break;

                    case P2PMessageType.GetThumb:
                        await HandleGetThumbAsync(
                            stream, session.Channel, gate, payload, cancellationToken).ConfigureAwait(false);
                        break;

                    case P2PMessageType.PutBegin:
                        await HandlePutBeginAsync(stream, session.Channel, gate, state, payload, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.PutChunk:
                        await HandlePutChunkAsync(stream, session.Channel, gate, state, payload, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.PutEnd:
                        await HandlePutEndAsync(stream, session.Channel, gate, state, payload, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case P2PMessageType.Cancel:
                        HandleCancel(state, payload);
                        break;

                    case P2PMessageType.Error:
                        // 客户端报告错误：关闭连接即可
                        return;

                    default:
                        throw new P2PProtocolException("bad_type", $"不支持的帧类型 {(int)type}。");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 空闲超时或服务停止
        }
        catch (EndOfStreamException)
        {
            // 对端关闭
        }
        catch (IOException)
        {
            // 网络错误
        }
        catch (SocketException)
        {
            // 网络错误
        }
        catch (P2PProtocolException ex)
        {
            await TrySendEncryptedErrorAsync(stream, session.Channel, gate, ex, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            await TrySendEncryptedErrorAsync(
                stream,
                session.Channel,
                gate,
                new P2PProtocolException("bad_request", SafeTruncate(ex.Message, 200)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"P2P 会话异常（{remote}）：{SafeTruncate(ex.Message, 160)}");
            await TrySendEncryptedErrorAsync(
                stream,
                session.Channel,
                gate,
                new P2PProtocolException("internal_error", "电脑处理请求失败。"),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Dispose();
            gate.Dispose();
        }
    }

    private async Task<P2PHandshakeSession> P2PHandshakeAsync(Stream stream, CancellationToken cancellationToken)
    {
        (P2PMessageType helloType, byte[] helloPayload) =
            await P2PFrameCodec.ReadPlainFrameAsync(stream, cancellationToken, maxPayload: 8192)
                .ConfigureAwait(false);
        if (helloType != P2PMessageType.Hello)
        {
            throw new P2PProtocolException("bad_frame", "握手第一帧必须是 HELLO。");
        }

        string clientNonceHex;
        string deviceName;
        using (JsonDocument hello = JsonDocument.Parse(helloPayload))
        {
            if (hello.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new P2PProtocolException("bad_frame", "HELLO 必须是 JSON 对象。");
            }

            if (!hello.RootElement.TryGetProperty("v", out JsonElement version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int protocolVersion) ||
                protocolVersion != 2)
            {
                throw new P2PProtocolException("bad_version", "仅支持 P2P 协议 v2。");
            }

            clientNonceHex = ReadString(hello.RootElement, "clientNonce")?.Trim().ToLowerInvariant()
                             ?? string.Empty;
            if (!P2PKeyDerivation.IsValidNonce(clientNonceHex))
            {
                throw new P2PProtocolException("bad_nonce", "clientNonce 无效。");
            }

            deviceName = ReadString(hello.RootElement, "device")?.Trim() ?? string.Empty;
            if (deviceName.Length > 80)
            {
                deviceName = deviceName[..80];
            }
        }

        string serverNonceHex = P2PKeyDerivation.NewNonceHex();
        string serverName;
        string p2pKeyId = string.Empty;
        var candidates = new List<(string Token, string DeviceName, P2PSessionKeys Keys)>();

        lock (_sync)
        {
            serverName = _settings.ServerName;
            foreach (PairedDeviceRecord device in _settings.Devices)
            {
                if (!P2PKeyDerivation.IsValidKey(device.P2PKey))
                {
                    continue;
                }

                try
                {
                    P2PSessionKeys keys = P2PKeyDerivation.DeriveSessionKeys(
                        device.P2PKey, clientNonceHex, serverNonceHex);
                    candidates.Add((device.Token, device.Name, keys));
                }
                catch (P2PProtocolException)
                {
                    // 单条损坏记录跳过
                }
            }

            if (candidates.Count == 1)
            {
                PairedDeviceRecord? single = _settings.Devices.FirstOrDefault(
                    device => string.Equals(device.Token, candidates[0].Token, StringComparison.Ordinal));
                if (single is not null)
                {
                    p2pKeyId = P2PProtocol.KeyId(single.P2PKey);
                }
            }
        }

        byte[] challenge = SerializeP2P(new
        {
            serverNonce = serverNonceHex,
            serverName,
            p2pKeyId,
        });
        await P2PFrameCodec.WritePlainFrameAsync(stream, P2PMessageType.Challenge, challenge, cancellationToken)
            .ConfigureAwait(false);

        (P2PMessageType authType, byte[] authPayload) =
            await P2PFrameCodec.ReadPlainFrameAsync(stream, cancellationToken, maxPayload: 8192)
                .ConfigureAwait(false);
        if (authType == P2PMessageType.Error)
        {
            throw new P2PProtocolException("auth_failed", "客户端报告握手失败。");
        }

        if (authType != P2PMessageType.Auth)
        {
            throw new P2PProtocolException("bad_frame", "握手第二帧必须是 AUTH。");
        }

        string proof;
        using (JsonDocument auth = JsonDocument.Parse(authPayload))
        {
            if (auth.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new P2PProtocolException("bad_frame", "AUTH 必须是 JSON 对象。");
            }

            proof = ReadString(auth.RootElement, "proof")?.Trim().ToLowerInvariant() ?? string.Empty;
        }

        (string Token, string DeviceName, P2PSessionKeys Keys)? matched = null;
        foreach ((string token, string device, P2PSessionKeys keys) in candidates)
        {
            // 对所有已配对记录都执行定长比较，不提前退出（避免通过响应时间识别命中下标）。
            bool hit = P2PKeyDerivation.FixedTimeEquals(keys.ClientProofHex, proof);
            if (hit && matched is null)
            {
                matched = (token, device, keys);
            }
        }

        if (matched is null)
        {
            throw new P2PProtocolException("auth_failed", "配对密钥校验失败，请重新配对。");
        }

        byte[] authOk = SerializeP2P(new
        {
            proof = matched.Value.Keys.ServerProofHex,
            serverName,
        });
        await P2PFrameCodec.WritePlainFrameAsync(stream, P2PMessageType.AuthOk, authOk, cancellationToken)
            .ConfigureAwait(false);

        P2PSecureChannel channel = P2PSecureChannel.FromSessionKeys(
            matched.Value.Keys, clientNonceHex, serverNonceHex, isClient: false);

        lock (_sync)
        {
            PairedDeviceRecord? device = _settings.Devices.FirstOrDefault(
                candidate => string.Equals(candidate.Token, matched.Value.Token, StringComparison.Ordinal));
            if (device is not null)
            {
                device.LastSeen = _clock();
                _settings.LastConnection = device.LastSeen;
                SaveSettingsLocked();
            }
        }

        PublishSnapshot();
        string authenticatedName = string.IsNullOrWhiteSpace(matched.Value.DeviceName)
            ? deviceName
            : matched.Value.DeviceName;
        return new P2PHandshakeSession(authenticatedName, channel);
    }

    private static async Task<(P2PMessageType Type, byte[] Payload)> ReadEncryptedWithIdleAsync(
        P2PSecureChannel channel,
        Stream stream,
        CancellationToken serverToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        cts.CancelAfter(P2PProtocol.IdleTimeout);
        return await channel.ReadAsync(stream, cts.Token).ConfigureAwait(false);
    }

    private static async Task TrySendPlainErrorAsync(Stream stream, P2PProtocolException error)
    {
        try
        {
            byte[] payload = SerializeP2P(new { code = error.Code, message = error.Message });
            await P2PFrameCodec.WritePlainFrameAsync(
                stream, P2PMessageType.Error, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException)
        {
            // 对端已断开
        }
    }

    private static async Task TrySendEncryptedErrorAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PProtocolException error,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[] payload = SerializeP2P(new { code = error.Code, message = error.Message });
            await SendEncryptedAsync(
                stream, channel, gate, P2PMessageType.Error, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException or P2PProtocolException)
        {
            // 对端已断开
        }
    }

    // ============================ 工作流列表 ============================

    private async Task HandleListWorkflowsAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PhoneWorkflowInfo> workflows = GetAvailableWorkflows();
        var payload = new
        {
            workflows = workflows.Take(P2PProtocol.MaxWorkflows).Select(static workflow => new
            {
                id = workflow.Id,
                name = workflow.Name,
                description = workflow.Description,
            }).ToArray(),
        };
        await SendEncryptedJsonAsync(
            stream, channel, gate, P2PMessageType.Workflows, payload, cancellationToken).ConfigureAwait(false);
    }

    // ============================ 电脑结果：LIST_RESULTS / GET_RESULT ============================

    private async Task HandleListResultsAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        string syncDirectory;
        lock (_sync)
        {
            syncDirectory = _settings.SyncDirectory;
        }

        IReadOnlyList<PhoneResultInfo> results = PhoneResultStore.List(syncDirectory, 200);
        var payload = new
        {
            items = results.Select(static result => new
            {
                id = result.Id,
                name = result.FileName,
                fileName = result.FileName,
                size = result.Size,
                sha256 = result.Sha256,
                workflowId = result.WorkflowId,
                createdAtMs = result.CreatedAtMs,
            }).ToArray(),
        };
        await SendEncryptedJsonAsync(
            stream, channel, gate, P2PMessageType.PcResults, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task HandleGetResultAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length is <= 0 or > 8192)
        {
            throw new P2PProtocolException("bad_request", "GET_RESULT 参数无效。");
        }

        string id;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = 8,
            });
            id = document.RootElement.TryGetProperty("id", out JsonElement element) &&
                 element.ValueKind == JsonValueKind.String
                ? (element.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;
        }
        catch (JsonException)
        {
            throw new P2PProtocolException("bad_request", "GET_RESULT JSON 无效。");
        }

        string syncDirectory;
        lock (_sync)
        {
            syncDirectory = _settings.SyncDirectory;
        }

        PhoneProcessingResult result = PhoneResultStore.Find(syncDirectory, id)
            ?? throw new P2PProtocolException("result_not_found", "电脑上找不到该结果。");
        await SendJobResultAsync(stream, channel, gate, result.JobId, result, cancellationToken)
            .ConfigureAwait(false);
    }

    // ============================ 电脑相册：LIST_ALBUM / GET_ALBUM_FILE ============================

    private sealed record AlbumItemInfo(
        string Id,
        string Name,
        long Size,
        long ModifiedMs,
        bool IsVideo);

    private static bool IsAlbumImage(string extension) =>
        extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".heif" or ".gif" or ".bmp";

    private static bool IsAlbumVideo(string extension) =>
        extension is ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".m4v";

    private static string AlbumRoot(string syncDirectory)
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return Directory.Exists(pictures) ? pictures : syncDirectory;
    }

    private async Task HandleListAlbumAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        string syncDirectory;
        lock (_sync)
        {
            syncDirectory = _settings.SyncDirectory;
        }

        string root = AlbumRoot(syncDirectory);
        var items = new List<AlbumItemInfo>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (items.Count >= 600)
                {
                    break;
                }

                string extension = Path.GetExtension(file).ToLowerInvariant();
                bool isVideo = IsAlbumVideo(extension);
                if (!isVideo && !IsAlbumImage(extension))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length <= 0 || info.Length > P2PProtocol.MaxResultBytes)
                    {
                        continue;
                    }

                    items.Add(new AlbumItemInfo(
                        Path.GetRelativePath(root, file),
                        info.Name,
                        info.Length,
                        new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        isVideo));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or ArgumentException or NotSupportedException)
                {
                    // 单个文件不可读不影响列表
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录不可读：返回空列表
        }

        var payload = new
        {
            items = items
                .OrderByDescending(static item => item.ModifiedMs)
                .Take(600)
                .Select(static item => new
                {
                    id = item.Id,
                    name = item.Name,
                    size = item.Size,
                    mtimeMs = item.ModifiedMs,
                    isVideo = item.IsVideo,
                })
                .ToArray(),
        };
        await SendEncryptedJsonAsync(
            stream, channel, gate, P2PMessageType.AlbumFiles, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task HandleGetAlbumFileAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length is <= 0 or > 8192)
        {
            throw new P2PProtocolException("bad_request", "GET_ALBUM_FILE 参数无效。");
        }

        string id;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = 8,
            });
            id = document.RootElement.TryGetProperty("id", out JsonElement element) &&
                 element.ValueKind == JsonValueKind.String
                ? (element.GetString() ?? string.Empty).Trim()
                : string.Empty;
        }
        catch (JsonException)
        {
            throw new P2PProtocolException("bad_request", "GET_ALBUM_FILE JSON 无效。");
        }

        if (id.Length is <= 0 or > 1024 || Path.IsPathRooted(id) || id.Contains(".."))
        {
            throw new P2PProtocolException("bad_request", "相册文件路径无效。");
        }

        string syncDirectory;
        lock (_sync)
        {
            syncDirectory = _settings.SyncDirectory;
        }

        string root = Path.GetFullPath(AlbumRoot(syncDirectory));
        string fullPath = Path.GetFullPath(Path.Combine(root, id));
        string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new P2PProtocolException("bad_request", "相册文件路径越界。");
        }

        string extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!IsAlbumImage(extension) && !IsAlbumVideo(extension))
        {
            throw new P2PProtocolException("bad_request", "只支持相册图片/视频。");
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0 || info.Length > P2PProtocol.MaxResultBytes)
        {
            throw new P2PProtocolException("result_missing", "相册文件不存在或超过 512 MB。");
        }

        var result = new PhoneProcessingResult(
            id, fullPath, info.Name, info.Length, string.Empty);
        await SendJobResultAsync(stream, channel, gate, id, result, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 低清缩略图：kind=album 读取 Pictures 下的图片，kind=result 读取“电脑处理结果”；
    /// 解码后缩放到最长边 ≤ maxSize（默认 480），JPEG 75 回传。视频不生成缩略图。
    /// </summary>
    private async Task HandleGetThumbAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length is <= 0 or > 8192)
        {
            throw new P2PProtocolException("bad_request", "GET_THUMB 参数无效。");
        }

        string kind;
        string id;
        int maxSize;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = 8,
            });
            JsonElement root = document.RootElement;
            kind = root.TryGetProperty("kind", out JsonElement kindElement) &&
                   kindElement.ValueKind == JsonValueKind.String
                ? (kindElement.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;
            id = root.TryGetProperty("id", out JsonElement idElement) &&
                 idElement.ValueKind == JsonValueKind.String
                ? (idElement.GetString() ?? string.Empty).Trim()
                : string.Empty;
            maxSize = root.TryGetProperty("maxSize", out JsonElement sizeElement) &&
                      sizeElement.ValueKind == JsonValueKind.Number
                ? sizeElement.GetInt32()
                : 480;
        }
        catch (JsonException)
        {
            throw new P2PProtocolException("bad_request", "GET_THUMB JSON 无效。");
        }

        if (kind is not ("album" or "result") ||
            id.Length is <= 0 or > 1024 ||
            Path.IsPathRooted(id) || id.Contains(".."))
        {
            throw new P2PProtocolException("bad_request", "缩略图参数无效。");
        }

        maxSize = Math.Clamp(maxSize, 64, 512);
        string syncDirectory;
        lock (_sync)
        {
            syncDirectory = _settings.SyncDirectory;
        }

        string fullPath;
        if (kind == "result")
        {
            PhoneProcessingResult? stored = PhoneResultStore.Find(syncDirectory, id);
            if (stored is null)
            {
                throw new P2PProtocolException("result_missing", "处理结果不存在。");
            }

            fullPath = stored.FilePath;
        }
        else
        {
            string root = Path.GetFullPath(AlbumRoot(syncDirectory));
            fullPath = Path.GetFullPath(Path.Combine(root, id));
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new P2PProtocolException("bad_request", "相册文件路径越界。");
            }
        }

        string extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!IsAlbumImage(extension))
        {
            throw new P2PProtocolException("bad_request", "视频或非图片文件不支持缩略图。");
        }

        if (!File.Exists(fullPath) || new FileInfo(fullPath).Length <= 0)
        {
            throw new P2PProtocolException("result_missing", "缩略图源文件不存在。");
        }

        string tempPath = Path.Combine(
            Path.GetTempPath(), $"lumacraft_thumb_{Guid.NewGuid():N}.jpg");
        try
        {
            using (SKBitmap? source = SKBitmap.Decode(fullPath))
            {
                if (source is null)
                {
                    throw new P2PProtocolException("bad_request", "无法解码图片。");
                }

                float scale = Math.Min(1f, (float)maxSize / Math.Max(source.Width, source.Height));
                int targetWidth = Math.Max(1, (int)MathF.Round(source.Width * scale));
                int targetHeight = Math.Max(1, (int)MathF.Round(source.Height * scale));
                using SKBitmap resized = scale >= 0.999f
                    ? source.Copy()
                    : SkiaImageCodec.Resize(
                        source, targetWidth, targetHeight, 2_000_000, cancellationToken);
                using SKImage image = SKImage.FromBitmap(resized);
                using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 75)
                    ?? throw new P2PProtocolException("internal_error", "缩略图编码失败。");
                byte[] encoded = data.ToArray();
                await File.WriteAllBytesAsync(tempPath, encoded, cancellationToken)
                    .ConfigureAwait(false);
            }

            var result = new PhoneProcessingResult(
                $"thumb:{kind}:{id}",
                tempPath,
                "thumb.jpg",
                new FileInfo(tempPath).Length,
                string.Empty);
            await SendJobResultAsync(
                stream, channel, gate, $"thumb:{kind}:{id}", result, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception)
            {
                // 临时文件清理失败忽略。
            }
        }
    }

    // ============================ 上传：PUT_BEGIN / CHUNK / END ============================

    private sealed record P2PBeginRequest(
        string TransferId,
        string FileName,
        long Size,
        string Sha256,
        int ChunkSize,
        string? WorkflowId,
        bool ReturnResult,
        long LastModifiedMs);

    private sealed class P2PTransferState : IDisposable
    {
        private FileStream? _stream;

        public P2PTransferState(
            P2PBeginRequest request,
            FileStream stream,
            string partPath,
            string metaPath,
            int nextChunk,
            long receivedBytes)
        {
            Request = request;
            _stream = stream;
            PartPath = partPath;
            MetaPath = metaPath;
            NextChunk = nextChunk;
            ReceivedBytes = receivedBytes;
        }

        public P2PBeginRequest Request { get; }

        public FileStream Stream => _stream ?? throw new P2PProtocolException("bad_state", "上传流已关闭。");

        public string PartPath { get; }

        public string MetaPath { get; }

        public int NextChunk { get; set; }

        public long ReceivedBytes { get; set; }

        public int ChunksSinceAck { get; set; }

        public void CloseStream()
        {
            FileStream? stream = _stream;
            _stream = null;
            try
            {
                stream?.Dispose();
            }
            catch (Exception)
            {
                // 关闭失败忽略
            }
        }

        public void Dispose()
        {
            CloseStream();
        }
    }

    private sealed class P2PConnectionState : IDisposable
    {
        public P2PTransferState? Transfer { get; set; }

        public string? ActiveJobId { get; set; }

        public CancellationTokenSource? ActiveJobCts { get; set; }

        public Task? ActiveJobTask { get; set; }

        public void Dispose()
        {
            Transfer?.Dispose();
            Transfer = null;

            try
            {
                ActiveJobCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }

            ActiveJobCts?.Dispose();
            ActiveJobCts = null;
        }
    }

    private async Task HandlePutBeginAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PConnectionState state,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        P2PBeginRequest request = ParsePutBegin(payload);

        if (request.WorkflowId is not null)
        {
            IPhoneProcessingHost? host;
            lock (_sync)
            {
                host = _processingHost;
            }

            if (host is null)
            {
                throw new P2PProtocolException("workflow_unavailable", "电脑端未启用工作流处理。");
            }

            IReadOnlyList<PhoneWorkflowInfo> available;
            try
            {
                available = host.ListWorkflows();
            }
            catch (Exception ex)
            {
                throw new P2PProtocolException(
                    "workflow_unavailable", $"电脑端工作流列表不可用：{SafeTruncate(ex.Message, 120)}");
            }

            if (!available.Any(workflow => string.Equals(
                    workflow.Id, request.WorkflowId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new P2PProtocolException("workflow_not_found", "电脑端没有该工作流。");
            }
        }

        state.Transfer?.Dispose();
        state.Transfer = null;

        string folder;
        lock (_sync)
        {
            folder = _settings.SyncDirectory;
        }

        string partDirectory = Path.Combine(folder, ".lumacraft-part");
        Directory.CreateDirectory(partDirectory);
        string partPath = Path.Combine(partDirectory, request.TransferId + ".part");
        string metaPath = Path.Combine(partDirectory, request.TransferId + ".json");

        long existing = 0;
        bool metaMatches = TryReadTransferMeta(metaPath, out P2PTransferMeta? meta) &&
                           meta is not null &&
                           meta.Matches(request);
        if (!metaMatches)
        {
            TryDeleteFile(partPath);
            TryDeleteFile(metaPath);
        }
        else if (File.Exists(partPath))
        {
            existing = new FileInfo(partPath).Length;
        }

        P2PResumeState resume = P2PTransferMath.ComputeResume(existing, request.Size, request.ChunkSize);
        FileStream partStream = new(
            partPath,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous);
        try
        {
            if (partStream.Length != resume.TruncatedLength)
            {
                partStream.SetLength(resume.TruncatedLength);
            }

            partStream.Seek(0, SeekOrigin.End);
        }
        catch
        {
            partStream.Dispose();
            throw;
        }

        try
        {
            WriteTransferMeta(metaPath, request);
        }
        catch
        {
            partStream.Dispose();
            throw;
        }

        state.Transfer = new P2PTransferState(
            request, partStream, partPath, metaPath, resume.NextChunk, resume.TruncatedLength);
        await SendAckAsync(
            stream,
            channel,
            gate,
            request.TransferId,
            resume.TruncatedLength,
            resume.NextChunk,
            complete: resume.Complete,
            saved: null,
            jobId: null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePutChunkAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PConnectionState state,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        P2PTransferState transfer = state.Transfer ??
            throw new P2PProtocolException("bad_state", "尚未发送 PUT_BEGIN。");

        if (!P2PChunkCodec.TryDecode(
                payload,
                transfer.Request.ChunkSize,
                out int index,
                out int dataOffset,
                out int dataLength,
                out string? decodeError))
        {
            throw new P2PProtocolException("bad_chunk", decodeError ?? "分片格式非法。");
        }

        if (index != transfer.NextChunk)
        {
            throw new P2PProtocolException("bad_chunk", $"分片顺序错误：期望 {transfer.NextChunk}，收到 {index}。");
        }

        int expectedLength = P2PTransferMath.GetExpectedChunkLength(
            index, transfer.Request.Size, transfer.Request.ChunkSize);
        if (dataLength != expectedLength)
        {
            throw new P2PProtocolException(
                "bad_chunk", $"分片长度错误：期望 {expectedLength}，收到 {dataLength}。");
        }

        await transfer.Stream.WriteAsync(
            payload.AsMemory(dataOffset, dataLength), cancellationToken).ConfigureAwait(false);
        transfer.NextChunk++;
        transfer.ReceivedBytes += dataLength;
        transfer.ChunksSinceAck++;

        int totalChunks = P2PTransferMath.ComputeChunkCount(
            transfer.Request.Size, transfer.Request.ChunkSize);
        if (transfer.ChunksSinceAck >= P2PProtocol.AckIntervalChunks ||
            transfer.NextChunk >= totalChunks)
        {
            await transfer.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            transfer.ChunksSinceAck = 0;
            await SendAckAsync(
                stream,
                channel,
                gate,
                transfer.Request.TransferId,
                transfer.ReceivedBytes,
                transfer.NextChunk,
                complete: false,
                saved: null,
                jobId: null,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandlePutEndAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PConnectionState state,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        P2PTransferState transfer = state.Transfer ??
            throw new P2PProtocolException("bad_state", "尚未发送 PUT_BEGIN。");

        string transferId;
        using (JsonDocument document = JsonDocument.Parse(payload))
        {
            transferId = ReadString(document.RootElement, "transferId")?.Trim().ToLowerInvariant()
                         ?? string.Empty;
        }

        if (!string.Equals(transferId, transfer.Request.TransferId, StringComparison.Ordinal))
        {
            throw new P2PProtocolException("bad_request", "PUT_END transferId 不匹配。");
        }

        int totalChunks = P2PTransferMath.ComputeChunkCount(
            transfer.Request.Size, transfer.Request.ChunkSize);
        if (transfer.NextChunk < totalChunks)
        {
            throw new P2PProtocolException("incomplete_upload", "上传分片尚未接收完整。");
        }

        transfer.CloseStream();

        long actualLength;
        try
        {
            actualLength = new FileInfo(transfer.PartPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new P2PProtocolException("bad_state", "无法读取上传临时文件。");
        }

        if (actualLength != transfer.Request.Size)
        {
            throw new P2PProtocolException(
                "incomplete_upload", $"上传大小不一致：{actualLength}/{transfer.Request.Size}。");
        }

        string actualSha;
        try
        {
            actualSha = await ComputeFileSha256Async(transfer.PartPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new P2PProtocolException("bad_state", $"校验上传文件失败：{SafeTruncate(ex.Message, 120)}");
        }

        if (!P2PKeyDerivation.FixedTimeEquals(actualSha, transfer.Request.Sha256))
        {
            TryDeleteFile(transfer.PartPath);
            TryDeleteFile(transfer.MetaPath);
            state.Transfer = null;
            throw new P2PProtocolException("checksum_failed", "上传文件 SHA-256 校验失败。");
        }

        string folder;
        lock (_sync)
        {
            folder = _settings.SyncDirectory;
        }

        string savedName;
        string savedPath;
        try
        {
            Directory.CreateDirectory(folder);
            savedPath = MoveToUniqueFile(
                transfer.PartPath, folder, transfer.Request.FileName, out savedName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            throw new P2PProtocolException("save_failed", $"保存文件失败：{SafeTruncate(ex.Message, 120)}");
        }

        TryDeleteFile(transfer.MetaPath);
        P2PBeginRequest request = transfer.Request;
        state.Transfer = null;

        DateTimeOffset now = _clock();
        lock (_sync)
        {
            if (_settings.Received < int.MaxValue)
            {
                _settings.Received++;
            }

            _settings.LastConnection = now;
            SaveSettingsLocked();
        }

        PublishSnapshot();

        try
        {
            UploadCompleted?.Invoke(new PhoneSyncUploadReceipt(savedName, request.Size, folder, now));
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"上传完成回调失败：{ex.Message}");
        }

        await SendAckAsync(
            stream,
            channel,
            gate,
            request.TransferId,
            request.Size,
            totalChunks,
            complete: true,
            saved: savedName,
            jobId: null,
            cancellationToken).ConfigureAwait(false);

        if (request.WorkflowId is not null)
        {
            await StartProcessingJobAsync(
                stream, channel, gate, state, request, savedPath, cancellationToken).ConfigureAwait(false);
        }
    }

    // ============================ 电脑处理任务 ============================

    private async Task StartProcessingJobAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PConnectionState state,
        P2PBeginRequest request,
        string imagePath,
        CancellationToken serverToken)
    {
        IPhoneProcessingHost? host;
        lock (_sync)
        {
            host = _processingHost;
        }

        if (host is null)
        {
            await SendEncryptedJsonAsync(
                stream,
                channel,
                gate,
                P2PMessageType.JobError,
                new { jobId = string.Empty, message = "电脑端未启用工作流处理。" },
                serverToken).ConfigureAwait(false);
            return;
        }

        if (state.ActiveJobCts is not null)
        {
            await SendEncryptedJsonAsync(
                stream,
                channel,
                gate,
                P2PMessageType.JobError,
                new { jobId = state.ActiveJobId ?? string.Empty, message = "已有任务在处理，请稍后再试。" },
                serverToken).ConfigureAwait(false);
            return;
        }

        string jobId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string outputDirectory = Path.Combine(
            Path.GetTempPath(), "LumaCraft", "phone-jobs", jobId);

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await SendEncryptedJsonAsync(
                stream,
                channel,
                gate,
                P2PMessageType.JobError,
                new { jobId, message = $"无法创建任务临时目录：{SafeTruncate(ex.Message, 120)}" },
                serverToken).ConfigureAwait(false);
            return;
        }

        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        state.ActiveJobId = jobId;
        state.ActiveJobCts = jobCts;

        await SendEncryptedJsonAsync(
            stream,
            channel,
            gate,
            P2PMessageType.JobAccepted,
            new { jobId, transferId = request.TransferId },
            serverToken).ConfigureAwait(false);

        var progressRelay = new JobProgressRelay(progress =>
        {
            _ = SendJobProgressSafeAsync(stream, channel, gate, progress, jobCts.Token);
        });

        Task jobTask = Task.Run(async () =>
        {
            PhoneProcessingResult? result = null;
            bool processingFailed = false;
            try
            {
                try
                {
                    result = await host.ProcessAsync(
                        new PhoneProcessingRequest(
                            jobId, request.TransferId, imagePath, request.WorkflowId!, outputDirectory),
                        progressRelay,
                        jobCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    processingFailed = true;
                    await SendEncryptedJsonSafeAsync(
                        stream,
                        channel,
                        gate,
                        P2PMessageType.JobError,
                        new { jobId, message = "任务已取消。" },
                        serverToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    processingFailed = true;
                    RaiseDiagnostic($"P2P 处理任务失败（{jobId}）：{SafeTruncate(ex.Message, 160)}");
                    await SendEncryptedJsonSafeAsync(
                        stream,
                        channel,
                        gate,
                        P2PMessageType.JobError,
                        new { jobId, message = SafeTruncate(ex.Message, 300) },
                        serverToken).ConfigureAwait(false);
                }

                if (!processingFailed && result is not null)
                {
                    try
                    {
                        await SendJobResultAsync(stream, channel, gate, jobId, result, jobCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 会话已结束：结果已写入“电脑处理结果”，手机可稍后重新下载。
                    }
                    catch (Exception ex)
                    {
                        RaiseDiagnostic(
                            $"结果已保存，但回传失败（{jobId}）：{SafeTruncate(ex.Message, 160)}；" +
                            "可在手机“电脑结果”里重新下载。");
                    }
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(outputDirectory))
                    {
                        Directory.Delete(outputDirectory, recursive: true);
                    }
                }
                catch (Exception)
                {
                    // 临时目录清理失败不影响结果
                }

                state.ActiveJobId = null;
                if (ReferenceEquals(state.ActiveJobCts, jobCts))
                {
                    state.ActiveJobCts = null;
                }

                jobCts.Dispose();
            }
        }, CancellationToken.None);

        state.ActiveJobTask = jobTask;
    }

    private void HandleCancel(P2PConnectionState state, byte[] payload)
    {
        string jobId;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            jobId = ReadString(document.RootElement, "jobId")?.Trim() ?? string.Empty;
        }
        catch (JsonException)
        {
            return;
        }

        if (string.Equals(state.ActiveJobId, jobId, StringComparison.Ordinal))
        {
            try
            {
                state.ActiveJobCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已结束
            }
        }
    }

    private async Task SendJobResultAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        string jobId,
        PhoneProcessingResult result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.FilePath) || !File.Exists(result.FilePath))
        {
            throw new P2PProtocolException("result_missing", "工作流没有产生结果文件。");
        }

        var info = new FileInfo(result.FilePath);
        if (info.Length <= 0 || info.Length > P2PProtocol.MaxResultBytes)
        {
            throw new P2PProtocolException("result_too_large", "结果文件为空或超过 512 MB。");
        }

        string sha256 = P2PKeyDerivation.IsHex(result.Sha256, P2PProtocol.KeyHexLength)
            ? result.Sha256.ToLowerInvariant()
            : await ComputeFileSha256Async(result.FilePath, cancellationToken).ConfigureAwait(false);
        string fileName = UploadFileName.Sanitize(result.FileName);
        if (fileName.Length == 0)
        {
            fileName = "lumacraft_pc.jpg";
        }

        await SendEncryptedJsonAsync(
            stream,
            channel,
            gate,
            P2PMessageType.ResultBegin,
            new
            {
                jobId,
                fileName,
                size = info.Length,
                sha256,
                chunkSize = P2PProtocol.ChunkSize,
            },
            cancellationToken).ConfigureAwait(false);

        await using (var source = new FileStream(
                         result.FilePath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read,
                         bufferSize: P2PProtocol.ChunkSize,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[P2PProtocol.ChunkSize];
            int index = 0;
            while (true)
            {
                int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                byte[] chunk = P2PChunkCodec.Encode(index, buffer.AsSpan(0, read));
                await SendEncryptedAsync(
                    stream, channel, gate, P2PMessageType.ResultChunk, chunk, cancellationToken)
                    .ConfigureAwait(false);
                index++;
            }
        }

        await SendEncryptedJsonAsync(
            stream, channel, gate, P2PMessageType.ResultEnd, new { jobId }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task SendJobProgressSafeAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        PhoneProcessingProgress progress,
        CancellationToken cancellationToken)
    {
        try
        {
            await SendEncryptedJsonAsync(
                stream,
                channel,
                gate,
                P2PMessageType.JobProgress,
                new
                {
                    jobId = progress.JobId,
                    percent = Math.Clamp(progress.Percent, 0, 100),
                    stage = progress.Stage,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException or P2PProtocolException)
        {
            // 连接断开后忽略进度
        }
    }

    private static async Task SendEncryptedJsonSafeAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PMessageType type,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await SendEncryptedJsonAsync(stream, channel, gate, type, payload, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException or P2PProtocolException)
        {
            // 连接断开后忽略
        }
    }

    private sealed class JobProgressRelay : IProgress<PhoneProcessingProgress>
    {
        private readonly Action<PhoneProcessingProgress> _send;
        private readonly object _sync = new();
        private double _lastPercent = -1;
        private DateTimeOffset _lastSent = DateTimeOffset.MinValue;

        public JobProgressRelay(Action<PhoneProcessingProgress> send)
        {
            _send = send;
        }

        public void Report(PhoneProcessingProgress value)
        {
            bool send;
            lock (_sync)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                double percent = Math.Clamp(value.Percent, 0, 100);
                send = percent >= 100 ||
                       _lastPercent < 0 ||
                       percent - _lastPercent >= 1 ||
                       now - _lastSent >= TimeSpan.FromMilliseconds(400);
                if (send)
                {
                    _lastPercent = percent;
                    _lastSent = now;
                }
            }

            if (send)
            {
                try
                {
                    _send(value);
                }
                catch (Exception)
                {
                    // 进度发送失败不得中断工作流
                }
            }
        }
    }

    // ============================ 上传辅助 ============================

    private static P2PBeginRequest ParsePutBegin(byte[] payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new P2PProtocolException("bad_request", "PUT_BEGIN 必须是 JSON 对象。");
        }

        string transferId = (ReadString(root, "transferId")?.Trim() ?? string.Empty).ToLowerInvariant();
        if (!P2PTransferMath.IsValidTransferId(transferId))
        {
            throw new P2PProtocolException("bad_request", "transferId 必须是 32 位十六进制。");
        }

        string rawName = ReadString(root, "fileName")?.Trim() ?? string.Empty;
        string fileName = UploadFileName.Sanitize(rawName);
        if (fileName.Length == 0)
        {
            throw new P2PProtocolException("invalid_filename", "fileName 无效。");
        }

        if (!TryGetInt64(root, "size", out long size) ||
            size <= 0 ||
            size > P2PProtocol.MaxTransferBytes)
        {
            throw new P2PProtocolException("bad_request", "size 必须位于 1..512 MB。");
        }

        string sha256 = (ReadString(root, "sha256")?.Trim() ?? string.Empty).ToLowerInvariant();
        if (!P2PKeyDerivation.IsHex(sha256, P2PProtocol.KeyHexLength))
        {
            throw new P2PProtocolException("bad_request", "sha256 必须是 64 位十六进制。");
        }

        int chunkSize = P2PProtocol.ChunkSize;
        if (root.TryGetProperty("chunkSize", out JsonElement chunkElement) ||
            TryGetPropertyIgnoreCase(root, "chunkSize", out chunkElement))
        {
            if (chunkElement.ValueKind != JsonValueKind.Number ||
                !chunkElement.TryGetInt32(out chunkSize) ||
                chunkSize is < 1 or > P2PProtocol.MaxChunkSize)
            {
                throw new P2PProtocolException("bad_request", "chunkSize 必须是 1..1 MiB。");
            }
        }

        string? workflowId = ReadString(root, "workflowId")?.Trim();
        if (string.IsNullOrEmpty(workflowId))
        {
            workflowId = null;
        }
        else if (!WorkflowIdRules.IsValid(workflowId))
        {
            throw new P2PProtocolException("invalid_workflow", "workflowId 含非法路径或字符。");
        }

        bool returnResult = false;
        if (root.TryGetProperty("returnResult", out JsonElement returnElement) ||
            TryGetPropertyIgnoreCase(root, "returnResult", out returnElement))
        {
            returnResult = returnElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new P2PProtocolException("bad_request", "returnResult 必须是布尔值。"),
            };
        }

        if (workflowId is not null && !returnResult)
        {
            throw new P2PProtocolException("bad_request", "指定 workflowId 时 returnResult 必须为 true。");
        }

        long lastModifiedMs = 0;
        if (TryGetPropertyIgnoreCase(root, "lastModifiedMs", out JsonElement modifiedElement) &&
            modifiedElement.ValueKind == JsonValueKind.Number)
        {
            modifiedElement.TryGetInt64(out lastModifiedMs);
        }

        return new P2PBeginRequest(
            transferId, fileName, size, sha256, chunkSize, workflowId, returnResult, lastModifiedMs);
    }

    private sealed record P2PTransferMeta(
        string TransferId,
        string FileName,
        long Size,
        string Sha256,
        int ChunkSize,
        string? WorkflowId)
    {
        public bool Matches(P2PBeginRequest request)
        {
            return string.Equals(TransferId, request.TransferId, StringComparison.Ordinal) &&
                   string.Equals(FileName, request.FileName, StringComparison.Ordinal) &&
                   Size == request.Size &&
                   ChunkSize == request.ChunkSize &&
                   string.Equals(Sha256, request.Sha256, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(WorkflowId, request.WorkflowId, StringComparison.Ordinal);
        }
    }

    private static bool TryReadTransferMeta(string metaPath, out P2PTransferMeta? meta)
    {
        meta = null;
        try
        {
            var info = new FileInfo(metaPath);
            if (!info.Exists || info.Length <= 0 || info.Length > 16 * 1024)
            {
                return false;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(metaPath));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string transferId = ReadString(root, "transferId")?.Trim().ToLowerInvariant() ?? string.Empty;
            string fileName = ReadString(root, "fileName")?.Trim() ?? string.Empty;
            string sha256 = ReadString(root, "sha256")?.Trim().ToLowerInvariant() ?? string.Empty;
            string? workflowId = ReadString(root, "workflowId")?.Trim();
            if (string.IsNullOrEmpty(workflowId))
            {
                workflowId = null;
            }

            if (!P2PTransferMath.IsValidTransferId(transferId) ||
                fileName.Length == 0 ||
                !P2PKeyDerivation.IsHex(sha256, P2PProtocol.KeyHexLength) ||
                !TryGetInt64(root, "size", out long size) ||
                !TryGetInt64(root, "chunkSize", out long chunkSize) ||
                chunkSize is < 1 or > P2PProtocol.MaxChunkSize)
            {
                return false;
            }

            meta = new P2PTransferMeta(transferId, fileName, size, sha256, (int)chunkSize, workflowId);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void WriteTransferMeta(string metaPath, P2PBeginRequest request)
    {
        byte[] json = SerializeP2P(new
        {
            transferId = request.TransferId,
            fileName = request.FileName,
            size = request.Size,
            sha256 = request.Sha256,
            chunkSize = request.ChunkSize,
            workflowId = request.WorkflowId,
            lastModifiedMs = request.LastModifiedMs,
        });
        string tempPath = metaPath + ".tmp";
        File.WriteAllBytes(tempPath, json);
        File.Move(tempPath, metaPath, overwrite: true);
    }

    private static string MoveToUniqueFile(
        string sourcePath,
        string directory,
        string fileName,
        out string savedName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        for (int index = 0; index < UniqueFileWriter.MaxAttempts; index++)
        {
            string candidate = index == 0 ? fileName : $"{stem}_{index}{extension}";
            string candidatePath = Path.Combine(directory, candidate);
            try
            {
                File.Move(sourcePath, candidatePath, overwrite: false);
                savedName = candidate;
                return candidatePath;
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // 重名：继续尝试下一个后缀
            }
        }

        throw new IOException($"目录“{directory}”中无法为“{fileName}”生成唯一文件名。");
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
        }

        return P2PKeyDerivation.BytesToHex(hash.GetHashAndReset());
    }

    private static async Task SendAckAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        string transferId,
        long receivedBytes,
        int nextChunk,
        bool complete,
        string? saved,
        string? jobId,
        CancellationToken cancellationToken)
    {
        await SendEncryptedJsonAsync(
            stream,
            channel,
            gate,
            P2PMessageType.Ack,
            new
            {
                transferId,
                receivedBytes,
                nextChunk,
                complete,
                saved = saved ?? string.Empty,
                jobId = jobId ?? string.Empty,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendEncryptedJsonAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PMessageType type,
        object payload,
        CancellationToken cancellationToken)
    {
        byte[] json = SerializeP2P(payload);
        await SendEncryptedAsync(stream, channel, gate, type, json, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task SendEncryptedAsync(
        Stream stream,
        P2PSecureChannel channel,
        SemaphoreSlim gate,
        P2PMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await channel.WriteAsync(stream, type, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static byte[] SerializeP2P(object payload)
    {
        return JsonSerializer.SerializeToUtf8Bytes(payload, P2PJsonOptions);
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static bool TryGetInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return TryGetPropertyIgnoreCase(root, name, out JsonElement element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt64(out value);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string SafeTruncate(string? value, int maxLength)
    {
        string text = value ?? string.Empty;
        return text.Length <= maxLength ? text : text[..maxLength];
    }
}
