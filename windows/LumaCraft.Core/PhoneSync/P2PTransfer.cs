using System.Security.Cryptography;
using System.Text;

namespace LumaCraft.Core.PhoneSync;

/// <summary>续传计算：已写入字节数 → 截断长度 / 下一分片下标 / 是否已完整。</summary>
public readonly record struct P2PResumeState(long TruncatedLength, int NextChunk, bool Complete);

/// <summary>
/// P2P 分片与断点续传的纯逻辑（便于单元测试）：
/// - transferId = SHA256(fileName|size|lastModifiedMs) 前 32 位十六进制；
/// - 分片二进制 = index u32 BE + dataLen u32 BE + crc32 u32 BE + data；
/// - .part 末尾不足一个分片时截断到分片边界再续传。
/// </summary>
public static class P2PTransferMath
{
    /// <summary>按协议计算 transferId（小写十六进制，32 字符）。</summary>
    public static string ComputeTransferId(string fileName, long size, long lastModifiedMs)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        string material = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{fileName}|{size}|{lastModifiedMs}");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash).ToLowerInvariant()[..P2PProtocol.TransferIdHexLength];
    }

    /// <summary>是否为 32 位十六进制 transferId。</summary>
    public static bool IsValidTransferId(string? value) =>
        P2PKeyDerivation.IsHex(value, P2PProtocol.TransferIdHexLength);

    /// <summary>分片数量（0 字节文件为 0）。</summary>
    public static int ComputeChunkCount(long size, int chunkSize)
    {
        if (size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        if (chunkSize is < 1 or > P2PProtocol.MaxChunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        return (int)((size + chunkSize - 1) / chunkSize);
    }

    /// <summary>指定分片的期望数据长度（最后一篇可能不足 chunkSize）。</summary>
    public static int GetExpectedChunkLength(int index, long size, int chunkSize)
    {
        if (index < 0 || size < 0 || chunkSize is < 1 or > P2PProtocol.MaxChunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        long offset = (long)index * chunkSize;
        if (offset >= size)
        {
            return 0;
        }

        return (int)Math.Min(chunkSize, size - offset);
    }

    /// <summary>
    /// 根据 .part 现有长度计算续传位置：
    /// - 已完整（长度 == size）→ nextChunk = 总片数，不再截断；
    /// - 末尾是半个分片 → 截断到分片边界，重传该分片；
    /// - 其余情况从下一个完整分片继续。
    /// </summary>
    public static P2PResumeState ComputeResume(long existingBytes, long totalSize, int chunkSize)
    {
        if (totalSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalSize));
        }

        if (chunkSize is < 1 or > P2PProtocol.MaxChunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        long existing = Math.Clamp(existingBytes, 0, totalSize);
        int totalChunks = ComputeChunkCount(totalSize, chunkSize);

        if (existing == totalSize)
        {
            return new P2PResumeState(existing, totalChunks, Complete: true);
        }

        long fullChunks = existing / chunkSize;
        long truncated = fullChunks * chunkSize;
        return new P2PResumeState(truncated, (int)fullChunks, Complete: false);
    }
}

/// <summary>
/// 分片二进制编解码：index u32 BE + dataLen u32 BE + crc32 u32 BE + data。
/// 上传与结果回传共用；服务端严格校验长度与 CRC32。
/// </summary>
public static class P2PChunkCodec
{
    public const int HeaderBytes = 12;

    /// <summary>构造分片 payload。</summary>
    public static byte[] Encode(int index, ReadOnlySpan<byte> data)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var output = new byte[HeaderBytes + data.Length];
        WriteUInt32(output.AsSpan(0, 4), (uint)index);
        WriteUInt32(output.AsSpan(4, 4), (uint)data.Length);
        WriteUInt32(output.AsSpan(8, 4), Crc32.Compute(data));
        data.CopyTo(output.AsSpan(HeaderBytes));
        return output;
    }

    /// <summary>
    /// 解析并校验分片（长度上限、精确长度、CRC32）。失败时 error 为可读原因。
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        int maxDataLength,
        out int index,
        out int dataOffset,
        out int dataLength,
        out string? error)
    {
        index = 0;
        dataOffset = HeaderBytes;
        dataLength = 0;
        error = null;

        if (payload.Length < HeaderBytes)
        {
            error = "分片头不完整。";
            return false;
        }

        uint rawIndex = ReadUInt32(payload[..4]);
        uint rawLength = ReadUInt32(payload.Slice(4, 4));
        uint rawCrc = ReadUInt32(payload.Slice(8, 4));

        if (rawIndex > int.MaxValue)
        {
            error = "分片下标越界。";
            return false;
        }

        if (rawLength > (uint)maxDataLength)
        {
            error = "分片数据超过声明上限。";
            return false;
        }

        if (payload.Length - HeaderBytes != (int)rawLength)
        {
            error = "分片长度与 payload 不一致。";
            return false;
        }

        uint actualCrc = Crc32.Compute(payload[HeaderBytes..]);
        if (actualCrc != rawCrc)
        {
            error = "分片 CRC32 校验失败。";
            return false;
        }

        index = (int)rawIndex;
        dataLength = (int)rawLength;
        return true;
    }

    /// <summary>byte[] 重载，便于调用方获得数据偏移。</summary>
    public static bool TryDecode(
        byte[] payload,
        int maxDataLength,
        out int index,
        out int dataOffset,
        out int dataLength,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return TryDecode(payload.AsSpan(), maxDataLength, out index, out dataOffset, out dataLength, out error);
    }

    internal static uint ReadUInt32(ReadOnlySpan<byte> value)
    {
        return ((uint)value[0] << 24) | ((uint)value[1] << 16) |
               ((uint)value[2] << 8) | value[3];
    }

    internal static void WriteUInt32(Span<byte> target, uint value)
    {
        target[0] = (byte)(value >> 24);
        target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8);
        target[3] = (byte)value;
    }
}

/// <summary>标准 CRC32（IEEE 802.3，多项式 0xEDB88320），用于分片完整性校验。</summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in data)
        {
            crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}
