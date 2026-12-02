using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using LumaCraft.Core.PhoneSync;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// “手机同步”窗口 ViewModel：包装 Core 的 PhoneSyncServer，把后台线程事件
/// 调度到 UI 线程并映射为可绑定属性；服务本身与窗口生命周期解耦——关闭窗口不会停止服务。
/// </summary>
public sealed class PhoneSyncViewModel : ObservableObject
{
    private readonly PhoneSyncServer _server;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _countdownTimer;

    private PhoneSyncSnapshot _snapshot;
    private string _countdownText = "服务已停止";
    private string _lastUploadText = "尚无文件接收";
    private bool _relayEnabled;
    private string _relayHost = string.Empty;
    private string _relayPortText = P2PProtocol.DefaultRelayPort.ToString(CultureInfo.InvariantCulture);
    private string _relayRoom = string.Empty;
    private bool _relayDirty;
    private string _workflowCountText = "正在读取工作流…";

    public PhoneSyncViewModel(PhoneSyncServer server)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _dispatcher = Dispatcher.CurrentDispatcher;

        Banner = new BannerViewModel();
        Devices = new ObservableCollection<PhoneSyncDeviceItem>();
        _snapshot = _server.GetSnapshot();

        StartCommand = new RelayCommand(StartService, () => !IsRunning);
        StopCommand = new RelayCommand(StopService, () => IsRunning);
        RefreshCodeCommand = new RelayCommand(RefreshPairingCode);
        OpenFolderCommand = new RelayCommand(OpenSyncFolder);
        CopyAddressCommand = new RelayCommand(CopyAddress);
        CopyBleTicketCommand = new RelayCommand(CopyBleTicket);
        SaveRelayCommand = new RelayCommand(SaveRelaySettings);

        _countdownTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _countdownTimer.Tick += OnCountdownTick;

        _server.SnapshotChanged += OnServerSnapshotChanged;
        _server.UploadCompleted += OnUploadCompleted;

        ApplySnapshot(_snapshot);
    }

    public BannerViewModel Banner { get; }

    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand RefreshCodeCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CopyAddressCommand { get; }
    public RelayCommand CopyBleTicketCommand { get; }
    public RelayCommand SaveRelayCommand { get; }

    public ObservableCollection<PhoneSyncDeviceItem> Devices { get; }

    public bool IsRunning => _snapshot.IsRunning;

    public string StateText => IsRunning ? "服务运行中" : "服务已停止";

    /// <summary>状态说明：运行中提示发现/HTTP；停止时优先显示上次启动失败原因。</summary>
    public string StateDetail
    {
        get
        {
            if (!IsRunning)
            {
                return string.IsNullOrWhiteSpace(_snapshot.Error)
                    ? "启动服务后，手机可在同一 Wi-Fi 下发现本机。"
                    : _snapshot.Error!;
            }

            return string.IsNullOrWhiteSpace(_snapshot.DiscoveryError)
                ? "局域网发现与 HTTP 上传均已就绪。"
                : _snapshot.DiscoveryError!;
        }
    }

    public string AddressText => $"http://{_snapshot.LocalAddress}:{_snapshot.HttpPort}";

    public string PortText => _snapshot.HttpPort.ToString(CultureInfo.InvariantCulture);

    public string ServerName => _snapshot.ServerName;

    /// <summary>原始 6 位配对码（不可用时显示占位符）。</summary>
    public string PairingCode => string.IsNullOrEmpty(_snapshot.PairingCode) ? "------" : _snapshot.PairingCode;

    /// <summary>展示用配对码：中间加空格便于阅读，例如 “123 456”。</summary>
    public string PairingCodeDisplay =>
        PairingCode.Length == 6 ? $"{PairingCode[..3]} {PairingCode[3..]}" : PairingCode;

    public string CountdownText
    {
        get => _countdownText;
        private set => SetProperty(ref _countdownText, value);
    }

    public string ReceivedText => _snapshot.Received.ToString(CultureInfo.InvariantCulture);

    public string SyncDirectory => _snapshot.SyncDirectory;

    public string LastConnectionText => _snapshot.LastConnection is { } time
        ? $"最近连接：{time.LocalDateTime:yyyy-MM-dd HH:mm}"
        : "尚无连接记录";

    public string DiscoveryText => string.IsNullOrWhiteSpace(_snapshot.DiscoveryError)
        ? "UDP 47822 发现已开启"
        : _snapshot.DiscoveryError!;

    // ============================ P2P / BLE / 中继 ============================

    public bool P2PListening => _snapshot.P2P.Listening;

    public string P2PStateText
    {
        get
        {
            if (!IsRunning)
            {
                return "P2P 通道未启动";
            }

            return P2PListening
                ? $"P2P 端口 {_snapshot.P2P.Port} 监听中"
                : "P2P 通道不可用";
        }
    }

    public string P2PPortText => _snapshot.P2P.Port.ToString(CultureInfo.InvariantCulture);

    public string P2PDetailText
    {
        get
        {
            if (!IsRunning)
            {
                return "启动服务后，手机可在同一局域网通过 P2P 直连；跨网络需配置中继。";
            }

            if (!string.IsNullOrWhiteSpace(_snapshot.P2P.Error))
            {
                return _snapshot.P2P.Error!;
            }

            return P2PListening
                ? "端到端加密直连 · 支持断点续传"
                : "手机仍可通过 HTTP 47821 上传；P2P 需要端口 47823 可用。";
        }
    }

    public bool HasBleTicket =>
        _snapshot.P2P.BleTicket.Length == P2PProtocol.TicketHexLength;

    /// <summary>票据按 4 位分组展示，完整值可通过“复制”按钮获取。</summary>
    public string BleTicketDisplay
    {
        get
        {
            string ticket = _snapshot.P2P.BleTicket;
            return ticket.Length == P2PProtocol.TicketHexLength
                ? $"{ticket[..4]} {ticket[4..8]} {ticket[8..12]} {ticket[12..]}"
                : "------ ---- ---- ----";
        }
    }

    public string BleStatusText => _snapshot.P2P.BleStatus;

    public string BleHintText => string.IsNullOrWhiteSpace(_snapshot.P2P.BleError)
        ? "手机蓝牙扫描到本机后免输入配对码；不可用时仍使用 6 位配对码。"
        : _snapshot.P2P.BleError!;

    public bool RelayEnabled
    {
        get => _relayEnabled;
        set
        {
            if (SetProperty(ref _relayEnabled, value))
            {
                _relayDirty = true;
                if (value && string.IsNullOrWhiteSpace(_relayRoom))
                {
                    // 启用中继时自动生成房间号，用户无需手输或再点保存。
                    _relayRoom = GenerateRelayRoom();
                    OnPropertyChanged(nameof(RelayRoom));
                }
                OnPropertyChanged(nameof(RelayStatusText));

                // 地址/端口已有效时直接保存并连接中继；地址为空则等用户填写后再保存。
                if (value && !string.IsNullOrWhiteSpace(_relayHost) && IsValidRelayPort(_relayPortText))
                {
                    ApplyRelaySettings(showBanner: false);
                }
                else if (!value)
                {
                    ApplyRelaySettings(showBanner: false);
                }
            }
        }
    }

    private static string GenerateRelayRoom()
    {
        // 4 字节随机数 → 8 位十六进制，与 P2PProtocol.RelayRoomHexLength 一致。
        return Convert.ToHexString(
            RandomNumberGenerator.GetBytes(P2PProtocol.RelayRoomHexLength / 2)).ToLowerInvariant();
    }

    private static bool IsValidRelayPort(string? text)
    {
        return int.TryParse(
                   (text ?? string.Empty).Trim(),
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out int port) &&
               port is >= 1 and <= 65535;
    }

    public string RelayHost
    {
        get => _relayHost;
        set
        {
            if (SetProperty(ref _relayHost, value))
            {
                _relayDirty = true;
            }
        }
    }

    public string RelayPortText
    {
        get => _relayPortText;
        set
        {
            if (SetProperty(ref _relayPortText, value))
            {
                _relayDirty = true;
            }
        }
    }

    public string RelayRoom
    {
        get => _relayRoom;
        set
        {
            if (SetProperty(ref _relayRoom, value))
            {
                _relayDirty = true;
                OnPropertyChanged(nameof(RelayStatusText));
            }
        }
    }

    public string RelayStatusText
    {
        get
        {
            PhoneSyncP2PInfo p2p = _snapshot.P2P;
            if (!p2p.RelayEnabled)
            {
                return "未启用远程中继；手机与电脑需在同一局域网。";
            }

            if (!IsRunning)
            {
                return "服务未启动；启动后电脑会主动连接中继。";
            }

            if (!string.IsNullOrWhiteSpace(p2p.RelayError) && !p2p.RelayActive)
            {
                return p2p.RelayError!;
            }

            return p2p.RelayActive
                ? $"已连接中继 {p2p.RelayHost}:{p2p.RelayPort}，房间 {p2p.RelayRoom}。"
                : $"等待连接中继 {p2p.RelayHost}:{p2p.RelayPort}，房间 {p2p.RelayRoom}。";
        }
    }

    public string WorkflowCountText
    {
        get => _workflowCountText;
        private set => SetProperty(ref _workflowCountText, value);
    }

    public string LastUploadText
    {
        get => _lastUploadText;
        private set => SetProperty(ref _lastUploadText, value);
    }

    public bool HasDevices => Devices.Count > 0;

    public string DeviceSummary => Devices.Count == 0
        ? "还没有配对设备"
        : $"已配对 {Devices.Count} 台设备";

    /// <summary>窗口显示时启动倒计时并刷新一次状态。</summary>
    public void Activate()
    {
        ApplySnapshot(_server.GetSnapshot());
        RefreshWorkflowCount();
        if (!_countdownTimer.IsEnabled)
        {
            _countdownTimer.Start();
        }
    }

    /// <summary>窗口关闭时停止倒计时，但服务继续运行。</summary>
    public void Deactivate()
    {
        _countdownTimer.Stop();
    }

    public bool SetSyncDirectory(string? path)
    {
        try
        {
            if (_server.TrySetSyncDirectory(path, out string? error))
            {
                ApplySnapshot(_server.GetSnapshot());
                Banner.Show("同步目录已更新", _server.GetSnapshot().SyncDirectory, null, false);
                return true;
            }

            Banner.Show("同步目录无效", error ?? "未知错误", null, true);
            return false;
        }
        catch (Exception ex)
        {
            Banner.Show("修改同步目录失败", ex.Message, ex.ToString(), true);
            AppLog.Error("修改手机同步目录失败", ex);
            return false;
        }
    }

    /// <summary>取消配对后该设备 token 立即失效，手机端会提示重新配对。</summary>
    public bool RemoveDevice(string? token)
    {
        try
        {
            if (!_server.RemoveDevice(token))
            {
                Banner.Show("取消配对失败", "未找到该设备，可能已被移除。", null, true);
                return false;
            }

            ApplySnapshot(_server.GetSnapshot());
            Banner.Show("已取消配对", "该设备的 token 已失效，需要重新输入配对码。", null, false);
            return true;
        }
        catch (Exception ex)
        {
            Banner.Show("取消配对失败", ex.Message, ex.ToString(), true);
            AppLog.Error("取消手机配对失败", ex);
            return false;
        }
    }

    private void StartService()
    {
        try
        {
            bool started = _server.Start(out string? warning);
            ApplySnapshot(_server.GetSnapshot());
            if (!started)
            {
                Banner.Show(
                    "手机同步启动失败",
                    _snapshot.Error ?? "端口可能被其他程序占用，请关闭占用程序后重试。",
                    null,
                    true);
                return;
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                Banner.Show("服务已启动，但发现功能不可用", warning, null, true);
            }
            else
            {
                Banner.Show("手机同步已启动", $"手机可在同一局域网访问 {AddressText}。", null, false);
            }

            UiLog.Info($"手机同步服务已启动（{AddressText}）。", "手机同步");
            RefreshWorkflowCount();
        }
        catch (Exception ex)
        {
            Banner.Show("手机同步启动失败", ex.Message, ex.ToString(), true);
            AppLog.Error("启动手机同步失败", ex);
        }
    }

    private void StopService()
    {
        try
        {
            _server.Stop();
            ApplySnapshot(_server.GetSnapshot());
            Banner.Show("手机同步已停止", "端口已释放；关闭窗口不会停止服务，点击“启动服务”即可恢复。", null, false);
            UiLog.Info("手机同步服务已停止。", "手机同步");
        }
        catch (Exception ex)
        {
            Banner.Show("停止手机同步失败", ex.Message, ex.ToString(), true);
            AppLog.Error("停止手机同步失败", ex);
        }
    }

    private void RefreshPairingCode()
    {
        try
        {
            _server.RefreshPairingCode();
            ApplySnapshot(_server.GetSnapshot());
            Banner.Show("配对码已刷新", "旧配对码立即失效，请使用新码完成配对。", null, false);
        }
        catch (Exception ex)
        {
            Banner.Show("刷新配对码失败", ex.Message, ex.ToString(), true);
            AppLog.Error("刷新手机配对码失败", ex);
        }
    }

    private void OpenSyncFolder()
    {
        try
        {
            string directory = _server.GetSnapshot().SyncDirectory;
            Directory.CreateDirectory(directory);
            var result = JianyingService.OpenDirectory(directory);
            if (!result.Ok)
            {
                Banner.Show("无法打开同步目录", result.Message, null, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            Banner.Show("无法打开同步目录", ex.Message, ex.ToString(), true);
        }
    }

    private void CopyAddress()
    {
        try
        {
            Clipboard.SetText(AddressText);
            Banner.Show("地址已复制", AddressText, null, false);
        }
        catch (Exception ex)
        {
            Banner.Show("复制地址失败", ex.Message, null, true);
        }
    }

    private void CopyBleTicket()
    {
        try
        {
            if (!IsRunning)
            {
                Banner.Show("蓝牙票据不可用", "请先启动手机同步服务。", null, true);
                return;
            }

            string ticket = _server.GetSnapshot().P2P.BleTicket;
            if (ticket.Length != P2PProtocol.TicketHexLength)
            {
                Banner.Show("蓝牙票据不可用", "服务未运行或票据尚未生成。", null, true);
                return;
            }

            Clipboard.SetText(ticket);
            Banner.Show("蓝牙票据已复制", ticket, null, false);
        }
        catch (Exception ex)
        {
            Banner.Show("复制蓝牙票据失败", ex.Message, null, true);
        }
    }

    private void SaveRelaySettings() => ApplyRelaySettings(showBanner: true);

    private void ApplyRelaySettings(bool showBanner)
    {
        try
        {
            int port = 0;
            bool portValid = int.TryParse(
                                 (_relayPortText ?? string.Empty).Trim(),
                                 NumberStyles.Integer,
                                 CultureInfo.InvariantCulture,
                                 out port) &&
                             port is >= 1 and <= 65535;
            if (!portValid)
            {
                if (_relayEnabled)
                {
                    if (showBanner)
                    {
                        Banner.Show("中继设置无效", "端口必须是 1..65535 的整数。", null, true);
                    }
                    return;
                }

                port = P2PProtocol.DefaultRelayPort;
            }

            if (!_server.TrySetRelaySettings(
                    _relayEnabled, _relayHost, port, _relayRoom, out string? error))
            {
                if (showBanner)
                {
                    Banner.Show("中继设置无效", error ?? "请检查地址、端口与房间号。", null, true);
                }
                return;
            }

            _relayDirty = false;
            ApplySnapshot(_server.GetSnapshot());
            if (showBanner)
            {
                Banner.Show(
                    "中继设置已保存",
                    _relayEnabled
                        ? "电脑会主动连接中继；手机重新配对时会自动保存该中继地址与房间号。"
                        : "已切换为局域网直连模式。",
                    null,
                    false);
            }
        }
        catch (Exception ex)
        {
            if (showBanner)
            {
                Banner.Show("保存中继设置失败", ex.Message, ex.ToString(), true);
            }
            AppLog.Error("保存手机同步中继设置失败", ex);
        }
    }

    /// <summary>刷新电脑端可执行工作流数量（手机 LIST_WORKFLOWS 的同一来源）。</summary>
    public void RefreshWorkflowCount()
    {
        try
        {
            int count = _server.GetAvailableWorkflows().Count;
            WorkflowCountText = count switch
            {
                0 => "尚无可用工作流",
                1 => "1 个可用工作流",
                _ => $"{count} 个可用工作流",
            };
        }
        catch (Exception ex)
        {
            WorkflowCountText = "工作流列表不可用";
            AppLog.Warn($"读取工作流数量失败：{ex.Message}");
        }
    }

    private void OnServerSnapshotChanged(PhoneSyncSnapshot snapshot)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplySnapshot(snapshot);
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(() => ApplySnapshot(snapshot)));
        }
    }

    private void OnUploadCompleted(PhoneSyncUploadReceipt receipt)
    {
        string text = $"已接收 {receipt.FileName}（{FormatBytes(receipt.Bytes)}）";
        if (_dispatcher.CheckAccess())
        {
            LastUploadText = text;
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(() => LastUploadText = text));
        }
    }

    private void ApplySnapshot(PhoneSyncSnapshot snapshot)
    {
        _snapshot = snapshot;

        RaiseAll(
            nameof(IsRunning),
            nameof(StateText),
            nameof(StateDetail),
            nameof(AddressText),
            nameof(PortText),
            nameof(ServerName),
            nameof(PairingCode),
            nameof(PairingCodeDisplay),
            nameof(ReceivedText),
            nameof(SyncDirectory),
            nameof(LastConnectionText),
            nameof(DiscoveryText),
            nameof(DeviceSummary),
            nameof(P2PListening),
            nameof(P2PStateText),
            nameof(P2PPortText),
            nameof(P2PDetailText),
            nameof(HasBleTicket),
            nameof(BleTicketDisplay),
            nameof(BleStatusText),
            nameof(BleHintText),
            nameof(RelayStatusText));

        if (!_relayDirty)
        {
            PhoneSyncP2PInfo p2p = snapshot.P2P;
            _relayEnabled = p2p.RelayEnabled;
            _relayHost = p2p.RelayHost;
            _relayPortText = (p2p.RelayPort is >= 1 and <= 65535
                    ? p2p.RelayPort
                    : P2PProtocol.DefaultRelayPort)
                .ToString(CultureInfo.InvariantCulture);
            _relayRoom = p2p.RelayRoom;
            OnPropertyChanged(nameof(RelayEnabled));
            OnPropertyChanged(nameof(RelayHost));
            OnPropertyChanged(nameof(RelayPortText));
            OnPropertyChanged(nameof(RelayRoom));
        }

        SyncDevices(snapshot.Devices);
        UpdateCountdownText();

        StartCommand.RefreshIfChanged();
        StopCommand.RefreshIfChanged();
    }

    private void SyncDevices(IReadOnlyList<PhoneSyncDeviceInfo> devices)
    {
        bool same = devices.Count == Devices.Count;
        if (same)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                PhoneSyncDeviceInfo info = devices[i];
                PhoneSyncDeviceItem item = Devices[i];
                if (!string.Equals(item.Token, info.Token, StringComparison.Ordinal) ||
                    !string.Equals(item.Name, info.Name, StringComparison.Ordinal) ||
                    item.LastSeen != info.LastSeen)
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            return;
        }

        Devices.Clear();
        foreach (PhoneSyncDeviceInfo info in devices)
        {
            Devices.Add(new PhoneSyncDeviceItem(info));
        }

        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(DeviceSummary));
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        try
        {
            PhoneSyncSnapshot latest = _server.GetSnapshot();
            // 配对码轮换/服务状态变化由 SnapshotChanged 广播；这里只刷新倒计时文本
            if (latest.IsRunning != _snapshot.IsRunning ||
                !string.Equals(latest.PairingCode, _snapshot.PairingCode, StringComparison.Ordinal))
            {
                ApplySnapshot(latest);
                return;
            }

            _snapshot = latest;
            UpdateCountdownText();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"手机同步倒计时刷新失败：{ex.Message}");
        }
    }

    private void UpdateCountdownText()
    {
        if (!IsRunning)
        {
            CountdownText = "服务已停止";
            return;
        }

        TimeSpan remaining = _snapshot.PairingCodeExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            CountdownText = "正在刷新配对码…";
            return;
        }

        int minutes = (int)remaining.TotalMinutes;
        CountdownText = string.Format(
            CultureInfo.InvariantCulture, "{0}:{1:00} 后自动刷新", minutes, remaining.Seconds);
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024L * 1024 => $"{bytes / 1024.0:F1} KiB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MiB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GiB",
        };
    }
}

/// <summary>已配对设备列表项（不显示 token，仅用于“取消配对”操作）。</summary>
public sealed class PhoneSyncDeviceItem
{
    public PhoneSyncDeviceItem(PhoneSyncDeviceInfo info)
    {
        Token = info.Token;
        Name = info.Name;
        LastSeen = info.LastSeen;
        DetailText = info.LastSeen is { } seen
            ? $"最近连接 {seen.LocalDateTime:yyyy-MM-dd HH:mm}"
            : $"配对于 {info.PairedAt.LocalDateTime:yyyy-MM-dd HH:mm}";
    }

    public string Token { get; }

    public string Name { get; }

    public DateTimeOffset? LastSeen { get; }

    public string DetailText { get; }
}
