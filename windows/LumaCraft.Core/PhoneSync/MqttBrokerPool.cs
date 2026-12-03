using System.Security.Cryptography;

namespace LumaCraft.Core.PhoneSync;

/// <summary>公共 MQTT 接入点；TLS 端口优先，失败再退回明文 1883。</summary>
public readonly record struct MqttEndpoint(string Host, int Port, bool UseTls)
{
    public override string ToString() =>
        $"{(UseTls ? "mqtts" : "mqtt")}://{Host}:{Port}";
}

public static class MqttEndpoints
{
    /// <summary>
    /// 只保留国内可达性较好的四个接入点：
    /// TLS 组并行尝试，全部失败后再并行尝试明文组。
    /// </summary>
    public static readonly MqttEndpoint[] Default =
    [
        new("broker-cn.emqx.io", 8883, true),
        new("broker.emqx.io", 8883, true),
        new("broker-cn.emqx.io", 1883, false),
        new("broker.codenow.cn", 1883, false),
    ];
}

/// <summary>
/// 电脑侧多 broker 连接池：同时连接所有可达 broker，发布时向所有连接发送，
/// 订阅时所有连接都注册回调。手机只要连上其中任意一个，两端就能会合。
/// 桌面端多开几条 MQTT 连接的成本可以忽略。
/// </summary>
public sealed class MqttBrokerPool : IMqttTunnelPublisher, IAsyncDisposable
{
    private sealed record Entry(MqttEndpoint Endpoint, Mqtt311Client Client);

    private readonly List<Entry> _entries = [];
    private readonly object _lock = new();
    private readonly string _clientPrefix;
    private readonly string[] _topics;
    private readonly Action<string, byte[], MqttEndpoint> _onPublish;
    private readonly Action<string> _diagnostic;
    private readonly Action? _onConnected;
    private readonly CancellationTokenSource _cts = new();
    private Task? _runTask;
    private int _roundRobin;
    private int _disposed;

    public MqttBrokerPool(
        string clientPrefix,
        string[] topics,
        Action<string, byte[], MqttEndpoint> onPublish,
        Action<string> diagnostic,
        Action? onConnected = null)
    {
        _clientPrefix = clientPrefix;
        _topics = topics;
        _onPublish = onPublish;
        _diagnostic = diagnostic;
        _onConnected = onConnected;
    }

    public bool Connected => Snapshot().Any(static entry => entry.Client.Connected);

    /// <summary>任意一条连接健康且最近 90 秒收到过报文。</summary>
    public bool Ready
    {
        get
        {
            long now = Environment.TickCount64;
            return Snapshot().Any(entry => entry.Client.Connected &&
                now - entry.Client.LastReceivedMs < 90_000);
        }
    }

    public void Start(CancellationToken cancellationToken)
    {
        if (_runTask is not null || _topics.Length == 0)
        {
            return;
        }

        _runTask = Task.Run(() => RunAsync(cancellationToken));
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _cts.Token);
        await ConnectAllAsync(linked.Token).ConfigureAwait(false);
        while (!linked.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await ConnectAllAsync(linked.Token).ConfigureAwait(false);
        }
    }

    private async Task ConnectAllAsync(CancellationToken cancellationToken)
    {
        RemoveDead();
        Task[] tasks = MqttEndpoints.Default
            .Select(endpoint => TryConnectAsync(endpoint, cancellationToken))
            .ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task TryConnectAsync(MqttEndpoint endpoint, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_entries.Any(entry => entry.Endpoint == endpoint))
            {
                return;
            }
        }

        var client = new Mqtt311Client();
        try
        {
            string clientId = $"{_clientPrefix}-{RandomNumberGenerator.GetHexString(4).ToLowerInvariant()}";
            await client.ConnectAsync(
                endpoint.Host,
                endpoint.Port,
                clientId,
                endpoint.UseTls,
                TimeSpan.FromSeconds(6),
                cancellationToken).ConfigureAwait(false);
            await client.SubscribeAsync(_topics, TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
            // 把来源 broker 一起交给上层：ACK/结果优先从帧到达的那条连接回发，
            // 该 broker 掉线后下一帧会从其它 broker 到达，回复目标随之切换。
            client.StartReadLoop((topic, payload) => _onPublish(topic, payload, endpoint));

            bool duplicate = false;
            lock (_lock)
            {
                if (_disposed != 0 ||
                    _entries.Any(entry => entry.Endpoint == endpoint))
                {
                    duplicate = true;
                }
                else
                {
                    _entries.Add(new Entry(endpoint, client));
                }
            }

            if (duplicate)
            {
                await client.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _diagnostic($"MQTT 已连接 {endpoint}");
            try
            {
                _onConnected?.Invoke();
            }
            catch (Exception)
            {
                // 回调失败不影响连接。
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            _diagnostic($"MQTT 连接 {endpoint} 失败：{ex.Message}");
        }
    }

    public Task PublishAsync(
        string topic,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        // 并行发布：单条慢/死连接不能拖住其它 broker，否则 ACK/OPEN_ACK 会被它卡住。
        Entry[] entries = Snapshot();
        Task<bool>[] tasks = entries
            .Select(entry => PublishOneAsync(entry, topic, payload, cancellationToken))
            .ToArray();
        return Task.WhenAll(tasks);
    }

    /// <summary>
    /// 智能选路：优先从帧到达的 broker 回发，失败或该 broker 已掉线时自动改走
    /// 下一条健康连接（轮询起点随机错开），避免所有下行都卡在一条死连接上。
    /// 任意一条连接可用即可完成发送；全部不可用时静默返回，由重传定时器稍后再试。
    /// </summary>
    public async Task PublishBestAsync(
        string? preferredHost,
        int preferredPort,
        string topic,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        Entry[] entries = Snapshot()
            .Where(static entry => entry.Client.Connected)
            .ToArray();
        if (entries.Length == 0)
        {
            return;
        }

        Entry? preferred = null;
        if (!string.IsNullOrWhiteSpace(preferredHost) && preferredPort > 0)
        {
            preferred = entries.FirstOrDefault(entry =>
                entry.Endpoint.Port == preferredPort &&
                string.Equals(entry.Endpoint.Host, preferredHost,
                    StringComparison.OrdinalIgnoreCase));
            if (preferred is not null &&
                await PublishOneAsync(preferred, topic, payload, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }
        }

        int start = (int)((uint)Interlocked.Increment(ref _roundRobin) % (uint)entries.Length);
        for (int index = 0; index < entries.Length; index++)
        {
            Entry candidate = entries[(start + index) % entries.Length];
            if (ReferenceEquals(candidate, preferred) || !candidate.Client.Connected)
            {
                continue;
            }

            if (await PublishOneAsync(candidate, topic, payload, cancellationToken)
                .ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>
    /// 数据帧分散发布：在全部健康连接间轮询，单帧只走一条 broker，接收端按 seq 重组。
    /// 用于电脑→手机的大文件结果回传，避免所有下行都压在一条连接上。
    /// </summary>
    public async Task PublishSpreadAsync(
        string topic,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        Entry[] entries = Snapshot()
            .Where(static entry => entry.Client.Connected)
            .ToArray();
        if (entries.Length == 0)
        {
            return;
        }

        int start = (int)((uint)Interlocked.Increment(ref _roundRobin) % (uint)entries.Length);
        for (int index = 0; index < entries.Length; index++)
        {
            Entry candidate = entries[(start + index) % entries.Length];
            if (!candidate.Client.Connected)
            {
                continue;
            }

            if (await PublishOneAsync(candidate, topic, payload, cancellationToken)
                .ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>兼容旧调用：优先指定 broker，失败自动切换健康连接。</summary>
    public Task PublishToAsync(
        string? host,
        int port,
        string topic,
        byte[] payload,
        CancellationToken cancellationToken) =>
        PublishBestAsync(host, port, topic, payload, cancellationToken);

    private async Task<bool> PublishOneAsync(
        Entry entry,
        string topic,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await entry.Client.PublishAsync(topic, payload, timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _diagnostic($"[{entry.Endpoint}] 发布失败：{ex.Message}");
            Remove(entry);
            return false;
        }
    }

    private void RemoveDead()
    {
        foreach (Entry entry in Snapshot())
        {
            if (!entry.Client.Connected)
            {
                Remove(entry);
            }
        }
    }

    private void Remove(Entry entry)
    {
        bool removed;
        lock (_lock)
        {
            removed = _entries.Remove(entry);
        }

        if (removed)
        {
            _ = entry.Client.DisposeAsync();
        }
    }

    private Entry[] Snapshot()
    {
        lock (_lock)
        {
            return [.. _entries];
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        Entry[] entries = Snapshot();
        lock (_lock)
        {
            _entries.Clear();
        }

        foreach (Entry entry in entries)
        {
            await entry.Client.DisposeAsync().ConfigureAwait(false);
        }

        if (_runTask is not null)
        {
            try
            {
                await _runTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 停止。
            }
        }

        _cts.Dispose();
    }
}

/// <summary>发起方：TLS 组并行竞速，全部失败再明文组并行竞速，首个 SUBACK 胜出。</summary>
public static class MqttBrokerRacer
{
    public static async Task<(Mqtt311Client Client, MqttEndpoint Endpoint)> ConnectAsync(
        string clientPrefix,
        string[] topics,
        CancellationToken cancellationToken)
    {
        MqttEndpoint[] tls = MqttEndpoints.Default
            .Where(static endpoint => endpoint.UseTls)
            .ToArray();
        MqttEndpoint[] plain = MqttEndpoints.Default
            .Where(static endpoint => !endpoint.UseTls)
            .ToArray();

        (Mqtt311Client, MqttEndpoint)? winner =
            await RaceAsync(clientPrefix, topics, tls, cancellationToken).ConfigureAwait(false);
        winner ??= await RaceAsync(clientPrefix, topics, plain, cancellationToken)
            .ConfigureAwait(false);
        return winner ?? throw new P2PProtocolException(
            "mqtt_unavailable",
            "公共 MQTT broker 均不可用（TLS 8883 与明文 1883 均失败）。");
    }

    private static async Task<(Mqtt311Client, MqttEndpoint)?> RaceAsync(
        string clientPrefix,
        string[] topics,
        MqttEndpoint[] endpoints,
        CancellationToken cancellationToken)
    {
        if (endpoints.Length == 0)
        {
            return null;
        }

        using var stage = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<(Mqtt311Client, MqttEndpoint)?>>(endpoints.Length);
        foreach (MqttEndpoint endpoint in endpoints)
        {
            pending.Add(TryAsync(clientPrefix, topics, endpoint, stage.Token));
        }

        try
        {
            while (pending.Count > 0)
            {
                Task<(Mqtt311Client, MqttEndpoint)?> done = await Task.WhenAny(pending)
                    .ConfigureAwait(false);
                pending.Remove(done);
                (Mqtt311Client, MqttEndpoint)? result = await done.ConfigureAwait(false);
                if (result is not null)
                {
                    stage.Cancel();
                    return result;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 调用方取消：返回 null，由上层决定。
        }

        return null;
    }

    private static async Task<(Mqtt311Client, MqttEndpoint)?> TryAsync(
        string clientPrefix,
        string[] topics,
        MqttEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        var client = new Mqtt311Client();
        try
        {
            string clientId = $"{clientPrefix}-{RandomNumberGenerator.GetHexString(4).ToLowerInvariant()}";
            await client.ConnectAsync(
                endpoint.Host,
                endpoint.Port,
                clientId,
                endpoint.UseTls,
                TimeSpan.FromSeconds(4),
                cancellationToken).ConfigureAwait(false);
            await client.SubscribeAsync(topics, TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
            return (client, endpoint);
        }
        catch (Exception)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}
