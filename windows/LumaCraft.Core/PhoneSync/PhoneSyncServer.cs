using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.PhoneSync;

/// <summary>HTTP/UDP 监听参数；端口设为 0 时由系统分配（仅测试使用）。</summary>
public sealed class PhoneSyncServerOptions
{
    /// <summary>HTTP 监听地址；默认 0.0.0.0（局域网可达）。</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>UDP 发现监听地址；默认 0.0.0.0。</summary>
    public IPAddress DiscoveryBindAddress { get; init; } = IPAddress.Any;

    /// <summary>HTTP 端口；默认 47821。</summary>
    public int HttpPort { get; init; } = PhoneSyncProtocol.DefaultHttpPort;

    /// <summary>UDP 发现端口；默认 47822。</summary>
    public int DiscoveryPort { get; init; } = PhoneSyncProtocol.DefaultDiscoveryPort;

    /// <summary>是否启动 UDP 发现（关闭后仍可手动输入 IP 连接）。</summary>
    public bool EnableDiscovery { get; init; } = true;

    /// <summary>是否启动 P2P v2 监听（默认开启；端口冲突只记录诊断，不影响 HTTP）。</summary>
    public bool EnableP2P { get; init; } = true;

    /// <summary>P2P 端口；默认 47823。测试可设为 0 由系统分配。</summary>
    public int P2PPort { get; init; } = P2PProtocol.DefaultPort;

    /// <summary>P2P 监听地址；null 表示跟随 <see cref="BindAddress"/>。</summary>
    public IPAddress? P2PBindAddress { get; init; }
}

/// <summary>供 UI 绑定的已配对设备信息（token 仅用于“取消配对”操作，不在界面展示）。</summary>
public sealed record PhoneSyncDeviceInfo(
    string Token,
    string Name,
    DateTimeOffset PairedAt,
    DateTimeOffset? LastSeen);

/// <summary>服务状态快照；所有字段不可变，可在任意线程读取后投递到 UI。</summary>
public sealed record PhoneSyncSnapshot(
    bool IsRunning,
    string ServerName,
    string LocalAddress,
    int HttpPort,
    int DiscoveryPort,
    string PairingCode,
    DateTimeOffset PairingCodeExpiresAt,
    int Received,
    string SyncDirectory,
    DateTimeOffset? LastConnection,
    IReadOnlyList<PhoneSyncDeviceInfo> Devices,
    string? Error,
    string? DiscoveryError,
    PhoneSyncP2PInfo P2P);

/// <summary>P2P v2 / BLE / 中继的状态快照（密钥不包含在内）。</summary>
public sealed record PhoneSyncP2PInfo(
    int Port,
    bool Listening,
    string? Error,
    string BleTicket,
    DateTimeOffset BleTicketExpiresAt,
    string BleStatus,
    string? BleError,
    bool RelayEnabled,
    string RelayHost,
    int RelayPort,
    string RelayRoom,
    bool RelayActive,
    string? RelayError);

/// <summary>成功接收一个文件后的回执（文件名、字节数、目录、时间）。</summary>
public sealed record PhoneSyncUploadReceipt(
    string FileName,
    long Bytes,
    string Folder,
    DateTimeOffset ReceivedAt);

/// <summary>
/// 手机同步服务（协议 v1）：
/// - TCP 47821 手写最小 HTTP/1.1（避免 HttpListener 的管理员 URL ACL 要求）；
/// - UDP 47822 接收 LUMACRAFT_DISCOVER_V1 并回复发现 JSON；
/// - /api/ping、/api/pair、/api/upload、/api/status 严格按协议实现；
/// - 配对码 5 分钟轮换、token 持久化、同 IP 连续失败 5 次锁定 1 分钟；
/// - 上传按 Content-Length 流式落盘，文件名清理且重名追加 _1；
/// - 启动/停止、端口占用、取消与异常均被捕获，不向调用方抛出导致崩溃。
/// </summary>
public sealed partial class PhoneSyncServer : IDisposable
{
    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNamingPolicy = null,
    };

    private readonly object _sync = new();
    private readonly PhoneSyncSettingsStore _store;
    private readonly PhoneSyncServerOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly PairingCodeManager _codes;
    private readonly PairFailureLimiter _limiter = new();

    private PhoneSyncSettings _settings;
    private TcpListener? _listener;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _discoveryTask;
    private readonly HashSet<Task> _clients = [];

    private bool _running;
    private bool _disposed;
    private string? _lastError;
    private string? _discoveryError;
    private int _boundHttpPort;
    private int _boundDiscoveryPort;
    private IPAddress _localAddress;

    public PhoneSyncServer(
        PhoneSyncSettingsStore? settingsStore = null,
        PhoneSyncServerOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        _store = settingsStore ?? new PhoneSyncSettingsStore();
        _options = options ?? new PhoneSyncServerOptions();
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);

        _settings = _store.Load();
        _settings.Normalize();

        DateTimeOffset? issuedAt = _settings.PairingCodeIssuedAt == default
            ? null
            : _settings.PairingCodeIssuedAt;
        _codes = new PairingCodeManager(_clock, _settings.PairingCode, issuedAt);
        _bleTickets = new BlePairingTicketManager(_clock);

        _boundHttpPort = _options.HttpPort;
        _boundDiscoveryPort = _options.DiscoveryPort;
        _localAddress = ResolveLocalAddress();
    }

    /// <summary>服务状态变化（启动/停止/配对/上传/设置变更/配对码轮换）。</summary>
    public event Action<PhoneSyncSnapshot>? SnapshotChanged;

    /// <summary>成功接收文件。</summary>
    public event Action<PhoneSyncUploadReceipt>? UploadCompleted;

    /// <summary>非致命诊断信息（端口占用、连接异常等），供宿主写日志。</summary>
    public event Action<string>? Diagnostic;

    /// <summary>服务是否正在监听。</summary>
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

    /// <summary>
    /// 启动服务。返回 true 表示 HTTP 已开始监听；
    /// <paramref name="error"/> 在失败时为失败原因，在成功但 UDP 发现不可用时为警告文本。
    /// 本方法不抛异常。
    /// </summary>
    public bool Start(out string? error)
    {
        error = null;
        TcpListener? listener = null;

        lock (_sync)
        {
            if (_disposed)
            {
                error = "手机同步服务已释放，无法再次启动。";
                return false;
            }

            if (_running)
            {
                return true;
            }

            _lastError = null;
            _discoveryError = null;
            _boundHttpPort = _options.HttpPort;
            _boundDiscoveryPort = _options.DiscoveryPort;
            _localAddress = ResolveLocalAddress();

            if (EnsureCodeFreshLocked())
            {
                SaveSettingsLocked();
            }

            try
            {
                listener = new TcpListener(_options.BindAddress, _options.HttpPort);
                listener.Start();
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
            {
                _lastError = $"无法监听 TCP 端口 {_options.HttpPort}：{ex.Message}";
                TryStopListener(listener);
                error = _lastError;
                RaiseDiagnostic(_lastError);
                return false;
            }

            try
            {
                _listener = listener;
                _boundHttpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                _running = true;
                CancellationToken acceptToken = _cts.Token;
                _acceptTask = Task.Run(
                    () => AcceptLoopAsync(listener, acceptToken),
                    CancellationToken.None);
                StartDiscoveryLocked(_cts.Token);
                StartP2PServicesLocked(_cts.Token);

                // 同步目录尽量提前创建；失败不阻断服务，上传时会再次尝试并给出明确错误
                try
                {
                    Directory.CreateDirectory(_settings.SyncDirectory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                               or NotSupportedException or PathTooLongException)
                {
                    RaiseDiagnostic($"无法创建同步目录“{_settings.SyncDirectory}”：{ex.Message}");
                }
            }
            catch (Exception ex)
            {
                // 理论上仅 Listener.LocalEndpoint 等极端异常；回滚到停止状态
                _lastError = $"手机同步服务启动失败：{ex.Message}";
                _running = false;
                _listener = null;
                StopP2PServicesLocked(new List<Task>());
                TryStopListener(listener);
                // 先取消再释放，避免已启动的接受循环失去取消信号
                try
                {
                    _cts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 已释放
                }

                _cts?.Dispose();
                _cts = null;
                _acceptTask = null;
                error = _lastError;
                RaiseDiagnostic(_lastError);
                return false;
            }

            error = _discoveryError;
        }

        PublishSnapshot();
        return true;
    }

    /// <summary>停止监听并释放端口；已在大量客户端时最多等待 2 秒。不抛异常。</summary>
    public void Stop()
    {
        TcpListener? listener;
        UdpClient? udp;
        CancellationTokenSource? cts;
        var tasks = new List<Task>();

        lock (_sync)
        {
            if (!_running && _listener is null && _udp is null)
            {
                return;
            }

            _running = false;
            _lastError = null;
            _discoveryError = null;

            listener = _listener;
            _listener = null;
            udp = _udp;
            _udp = null;
            cts = _cts;
            _cts = null;

            if (_acceptTask is not null)
            {
                tasks.Add(_acceptTask);
                _acceptTask = null;
            }

            if (_discoveryTask is not null)
            {
                tasks.Add(_discoveryTask);
                _discoveryTask = null;
            }

            tasks.AddRange(_clients);
            _clients.Clear();

            StopP2PServicesLocked(tasks);
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        TryStopListener(listener);

        try
        {
            udp?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        StopPairingBeacon();

        if (tasks.Count > 0)
        {
            try
            {
                Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // 停止期间的取消/IO 异常属于预期
            }
        }

        cts?.Dispose();
        PublishSnapshot();
    }

    /// <summary>读取状态快照；如配对码已过期会先轮换并持久化。</summary>
    public PhoneSyncSnapshot GetSnapshot()
    {
        bool rotated;
        lock (_sync)
        {
            rotated = EnsureCodeFreshLocked();
            if (rotated)
            {
                SaveSettingsLocked();
            }
        }

        if (rotated)
        {
            PublishSnapshot();
        }

        lock (_sync)
        {
            return BuildSnapshotLocked();
        }
    }

    /// <summary>立即刷新配对码（旧码作废），返回新码。</summary>
    public string RefreshPairingCode()
    {
        lock (_sync)
        {
            _codes.Refresh();
            ApplyCodeToSettingsLocked();
            SaveSettingsLocked();
        }

        PublishSnapshot();
        return GetSnapshot().PairingCode;
    }

    /// <summary>修改同步目录：规范化、创建目录、持久化；失败时给出中文原因。</summary>
    public bool TrySetSyncDirectory(string? path, out string? error)
    {
        error = null;
        if (!AppPaths.TryNormalizeDirectory(path, out string? normalized, out string? normalizeError))
        {
            error = normalizeError;
            return false;
        }

        try
        {
            Directory.CreateDirectory(normalized!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            error = $"无法创建同步目录：{ex.Message}";
            return false;
        }

        bool changed;
        lock (_sync)
        {
            changed = !string.Equals(_settings.SyncDirectory, normalized, StringComparison.OrdinalIgnoreCase);
            if (changed)
            {
                _settings.SyncDirectory = normalized!;
                SaveSettingsLocked();
            }
        }

        if (changed)
        {
            PublishSnapshot();
        }

        return true;
    }

    /// <summary>取消某个设备的配对（token 立即失效）；返回是否确实移除。</summary>
    public bool RemoveDevice(string? token)
    {
        if (!PairingToken.IsWellFormed(token))
        {
            return false;
        }

        bool removed;
        lock (_sync)
        {
            removed = _settings.Devices.RemoveAll(device => PairingToken.FixedTimeEquals(device.Token, token)) > 0;
            if (removed)
            {
                SaveSettingsLocked();
            }
        }

        if (removed)
        {
            PublishSnapshot();
        }

        return removed;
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

    // ============================ HTTP 监听 ============================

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
                RaiseDiagnostic($"接受手机连接失败：{ex.Message}");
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

            Task task = Task.Run(
                () => HandleClientAsync(client, cancellationToken),
                CancellationToken.None);
            lock (_sync)
            {
                _clients.RemoveWhere(static existing => existing.IsCompleted);
                _clients.Add(task);
            }

            _ = task.ContinueWith(
                static (completed, state) =>
                {
                    var server = (PhoneSyncServer)state!;
                    lock (server._sync)
                    {
                        server._clients.Remove(completed);
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        NetworkStream? stream = null;
        try
        {
            client.NoDelay = true;
            stream = client.GetStream();

            HttpRequestHead? head;
            try
            {
                head = await HttpRequestParser.ReadHeadAsync(
                    stream, PhoneSyncProtocol.MaxHeaderBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpProtocolException ex)
            {
                await TryWriteJsonAsync(stream, ex.StatusCode, new { error = ex.ErrorCode }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (head is null)
            {
                return;
            }

            string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            await RouteAsync(stream, head, remoteIp, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (ObjectDisposedException)
        {
            // 正常停止
        }
        catch (IOException)
        {
            // 手机断开 / 网络错误，不视为服务异常
        }
        catch (SocketException)
        {
            // 同上
        }
        catch (HttpProtocolException ex)
        {
            if (stream is not null)
            {
                await TryWriteJsonAsync(stream, ex.StatusCode, new { error = ex.ErrorCode }, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"处理手机请求失败：{ex.Message}");
            if (stream is not null)
            {
                await TryWriteJsonAsync(stream, 500, new { error = "internal_error" }, cancellationToken)
                    .ConfigureAwait(false);
            }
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
    }

    private async Task RouteAsync(
        NetworkStream stream,
        HttpRequestHead head,
        string remoteIp,
        CancellationToken cancellationToken)
    {
        string path = NormalizePath(head.Path);
        switch (path)
        {
            case "/api/ping":
                if (!IsMethod(head, "GET"))
                {
                    await WriteMethodNotAllowedAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                string name;
                int p2pPort;
                lock (_sync)
                {
                    name = _settings.ServerName;
                    p2pPort = GetP2PPortForResponseLocked();
                }

                await WriteJsonAsync(
                    stream,
                    200,
                    new
                    {
                        service = PhoneSyncProtocol.ServiceName,
                        version = PhoneSyncProtocol.Version,
                        name,
                        p2pPort,
                    },
                    cancellationToken).ConfigureAwait(false);
                return;

            case "/api/pair":
                if (!IsMethod(head, "POST"))
                {
                    await WriteMethodNotAllowedAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandlePairAsync(stream, head, remoteIp, cancellationToken).ConfigureAwait(false);
                return;

            case "/api/upload":
                if (!IsMethod(head, "POST"))
                {
                    await WriteMethodNotAllowedAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleUploadAsync(stream, head, cancellationToken).ConfigureAwait(false);
                return;

            case "/api/status":
                if (!IsMethod(head, "GET"))
                {
                    await WriteMethodNotAllowedAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleStatusAsync(stream, head, cancellationToken).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(stream, 404, new { error = "not_found" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
        }
    }

    private async Task HandlePairAsync(
        NetworkStream stream,
        HttpRequestHead head,
        string remoteIp,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock();

        if (_limiter.IsBlocked(remoteIp, now))
        {
            await WriteJsonAsync(stream, 429, new { error = "too_many_attempts" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (head.ContentLength is not long contentLength || contentLength <= 0)
        {
            await WriteJsonAsync(stream, 400, new { error = "invalid_request" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (contentLength > PhoneSyncProtocol.MaxPairBodyBytes)
        {
            await WriteJsonAsync(stream, 413, new { error = "too_large" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        byte[] body;
        try
        {
            body = await ReadSmallBodyAsync(stream, head, contentLength, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpProtocolException ex)
        {
            await WriteJsonAsync(stream, ex.StatusCode, new { error = ex.ErrorCode }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        PairRequest? request = ParsePairRequest(body);
        if (request is null)
        {
            await WriteJsonAsync(stream, 400, new { error = "invalid_request" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrEmpty(request.ClientKey) &&
            !P2PKeyDerivation.IsValidKey(request.ClientKey))
        {
            await WriteJsonAsync(stream, 400, new { error = "invalid_client_key" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        bool useTicket = !string.IsNullOrWhiteSpace(request.BleTicket);
        if (useTicket)
        {
            if (!BlePairingTicketManager.IsWellFormed(request.BleTicket) ||
                !_bleTickets.TryConsume(request.BleTicket))
            {
                _limiter.RecordFailure(remoteIp, now);
                await WriteJsonAsync(stream, 401, new { error = "invalid_ticket" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }
        else if (!_codes.Validate(request.Code))
        {
            _limiter.RecordFailure(remoteIp, now);
            await WriteJsonAsync(stream, 401, new { error = "invalid_code" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        _limiter.Reset(remoteIp);

        string token = PairingToken.Create();
        string p2pKey = DerivePairingP2PKey(token, request.ClientKey);
        string serverName;
        int p2pPort;
        string relayHost;
        int relayPort;
        string relayRoom;
        string[] p2pHosts;
        lock (_sync)
        {
            serverName = _settings.ServerName;
            AddOrUpdateDeviceLocked(request.Device, request.DeviceId, token, now, p2pKey);
            _settings.LastConnection = now;
            if (useTicket)
            {
                // 配对成功后票据立即作废，并生成下一张票据供 BLE 继续广播。
                _bleTickets.EnsureFresh();
            }

            ApplyCodeToSettingsLocked();
            SaveSettingsLocked();
            p2pPort = GetP2PPortForResponseLocked();
            p2pHosts = GetP2PHostsForResponseLocked();
            (relayHost, relayPort, relayRoom) = GetRelayInfoLocked();
            SyncPairingBeaconLocked();
        }

        // 新设备有了 deviceId，需要重新订阅 MQTT 主题；异步重建，不阻塞配对响应。
        RestartUdpTransportLocked();
        PublishSnapshot();

        await WriteJsonAsync(
            stream,
            200,
            new
            {
                token,
                serverName,
                p2pKey,
                p2pPort,
                p2pHosts,
                relay = new { host = relayHost, port = relayPort, room = relayRoom },
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleUploadAsync(
        NetworkStream stream,
        HttpRequestHead head,
        CancellationToken cancellationToken)
    {
        if (!Authenticate(head.GetHeader("X-Luma-Token"), _clock()))
        {
            await WriteJsonAsync(stream, 401, new { error = "invalid_token" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!UploadFileName.TryNormalize(head.GetHeader("X-Luma-Filename"), out string fileName))
        {
            await WriteJsonAsync(stream, 400, new { error = "invalid_filename" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (head.ContentLength is not long contentLength)
        {
            await WriteJsonAsync(stream, 400, new { error = "missing_content_length" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (contentLength > PhoneSyncProtocol.MaxUploadBytes)
        {
            await WriteJsonAsync(stream, 413, new { error = "too_large" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        string folder;
        lock (_sync)
        {
            folder = _settings.SyncDirectory;
        }

        // 可选相对目录：SLAM 数据集保持 <base>/cam0、<base>/imu0 结构。
        // 所有分段都经过清理，并用 GetFullPath 二次校验必须仍在同步目录内。
        string targetFolder = folder;
        string? relativeHeader = head.GetHeader("X-Luma-Relative-Path");
        if (!string.IsNullOrWhiteSpace(relativeHeader))
        {
            if (!UploadFileName.TryNormalizeRelativeDirectory(relativeHeader, out string[] segments))
            {
                await WriteJsonAsync(stream, 400, new { error = "invalid_path" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            string combined = folder;
            foreach (string segment in segments)
            {
                combined = Path.Combine(combined, segment);
            }
            string rootFull = Path.GetFullPath(folder);
            string targetFull = Path.GetFullPath(combined);
            string rootPrefix = rootFull.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(stream, 400, new { error = "invalid_path" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            targetFolder = targetFull;
        }

        string savedName = string.Empty;
        string fullPath = string.Empty;
        long copied = 0;
        DateTimeOffset now = _clock();

        try
        {
            Directory.CreateDirectory(targetFolder);
            using (FileStream file = UniqueFileWriter.CreateNew(targetFolder, fileName, out savedName, out fullPath))
            {
                copied = await CopyExactAsync(
                    stream, head.BodyPrefix, file, contentLength, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(fullPath);
            throw;
        }
        catch (HttpProtocolException ex)
        {
            TryDeleteFile(fullPath);
            await WriteJsonAsync(stream, ex.StatusCode, new { error = ex.ErrorCode }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            TryDeleteFile(fullPath);
            RaiseDiagnostic($"保存手机上传文件失败：{ex.Message}");
            await WriteJsonAsync(stream, 500, new { error = "save_failed" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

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
            UploadCompleted?.Invoke(new PhoneSyncUploadReceipt(savedName, copied, targetFolder, now));
        }
        catch (Exception ex)
        {
            RaiseDiagnostic($"上传完成回调失败：{ex.Message}");
        }

        await WriteJsonAsync(stream, 200, new { saved = savedName, bytes = copied }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task HandleStatusAsync(
        NetworkStream stream,
        HttpRequestHead head,
        CancellationToken cancellationToken)
    {
        if (!Authenticate(head.GetHeader("X-Luma-Token"), _clock()))
        {
            await WriteJsonAsync(stream, 401, new { error = "invalid_token" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        int received;
        string folder;
        int p2pPort;
        lock (_sync)
        {
            received = _settings.Received;
            folder = _settings.SyncDirectory;
            p2pPort = GetP2PPortForResponseLocked();
        }

        await WriteJsonAsync(
            stream,
            200,
            new
            {
                paired = true,
                received,
                folder,
                p2pPort,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>校验 token 并刷新设备最近连接时间；token 不在已配对列表中返回 false。</summary>
    private bool Authenticate(string? token, DateTimeOffset now)
    {
        if (!PairingToken.IsWellFormed(token))
        {
            return false;
        }

        bool matched = false;
        lock (_sync)
        {
            PairedDeviceRecord? device = _settings.Devices.FirstOrDefault(
                candidate => PairingToken.FixedTimeEquals(candidate.Token, token));
            if (device is not null)
            {
                device.LastSeen = now;
                _settings.LastConnection = now;
                SaveSettingsLocked();
                matched = true;
            }
        }

        if (matched)
        {
            PublishSnapshot();
        }

        return matched;
    }

    // ============================ UDP 发现 ============================

    private void StartDiscoveryLocked(CancellationToken cancellationToken)
    {
        if (!_options.EnableDiscovery)
        {
            return;
        }

        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.ExclusiveAddressUse = false;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(_options.DiscoveryBindAddress, _options.DiscoveryPort));
            _boundDiscoveryPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            _udp = udp;

            // 必须捕获一个不会被重新赋值的局部变量：lambda 捕获的是变量而不是当时的值，
            // 下面把 udp 置 null 后任务若尚未启动会拿到 null。
            UdpClient ownedUdp = udp;
            _discoveryTask = Task.Run(
                () => DiscoveryLoopAsync(ownedUdp, cancellationToken),
                CancellationToken.None);
            udp = null; // 所有权已移交
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or ObjectDisposedException
                                       or InvalidOperationException)
        {
            _discoveryError = $"UDP 发现端口 {_options.DiscoveryPort} 不可用：{ex.Message}";
            RaiseDiagnostic(_discoveryError);
        }
        finally
        {
            udp?.Dispose();
        }
    }

    private async Task DiscoveryLoopAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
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
                RaiseDiagnostic($"接收发现广播失败：{ex.Message}");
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

            try
            {
                string text = Encoding.UTF8.GetString(result.Buffer).Trim().TrimEnd('\0');
                if (!string.Equals(text, PhoneSyncProtocol.DiscoveryRequest, StringComparison.Ordinal))
                {
                    continue;
                }

                string name;
                string ip;
                int port;
                int p2pPort;
                lock (_sync)
                {
                    name = _settings.ServerName;
                    ip = _localAddress.ToString();
                    port = _boundHttpPort;
                    p2pPort = GetP2PPortForResponseLocked();
                }

                byte[] reply = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        service = PhoneSyncProtocol.ServiceName,
                        version = PhoneSyncProtocol.Version,
                        name,
                        ip,
                        port,
                        p2pPort,
                    },
                    ResponseJsonOptions);

                await udp.SendAsync(reply.AsMemory(), result.RemoteEndPoint, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // 单个回复失败不影响发现循环
            }
            catch (Exception ex)
            {
                RaiseDiagnostic($"回复发现广播失败：{ex.Message}");
            }
        }
    }

    // ============================ 内部工具 ============================

    private bool EnsureCodeFreshLocked()
    {
        _codes.EnsureFresh();
        (string code, DateTimeOffset issuedAt) = _codes.ExportState();
        if (string.Equals(_settings.PairingCode, code, StringComparison.Ordinal) &&
            _settings.PairingCodeIssuedAt == issuedAt)
        {
            return false;
        }

        _settings.PairingCode = code;
        _settings.PairingCodeIssuedAt = issuedAt;
        return true;
    }

    private void ApplyCodeToSettingsLocked()
    {
        (string code, DateTimeOffset issuedAt) = _codes.ExportState();
        _settings.PairingCode = code;
        _settings.PairingCodeIssuedAt = issuedAt;
    }

    private void AddOrUpdateDeviceLocked(
        string deviceName,
        string? deviceId,
        string token,
        DateTimeOffset now,
        string p2pKey)
    {
        string name = string.IsNullOrWhiteSpace(deviceName) ? "未知设备" : deviceName.Trim();
        if (name.Length > 80)
        {
            name = name[..80];
        }

        // 优先按安装级 deviceId 识别，避免两台同名手机互相覆盖 token/p2pKey。
        // 旧记录没有 DeviceId 时，只允许同名旧记录升级一次；新记录不再按名称合并。
        PairedDeviceRecord? existing = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            existing = _settings.Devices.FirstOrDefault(
                device => string.Equals(device.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            existing ??= _settings.Devices.FirstOrDefault(device =>
                string.IsNullOrEmpty(device.DeviceId) &&
                string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            // 旧客户端未提供 deviceId：保持按名称更新的兼容行为。
            existing = _settings.Devices.FirstOrDefault(
                device => string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        if (existing is not null)
        {
            // 同一设备重新配对：旧 token 立即失效，p2pKey 每次重新生成。
            existing.Token = token;
            existing.PairedAt = now;
            existing.LastSeen = now;
            existing.P2PKey = p2pKey;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                existing.DeviceId = deviceId;
                existing.Name = name;
            }
            return;
        }

        _settings.Devices.Add(new PairedDeviceRecord
        {
            Token = token,
            DeviceId = deviceId ?? string.Empty,
            Name = name,
            PairedAt = now,
            LastSeen = now,
            P2PKey = p2pKey,
        });

        if (_settings.Devices.Count > PhoneSyncProtocol.MaxPairedDevices)
        {
            // 移除最久未连接的设备
            PairedDeviceRecord oldest = _settings.Devices
                .OrderBy(device => device.LastSeen ?? device.PairedAt)
                .First();
            _settings.Devices.Remove(oldest);
        }
    }

    private void SaveSettingsLocked()
    {
        if (!_store.Save(_settings))
        {
            RaiseDiagnostic(_store.LastError ?? "保存手机同步设置失败。");
        }
    }

    private PhoneSyncSnapshot BuildSnapshotLocked()
    {
        var devices = new List<PhoneSyncDeviceInfo>(_settings.Devices.Count);
        foreach (PairedDeviceRecord device in _settings.Devices)
        {
            devices.Add(new PhoneSyncDeviceInfo(device.Token, device.Name, device.PairedAt, device.LastSeen));
        }

        devices.Sort(static (left, right) =>
        {
            DateTimeOffset leftTime = left.LastSeen ?? left.PairedAt;
            DateTimeOffset rightTime = right.LastSeen ?? right.PairedAt;
            return rightTime.CompareTo(leftTime);
        });

        return new PhoneSyncSnapshot(
            _running,
            _settings.ServerName,
            _localAddress.ToString(),
            _boundHttpPort > 0 ? _boundHttpPort : _options.HttpPort,
            _boundDiscoveryPort > 0 ? _boundDiscoveryPort : _options.DiscoveryPort,
            _codes.CurrentCode,
            _codes.ExpiresAt,
            _settings.Received,
            _settings.SyncDirectory,
            _settings.LastConnection,
            devices,
            _lastError,
            _discoveryError,
            BuildP2PInfoLocked());
    }

    private void PublishSnapshot()
    {
        PhoneSyncSnapshot snapshot;
        lock (_sync)
        {
            snapshot = BuildSnapshotLocked();
        }

        Action<PhoneSyncSnapshot>? handler = SnapshotChanged;
        if (handler is null)
        {
            return;
        }

        foreach (Action<PhoneSyncSnapshot> subscriber in handler.GetInvocationList()
                     .Cast<Action<PhoneSyncSnapshot>>())
        {
            try
            {
                subscriber(snapshot);
            }
            catch (Exception ex)
            {
                RaiseDiagnostic($"状态订阅者异常：{ex.Message}");
            }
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
                // 诊断日志本身绝不能再引发异常
            }
        }
    }

    private IPAddress ResolveLocalAddress()
    {
        if (_options.BindAddress is not null &&
            !_options.BindAddress.Equals(IPAddress.Any) &&
            !_options.BindAddress.Equals(IPAddress.IPv6Any))
        {
            return _options.BindAddress;
        }

        return LanAddress.GetLocalIPv4();
    }

    private static string NormalizePath(string path)
    {
        if (path.Length > 1)
        {
            return path.TrimEnd('/');
        }

        return path;
    }

    private static bool IsMethod(HttpRequestHead head, string expected)
    {
        return string.Equals(head.Method, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static PairRequest? ParsePairRequest(byte[] body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? code = null;
            if (document.RootElement.TryGetProperty("code", out JsonElement codeElement) &&
                codeElement.ValueKind == JsonValueKind.String)
            {
                string value = (codeElement.GetString() ?? string.Empty).Trim();
                code = value.Length == 0 ? null : value;
            }

            string device = string.Empty;
            if (document.RootElement.TryGetProperty("device", out JsonElement deviceElement) &&
                deviceElement.ValueKind == JsonValueKind.String)
            {
                device = (deviceElement.GetString() ?? string.Empty).Trim();
            }

            string? clientKey = null;
            if (document.RootElement.TryGetProperty("clientKey", out JsonElement clientElement) &&
                clientElement.ValueKind == JsonValueKind.String)
            {
                string value = (clientElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                clientKey = value.Length == 0 ? null : value;
            }

            string? bleTicket = null;
            if (document.RootElement.TryGetProperty("bleTicket", out JsonElement ticketElement) &&
                ticketElement.ValueKind == JsonValueKind.String)
            {
                string value = (ticketElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                bleTicket = value.Length == 0 ? null : value;
            }

            string? deviceId = null;
            if (document.RootElement.TryGetProperty("deviceId", out JsonElement deviceIdElement) &&
                deviceIdElement.ValueKind == JsonValueKind.String)
            {
                string value = (deviceIdElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                if (P2PKeyDerivation.IsHex(value, P2PProtocol.DeviceIdHexLength))
                {
                    deviceId = value;
                }
            }

            if (code is null && bleTicket is null)
            {
                return null;
            }

            return new PairRequest(code, device, clientKey, bleTicket, deviceId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadSmallBodyAsync(
        Stream stream,
        HttpRequestHead head,
        long length,
        CancellationToken cancellationToken)
    {
        if (length > PhoneSyncProtocol.MaxPairBodyBytes)
        {
            throw new HttpProtocolException(413, "too_large", "请求体超过上限。");
        }

        var buffer = new byte[(int)length];
        int offset = 0;

        // 请求头读取时可能已把请求体开头一起读入，必须先消费这部分前缀
        if (head.BodyPrefix.Length > 0 && buffer.Length > 0)
        {
            int prefixed = Math.Min(head.BodyPrefix.Length, buffer.Length);
            head.BodyPrefix[..prefixed].CopyTo(buffer);
            offset = prefixed;
        }

        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpProtocolException(400, "incomplete_request", "请求体提前结束。");
            }

            offset += read;
        }

        return buffer;
    }

    /// <summary>
    /// 严格按 Content-Length 读取请求体并写入目标文件；提前结束视为错误。
    /// <paramref name="bodyPrefix"/> 是解析请求头时已读到的请求体字节，必须优先写入。
    /// </summary>
    private static async Task<long> CopyExactAsync(
        Stream source,
        ReadOnlyMemory<byte> bodyPrefix,
        Stream destination,
        long length,
        CancellationToken cancellationToken)
    {
        long remaining = length;

        if (bodyPrefix.Length > 0 && remaining > 0)
        {
            int prefixed = (int)Math.Min(bodyPrefix.Length, remaining);
            await destination.WriteAsync(bodyPrefix[..prefixed], cancellationToken).ConfigureAwait(false);
            remaining -= prefixed;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (remaining > 0)
            {
                int chunk = (int)Math.Min(buffer.Length, remaining);
                int read = await source.ReadAsync(buffer.AsMemory(0, chunk), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw new HttpProtocolException(400, "incomplete_upload", "上传数据提前结束。");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                remaining -= read;
            }

            return length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteMethodNotAllowedAsync(Stream stream, CancellationToken cancellationToken)
    {
        await WriteJsonAsync(stream, 405, new { error = "method_not_allowed" }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        Stream stream,
        int statusCode,
        object payload,
        CancellationToken cancellationToken)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, ResponseJsonOptions);
        string reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            429 => "Too Many Requests",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            _ => "Error",
        };

        string headers =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.UTF8.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TryWriteJsonAsync(
        Stream stream,
        int statusCode,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await WriteJsonAsync(stream, statusCode, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException)
        {
            // 错误响应写入失败（客户端已断开）不影响服务
        }
    }

    private static void TryStopListener(TcpListener? listener)
    {
        try
        {
            listener?.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // 已停止
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删除半截文件失败不影响错误响应
        }
    }
}
