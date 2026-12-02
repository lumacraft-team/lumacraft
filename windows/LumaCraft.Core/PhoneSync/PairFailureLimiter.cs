namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 配对失败限流：同一 IP 连续失败 5 次后，1 分钟内拒绝再次配对。
///
/// 规则细节：
/// - 成功配对立即清零，不影响正常用户；
/// - 达到阈值时清零计数并设置 blockedUntil，锁定结束后重新拥有 5 次机会；
/// - 超过 10 分钟未活动的记录会被清理，防止被大量伪造 IP 撑爆内存。
/// 时钟由调用方传入，便于单元测试与统一时间基准。
/// </summary>
public sealed class PairFailureLimiter
{
    private static readonly TimeSpan EntryIdle = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset BlockedUntil;
        public DateTimeOffset LastAttempt;
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前 IP 是否处于锁定窗口内。</summary>
    public bool IsBlocked(string? key, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        lock (_sync)
        {
            return _entries.TryGetValue(key, out Entry? entry) && now < entry.BlockedUntil;
        }
    }

    /// <summary>记录一次配对失败；达到阈值时开启 1 分钟锁定。</summary>
    public void RecordFailure(string? key, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_sync)
        {
            PruneLocked(now);

            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry();
                _entries[key] = entry;
            }

            if (now < entry.BlockedUntil)
            {
                // 锁定期间重复失败不延长锁定，避免误伤持续重试的用户
                entry.LastAttempt = now;
                return;
            }

            entry.Failures++;
            entry.LastAttempt = now;
            if (entry.Failures >= PhoneSyncProtocol.PairFailureLimit)
            {
                entry.Failures = 0;
                entry.BlockedUntil = now + PhoneSyncProtocol.PairLockoutDuration;
            }
        }
    }

    /// <summary>配对成功后清除该 IP 的失败记录。</summary>
    public void Reset(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_sync)
        {
            _entries.Remove(key);
        }
    }

    /// <summary>当前失败次数（测试/诊断用）。</summary>
    public int GetFailureCount(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return 0;
        }

        lock (_sync)
        {
            return _entries.TryGetValue(key, out Entry? entry) ? entry.Failures : 0;
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        var stale = new List<string>();
        foreach ((string key, Entry entry) in _entries)
        {
            bool blockExpired = now >= entry.BlockedUntil;
            if (blockExpired && now - entry.LastAttempt > EntryIdle)
            {
                stale.Add(key);
            }
        }

        foreach (string key in stale)
        {
            _entries.Remove(key);
        }
    }
}
