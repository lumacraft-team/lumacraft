using System.Security.Cryptography;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// BLE 配对票据（docs/p2p-v2.md 2.2）：8 字节随机数、16 位十六进制展示、
/// 10 分钟有效、成功后一次性作废。票据只用于替代 6 位配对码，不参与文件加密。
/// </summary>
public sealed class BlePairingTicketManager
{
    private readonly object _sync = new();
    private readonly Func<DateTimeOffset> _clock;
    private string _ticket = string.Empty;
    private DateTimeOffset _expiresAt;

    public BlePairingTicketManager(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>当前票据；缺失或过期时自动生成新票据。</summary>
    public string CurrentTicket
    {
        get
        {
            lock (_sync)
            {
                EnsureFreshLocked();
                return _ticket;
            }
        }
    }

    /// <summary>当前票据的过期时间。</summary>
    public DateTimeOffset ExpiresAt
    {
        get
        {
            lock (_sync)
            {
                EnsureFreshLocked();
                return _expiresAt;
            }
        }
    }

    /// <summary>过期或未初始化时生成新票据；返回是否发生了轮换。</summary>
    public bool EnsureFresh()
    {
        lock (_sync)
        {
            return EnsureFreshLocked();
        }
    }

    /// <summary>
    /// 校验并消费票据。成功后当前票据立即作废（下一次读取生成新票据）。
    /// </summary>
    public bool TryConsume(string? candidate)
    {
        string value = (candidate ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsWellFormed(value))
        {
            return false;
        }

        lock (_sync)
        {
            // 过期票据先轮换；旧票据自然不再匹配。
            EnsureFreshLocked();
            if (!P2PKeyDerivation.FixedTimeEquals(_ticket, value))
            {
                return false;
            }

            _ticket = string.Empty;
            _expiresAt = default;
            return true;
        }
    }

    /// <summary>生成一张新票据（16 位小写十六进制）。</summary>
    public static string CreateTicketHex()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    }

    /// <summary>是否为 16 位十六进制票据。</summary>
    public static bool IsWellFormed(string? ticket) =>
        P2PKeyDerivation.IsHex(ticket, P2PProtocol.TicketHexLength);

    private bool EnsureFreshLocked()
    {
        DateTimeOffset now = _clock();
        if (IsWellFormed(_ticket) && now < _expiresAt)
        {
            return false;
        }

        string next;
        do
        {
            next = CreateTicketHex();
        }
        while (string.Equals(next, _ticket, StringComparison.Ordinal));

        _ticket = next;
        _expiresAt = now + P2PProtocol.TicketLifetime;
        return true;
    }
}

/// <summary>
/// 平台无关的 BLE 广播接口。Windows 实现位于 Studio（BluetoothLEAdvertisementPublisher）；
/// 不支持蓝牙时实现返回 false 并给出诊断，所有非 BLE 路径继续工作。
/// </summary>
public interface IPairingBeacon
{
    /// <summary>
    /// 广播 L2B1 + IPv4 + 端口 + 票据。相同参数重复调用应为无操作。
    /// 返回 false 时 <paramref name="error"/> 说明原因（蓝牙关闭/无适配器/API 不可用）。
    /// </summary>
    bool Update(string ticketHex, string ipv4, int port, out string? error);

    /// <summary>停止广播。重复调用应安全。</summary>
    void Stop();
}
