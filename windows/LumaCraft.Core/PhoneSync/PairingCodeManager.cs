using System.Globalization;
using System.Security.Cryptography;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 配对码管理：6 位十进制数字，5 分钟轮换。
///
/// 设计要点：
/// - 使用 <see cref="RandomNumberGenerator"/> 而不是 Random，避免可预测；
/// - 轮换时强制生成与旧码不同的新码，过期旧码必然失效；
/// - 校验使用长度固定的逐字符比较，减少时序侧信道；
/// - 时钟可注入，便于单元测试跨越 5 分钟窗口。
/// </summary>
public sealed class PairingCodeManager
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();

    private string _code = string.Empty;
    private DateTimeOffset _issuedAt;
    private bool _initialized;

    /// <summary>
    /// 创建管理器。可传入持久化的配对码与签发时间：仍在 5 分钟窗口内则沿用，
    /// 过期/格式非法则立即生成新码。
    /// </summary>
    public PairingCodeManager(
        Func<DateTimeOffset>? clock = null,
        string? persistedCode = null,
        DateTimeOffset? persistedIssuedAt = null)
    {
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
        _code = persistedCode ?? string.Empty;
        _issuedAt = persistedIssuedAt ?? default;

        lock (_sync)
        {
            _initialized = IsWellFormedCode(_code) && IsFreshLocked(_clock());
            if (!_initialized)
            {
                RotateLocked(_clock(), _code);
            }
        }
    }

    /// <summary>当前配对码（6 位数字）；如已过期会在读取时自动轮换。</summary>
    public string CurrentCode
    {
        get
        {
            lock (_sync)
            {
                EnsureFreshLocked();
                return _code;
            }
        }
    }

    /// <summary>当前配对码的过期时间。</summary>
    public DateTimeOffset ExpiresAt
    {
        get
        {
            lock (_sync)
            {
                EnsureFreshLocked();
                return _issuedAt + PhoneSyncProtocol.PairingCodeLifetime;
            }
        }
    }

    /// <summary>距离自动轮换的剩余时间；已过期时为 <see cref="TimeSpan.Zero"/>。</summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_sync)
            {
                EnsureFreshLocked();
                TimeSpan remaining = _issuedAt + PhoneSyncProtocol.PairingCodeLifetime - _clock();
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    /// <summary>检查持久化的码是否为 6 位十进制数字。</summary>
    public static bool IsWellFormedCode(string? code)
    {
        if (code is not { Length: PhoneSyncProtocol.PairingCodeLength })
        {
            return false;
        }

        foreach (char c in code)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 校验用户输入的配对码。过期会先自动轮换，因此旧码不会再命中；
    /// 比较过程不随首位不同而提前返回。
    /// </summary>
    public bool Validate(string? candidate)
    {
        lock (_sync)
        {
            EnsureFreshLocked();
            if (!IsWellFormedCode(candidate))
            {
                return false;
            }

            int diff = _code.Length ^ candidate!.Length;
            for (int i = 0; i < _code.Length; i++)
            {
                diff |= _code[i] ^ candidate[i];
            }

            return diff == 0;
        }
    }

    /// <summary>立即轮换（用于“刷新配对码”按钮），返回新码。</summary>
    public string Refresh()
    {
        lock (_sync)
        {
            RotateLocked(_clock(), _code);
            return _code;
        }
    }

    /// <summary>导出当前码与签发时间，供服务端持久化。</summary>
    public (string Code, DateTimeOffset IssuedAt) ExportState()
    {
        lock (_sync)
        {
            EnsureFreshLocked();
            return (_code, _issuedAt);
        }
    }

    /// <summary>如已过期则生成新码，返回是否发生了轮换。</summary>
    public bool EnsureFresh()
    {
        lock (_sync)
        {
            return EnsureFreshLocked();
        }
    }

    private bool EnsureFreshLocked()
    {
        DateTimeOffset now = _clock();
        if (_initialized && IsFreshLocked(now))
        {
            return false;
        }

        RotateLocked(now, _code);
        return true;
    }

    private bool IsFreshLocked(DateTimeOffset now)
    {
        // 时钟被回拨超过 1 分钟时也视为过期，避免旧码长期有效
        return now < _issuedAt + PhoneSyncProtocol.PairingCodeLifetime
               && _issuedAt <= now + TimeSpan.FromMinutes(1);
    }

    private void RotateLocked(DateTimeOffset now, string? avoid)
    {
        // 理论上 1/1,000,000 的概率撞码；主动重试保证“轮换后旧码立即失效”
        string next;
        do
        {
            next = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        }
        while (string.Equals(next, avoid, StringComparison.Ordinal));

        _code = next;
        _issuedAt = now;
        _initialized = true;
    }
}
