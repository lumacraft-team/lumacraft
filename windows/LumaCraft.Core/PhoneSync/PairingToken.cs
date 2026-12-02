using System.Security.Cryptography;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 配对 token 工具：32 字节随机数的 64 位十六进制表示（与协议一致）。
/// token 持久化在 phone-sync.json，手机端保存同一字符串用于后续自动重连。
/// </summary>
public static class PairingToken
{
    /// <summary>生成新的 64 位十六进制 token（小写）。</summary>
    public static string Create()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(PhoneSyncProtocol.TokenHexLength / 2);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>是否为 64 位十六进制字符串（大小写均接受，不要求大小写一致）。</summary>
    public static bool IsWellFormed(string? token)
    {
        if (token is not { Length: PhoneSyncProtocol.TokenHexLength })
        {
            return false;
        }

        foreach (char c in token)
        {
            bool hex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 固定长度逐字符比较，避免 token 前缀/长度检查的时序差异被利用。
    /// 长度不同直接返回 false（长度本身不是秘密）。
    /// </summary>
    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left is null || right is null || left.Length != right.Length)
        {
            return false;
        }

        int diff = 0;
        for (int i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }

        return diff == 0;
    }
}
