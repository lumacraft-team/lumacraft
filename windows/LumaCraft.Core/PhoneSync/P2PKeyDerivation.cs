using System.Security.Cryptography;
using System.Text;

namespace LumaCraft.Core.PhoneSync;

/// <summary>一次 LCP2 会话的派生密钥与双向证明（全部小写十六进制）。</summary>
public sealed record P2PSessionKeys(
    string SessionKeyHex,
    string TransferKeyHex,
    string ClientProofHex,
    string ServerProofHex);

/// <summary>
/// P2P v2 密钥派生（docs/p2p-v2.md 2.1 / 3.2）。
///
/// 所有十六进制输入先按字节解码再参与哈希；标签使用 UTF-8。
/// 与 Android <c>SyncProtocol.deriveP2pKey</c> / Harmony <c>P2pCrypto</c> 保持一致：
/// - 新配对：p2pKey = SHA256(token || clientKey || serverKey || "LumaCraft-P2P-Key-v2")
/// - 旧配对兼容：p2pKey = SHA256(token || "LumaCraft-P2P-Key-v1")（token/clientKey/serverKey 均为解码字节）
/// </summary>
public static class P2PKeyDerivation
{
    public const string KeyLabelV2 = "LumaCraft-P2P-Key-v2";
    public const string KeyLabelV1 = "LumaCraft-P2P-Key-v1";
    public const string SessionLabelV2 = "LumaCraft-P2P-Session-v2";
    public const string TransferLabelV2 = "LumaCraft-P2P-Transfer-v2";

    /// <summary>是否为指定长度的十六进制字符串（大小写均接受）。</summary>
    public static bool IsHex(string? value, int length)
    {
        if (value is null || value.Length != length)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>是否为合法的 64 位十六进制密钥。</summary>
    public static bool IsValidKey(string? value) => IsHex(value, P2PProtocol.KeyHexLength);

    /// <summary>是否为合法的 32 位十六进制 nonce。</summary>
    public static bool IsValidNonce(string? value) => IsHex(value, P2PProtocol.NonceHexLength);

    /// <summary>生成 32 字节随机密钥（小写十六进制）。</summary>
    public static string NewKeyHex()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    }

    /// <summary>生成 16 字节随机 nonce（小写十六进制）。</summary>
    public static string NewNonceHex()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    /// <summary>严格解码十六进制；非法时抛出 <see cref="P2PProtocolException"/>。</summary>
    public static byte[] HexToBytes(string? hex)
    {
        if (hex is null || hex.Length % 2 != 0)
        {
            throw new P2PProtocolException("bad_hex", "十六进制字符串长度非法。");
        }

        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            throw new P2PProtocolException("bad_hex", "十六进制字符串包含非法字符。");
        }
    }

    /// <summary>字节转小写十六进制。</summary>
    public static string BytesToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    /// <summary>新配对派生：token/clientKey/serverKey 均按十六进制解码后拼接哈希。</summary>
    public static string DeriveP2PKey(string tokenHex, string clientKeyHex, string serverKeyHex)
    {
        byte[] token = HexToBytes(tokenHex);
        byte[] clientKey = HexToBytes(clientKeyHex);
        byte[] serverKey = HexToBytes(serverKeyHex);
        return BytesToHex(Sha256(token, clientKey, serverKey, Encoding.UTF8.GetBytes(KeyLabelV2)));
    }

    /// <summary>旧配对兼容派生：SHA256(tokenBytes || "LumaCraft-P2P-Key-v1")。</summary>
    public static string DeriveLegacyP2PKey(string tokenHex)
    {
        byte[] token = HexToBytes(tokenHex);
        return BytesToHex(Sha256(token, Encoding.UTF8.GetBytes(KeyLabelV1)));
    }

    /// <summary>
    /// 派生 LCP2 会话密钥与双向证明。proof 使用 nonce 的十六进制字符串（小写）拼接。
    /// </summary>
    public static P2PSessionKeys DeriveSessionKeys(
        string p2pKeyHex,
        string clientNonceHex,
        string serverNonceHex)
    {
        string keyHex = (p2pKeyHex ?? string.Empty).Trim().ToLowerInvariant();
        string clientNonce = (clientNonceHex ?? string.Empty).Trim().ToLowerInvariant();
        string serverNonce = (serverNonceHex ?? string.Empty).Trim().ToLowerInvariant();

        if (!IsValidKey(keyHex))
        {
            throw new P2PProtocolException("bad_key", "P2P 密钥无效，请重新配对。");
        }

        if (!IsValidNonce(clientNonce) || !IsValidNonce(serverNonce))
        {
            throw new P2PProtocolException("bad_nonce", "握手 nonce 无效。");
        }

        byte[] key = HexToBytes(keyHex);
        byte[] clientBytes = HexToBytes(clientNonce);
        byte[] serverBytes = HexToBytes(serverNonce);

        byte[] sessionKey = Sha256(
            key, clientBytes, serverBytes, Encoding.UTF8.GetBytes(SessionLabelV2));
        byte[] transferKey = Sha256(
            key, clientBytes, serverBytes, Encoding.UTF8.GetBytes(TransferLabelV2));

        byte[] clientProof = HmacSha256(
            sessionKey, Encoding.UTF8.GetBytes($"LCP2-CLIENT|{clientNonce}|{serverNonce}"));
        byte[] serverProof = HmacSha256(
            sessionKey, Encoding.UTF8.GetBytes($"LCP2-SERVER|{clientNonce}|{serverNonce}"));

        return new P2PSessionKeys(
            BytesToHex(sessionKey),
            BytesToHex(transferKey),
            BytesToHex(clientProof),
            BytesToHex(serverProof));
    }

    /// <summary>定长比较两个十六进制字符串（大小写不敏感，长度不同立即返回 false）。</summary>
    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left is null || right is null ||
            left.Length != right.Length ||
            left.Length % 2 != 0)
        {
            return false;
        }

        try
        {
            byte[] a = Convert.FromHexString(left);
            byte[] b = Convert.FromHexString(right);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Sha256(params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (byte[] part in parts)
        {
            hash.AppendData(part);
        }

        return hash.GetHashAndReset();
    }

    private static byte[] HmacSha256(byte[] key, byte[] data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(data);
    }
}
