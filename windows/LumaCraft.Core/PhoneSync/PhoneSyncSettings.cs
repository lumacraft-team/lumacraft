using System.IO;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.PhoneSync;

/// <summary>单个已配对设备记录；token 用于手机端自动重连。</summary>
public sealed class PairedDeviceRecord
{
    /// <summary>64 位十六进制配对 token。</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// 手机安装级随机 ID（32 位十六进制，来自配对请求的 deviceId）。
    /// 用于区分同名设备，确保每对设备独立保存 token/p2pKey；旧记录可为空。
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>设备显示名（来自配对请求的 device 字段）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>首次配对时间。</summary>
    public DateTimeOffset PairedAt { get; set; }

    /// <summary>最近一次通过 token 鉴权的时间。</summary>
    public DateTimeOffset? LastSeen { get; set; }

    /// <summary>
    /// P2P v2 长期密钥（64 位十六进制）。旧记录缺失时 Normalize 按兼容公式补算，
    /// 不需要重新配对。
    /// </summary>
    public string P2PKey { get; set; } = string.Empty;
}

/// <summary>
/// 手机同步持久化设置（%LOCALAPPDATA%/LumaCraft Studio/phone-sync.json）：
/// 配对码及其签发时间、已配对 token、设备名、最近连接、接收数与同步目录。
/// </summary>
public sealed class PhoneSyncSettings
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>本机在发现响应 / 配对响应中的显示名。</summary>
    public string ServerName { get; set; } = Environment.MachineName;

    /// <summary>接收文件保存目录（默认 Pictures/LumaCraft Sync）。</summary>
    public string SyncDirectory { get; set; } = PhoneSyncSettingsStore.DefaultSyncDirectory;

    /// <summary>当前配对码（6 位数字）；空表示下次启动时重新生成。</summary>
    public string PairingCode { get; set; } = string.Empty;

    /// <summary>当前配对码的签发时间（UTC）。</summary>
    public DateTimeOffset PairingCodeIssuedAt { get; set; }

    /// <summary>累计接收文件数。</summary>
    public int Received { get; set; }

    /// <summary>最近一次手机连接时间。</summary>
    public DateTimeOffset? LastConnection { get; set; }

    /// <summary>已配对设备。</summary>
    public List<PairedDeviceRecord> Devices { get; set; } = [];

    /// <summary>是否启用远程中继（电脑主动连接中继并扮演 LCP2 服务端）。</summary>
    public bool RelayEnabled { get; set; }

    /// <summary>中继主机名或 IPv4。</summary>
    public string RelayHost { get; set; } = string.Empty;

    /// <summary>中继端口（默认 47824）。</summary>
    public int RelayPort { get; set; } = P2PProtocol.DefaultRelayPort;

    /// <summary>中继房间号（8 位十六进制）；空表示启动时自动生成。</summary>
    public string RelayRoom { get; set; } = string.Empty;

    /// <summary>把损坏/越界字段修正为安全值；可重复调用。</summary>
    public void Normalize()
    {
        SchemaVersion = 1;

        ServerName = string.IsNullOrWhiteSpace(ServerName) ? Environment.MachineName : ServerName.Trim();
        if (ServerName.Length > 80)
        {
            ServerName = ServerName[..80];
        }

        SyncDirectory = AppPaths.ResolveDirectory(SyncDirectory, PhoneSyncSettingsStore.DefaultSyncDirectory);

        if (Received < 0)
        {
            Received = 0;
        }

        RelayHost = (RelayHost ?? string.Empty).Trim();
        if (RelayHost.Length > 253)
        {
            RelayHost = RelayHost[..253];
        }

        if (RelayPort is < 1 or > 65535)
        {
            RelayPort = P2PProtocol.DefaultRelayPort;
        }

        RelayRoom = (RelayRoom ?? string.Empty).Trim().ToLowerInvariant();
        if (!P2PKeyDerivation.IsHex(RelayRoom, P2PProtocol.RelayRoomHexLength))
        {
            RelayRoom = string.Empty;
        }

        if (!PairingCodeManager.IsWellFormedCode(PairingCode) ||
            PairingCodeIssuedAt == default ||
            PairingCodeIssuedAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            PairingCode = string.Empty;
            PairingCodeIssuedAt = default;
        }

        Devices ??= [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<PairedDeviceRecord>(Devices.Count);
        foreach (PairedDeviceRecord? device in Devices)
        {
            if (device is null)
            {
                continue;
            }

            string token = (device.Token ?? string.Empty).Trim();
            if (!PairingToken.IsWellFormed(token) || !seen.Add(token))
            {
                continue;
            }

            string name = string.IsNullOrWhiteSpace(device.Name) ? "未知设备" : device.Name.Trim();
            if (name.Length > 80)
            {
                name = name[..80];
            }

            string deviceId = (device.DeviceId ?? string.Empty).Trim().ToLowerInvariant();
            if (!P2PKeyDerivation.IsHex(deviceId, P2PProtocol.DeviceIdHexLength))
            {
                // 旧记录没有设备 ID：保留为空，重配对时按名称升级并写入。
                deviceId = string.Empty;
            }

            cleaned.Add(new PairedDeviceRecord
            {
                Token = token.ToLowerInvariant(),
                DeviceId = deviceId,
                Name = name,
                PairedAt = device.PairedAt,
                LastSeen = device.LastSeen,
                P2PKey = NormalizeP2PKey(device.P2PKey, token),
            });
        }

        cleaned.Sort(static (left, right) =>
        {
            DateTimeOffset leftTime = left.LastSeen ?? left.PairedAt;
            DateTimeOffset rightTime = right.LastSeen ?? right.PairedAt;
            return rightTime.CompareTo(leftTime);
        });

        if (cleaned.Count > PhoneSyncProtocol.MaxPairedDevices)
        {
            cleaned.RemoveRange(PhoneSyncProtocol.MaxPairedDevices, cleaned.Count - PhoneSyncProtocol.MaxPairedDevices);
        }

        Devices = cleaned;
    }

    /// <summary>
    /// 旧记录缺少/损坏 P2PKey 时按兼容公式补算（与手机端 deriveLegacyP2pKey 一致），
    /// 用户无需重新配对即可升级到 P2P v2。
    /// </summary>
    private static string NormalizeP2PKey(string? existing, string token)
    {
        string value = (existing ?? string.Empty).Trim().ToLowerInvariant();
        if (P2PKeyDerivation.IsValidKey(value))
        {
            return value;
        }

        try
        {
            return P2PKeyDerivation.DeriveLegacyP2PKey(token);
        }
        catch (P2PProtocolException)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// phone-sync.json 读写：临时文件 + 原子替换；读取失败回退默认值，不抛异常阻断启动。
/// 路径严格遵循协议：%LOCALAPPDATA%/LumaCraft Studio/phone-sync.json。
/// </summary>
public sealed class PhoneSyncSettingsStore
{
    /// <summary>协议指定的用户数据目录名（注意与主设置目录 LumaCraft 不同）。</summary>
    public const string FolderName = "LumaCraft Studio";

    public const string FileName = "phone-sync.json";

    private const int MaxSettingsBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public PhoneSyncSettingsStore(string? settingsPath = null)
    {
        SettingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? DefaultSettingsPath
            : Path.GetFullPath(settingsPath);
    }

    /// <summary>实际读写的 JSON 路径。</summary>
    public string SettingsPath { get; }

    /// <summary>最近一次加载/保存失败的原因（成功时为 null），供诊断展示。</summary>
    public string? LastError { get; private set; }

    /// <summary>%LOCALAPPDATA%/LumaCraft Studio（LocalApplicationData 为空时退回临时目录）。</summary>
    public static string DefaultDirectory
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
            {
                local = Path.GetTempPath();
            }

            return Path.Combine(local, FolderName);
        }
    }

    /// <summary>%LOCALAPPDATA%/LumaCraft Studio/phone-sync.json。</summary>
    public static string DefaultSettingsPath => Path.Combine(DefaultDirectory, FileName);

    /// <summary>默认同步目录：Pictures/LumaCraft Sync（无 Pictures 时依次退回用户目录与临时目录）。</summary>
    public static string DefaultSyncDirectory
    {
        get
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrWhiteSpace(pictures))
            {
                pictures = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            if (string.IsNullOrWhiteSpace(pictures))
            {
                pictures = Path.GetTempPath();
            }

            return Path.Combine(pictures, "LumaCraft Sync");
        }
    }

    /// <summary>读取设置；文件缺失/损坏时返回已归一化的默认设置。</summary>
    public PhoneSyncSettings Load()
    {
        LastError = null;

        try
        {
            if (!File.Exists(SettingsPath))
            {
                var fresh = new PhoneSyncSettings();
                fresh.Normalize();
                return fresh;
            }

            var info = new FileInfo(SettingsPath);
            if (info.Length <= 0 || info.Length > MaxSettingsBytes)
            {
                LastError = "phone-sync.json 大小异常，已回退默认设置。";
                var fallback = new PhoneSyncSettings();
                fallback.Normalize();
                return fallback;
            }

            string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            PhoneSyncSettings? settings = JsonSerializer.Deserialize<PhoneSyncSettings>(json, JsonOptions);
            if (settings is null)
            {
                LastError = "phone-sync.json 内容为空，已回退默认设置。";
                settings = new PhoneSyncSettings();
            }

            settings.Normalize();
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or ArgumentException or NotSupportedException)
        {
            LastError = $"读取 phone-sync.json 失败：{ex.Message}";
            var fallback = new PhoneSyncSettings();
            fallback.Normalize();
            return fallback;
        }
    }

    /// <summary>原子保存设置；失败返回 false 并记录原因，由调用方决定是否提示。</summary>
    public bool Save(PhoneSyncSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LastError = null;

        string tempPath = SettingsPath + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            LastError = $"保存 phone-sync.json 失败：{ex.Message}";
            TryDelete(tempPath);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件清理失败不影响主流程
        }
    }
}
