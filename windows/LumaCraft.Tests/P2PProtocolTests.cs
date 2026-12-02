using System.Security.Cryptography;
using System.Text;
using LumaCraft.Core.PhoneSync;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>
/// P2P v2（LCP2）纯逻辑测试：密钥派生、HMAC/AES-GCM、重放拒绝、帧上限、
/// transferId/续传计算、中继首行解析、工作流 id 白名单与旧记录密钥兼容。
/// </summary>
public sealed class P2PProtocolTests
{
    private const string TokenHex =
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private const string ClientKeyHex =
        "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    private const string ServerKeyHex =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // ============================ 密钥派生 ============================

    [Fact]
    public void KeyDerivation_MatchesProtocolFormula()
    {
        string actual = P2PKeyDerivation.DeriveP2PKey(TokenHex, ClientKeyHex, ServerKeyHex);
        string expected = ToHex(Sha256(
            Convert.FromHexString(TokenHex),
            Convert.FromHexString(ClientKeyHex),
            Convert.FromHexString(ServerKeyHex),
            Encoding.UTF8.GetBytes("LumaCraft-P2P-Key-v2")));

        Assert.Equal(expected, actual);
        Assert.True(P2PKeyDerivation.IsValidKey(actual));
    }

    [Fact]
    public void LegacyKeyDerivation_MatchesMobileFormula()
    {
        string actual = P2PKeyDerivation.DeriveLegacyP2PKey(TokenHex);
        string expected = ToHex(Sha256(
            Convert.FromHexString(TokenHex),
            Encoding.UTF8.GetBytes("LumaCraft-P2P-Key-v1")));

        Assert.Equal(expected, actual);
        Assert.Equal(expected, P2PKeyDerivation.DeriveLegacyP2PKey(TokenHex.ToUpperInvariant()));
    }

    [Fact]
    public void SessionKeys_AreDeterministicAndProofsDiffer()
    {
        string clientNonce = ToHex(RandomNumberGenerator.GetBytes(16));
        string serverNonce = ToHex(RandomNumberGenerator.GetBytes(16));
        string p2pKey = P2PKeyDerivation.DeriveP2PKey(TokenHex, ClientKeyHex, ServerKeyHex);

        P2PSessionKeys first = P2PKeyDerivation.DeriveSessionKeys(p2pKey, clientNonce, serverNonce);
        P2PSessionKeys second = P2PKeyDerivation.DeriveSessionKeys(p2pKey, clientNonce, serverNonce);

        Assert.Equal(first, second);
        Assert.Equal(64, first.SessionKeyHex.Length);
        Assert.Equal(64, first.TransferKeyHex.Length);
        Assert.Equal(64, first.ClientProofHex.Length);
        Assert.Equal(64, first.ServerProofHex.Length);
        Assert.NotEqual(first.ClientProofHex, first.ServerProofHex);
        Assert.NotEqual(first.SessionKeyHex, first.TransferKeyHex);
        Assert.True(P2PKeyDerivation.FixedTimeEquals(first.ClientProofHex, first.ClientProofHex.ToUpperInvariant()));
        Assert.False(P2PKeyDerivation.FixedTimeEquals(first.ClientProofHex, first.ServerProofHex));
    }

    [Fact]
    public void SessionKeys_RejectMalformedInputs()
    {
        Assert.Throws<P2PProtocolException>(() =>
            P2PKeyDerivation.DeriveSessionKeys("abc", new string('a', 32), new string('b', 32)));
        Assert.Throws<P2PProtocolException>(() =>
            P2PKeyDerivation.DeriveSessionKeys(new string('a', 64), "zz", new string('b', 32)));
    }

    // ============================ 帧格式 ============================

    [Fact]
    public void FrameHeader_RoundTripsAndUsesBigEndianLength()
    {
        byte[] header = P2PFrameCodec.EncodeHeader(P2PMessageType.PutChunk, encrypted: true, 65536);

        Assert.Equal(12, header.Length);
        Assert.Equal((byte)'L', header[0]);
        Assert.Equal((byte)'C', header[1]);
        Assert.Equal((byte)'F', header[2]);
        Assert.Equal((byte)'2', header[3]);
        Assert.Equal((byte)P2PMessageType.PutChunk, header[4]);
        Assert.Equal(P2PProtocol.FlagEncrypted, header[5]);
        Assert.Equal(0, header[6]);
        Assert.Equal(0, header[7]);
        Assert.Equal(0x00, header[8]);
        Assert.Equal(0x01, header[9]);
        Assert.Equal(0x00, header[10]);
        Assert.Equal(0x00, header[11]);

        Assert.True(P2PFrameCodec.TryParseHeader(header, out P2PFrameHeader parsed, out _));
        Assert.Equal(P2PMessageType.PutChunk, parsed.MessageType);
        Assert.True(parsed.Encrypted);
        Assert.Equal(65536, parsed.PayloadLength);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FrameHeader_RejectsBadMagic(int index)
    {
        byte[] header = P2PFrameCodec.EncodeHeader(P2PMessageType.Hello, encrypted: false, 0);
        header[index] = (byte)'X';

        Assert.False(P2PFrameCodec.TryParseHeader(header, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void FrameHeader_RejectsReservedBitsAndOversizedPayload()
    {
        byte[] reserved = P2PFrameCodec.EncodeHeader(P2PMessageType.Hello, encrypted: false, 0);
        reserved[6] = 1;
        Assert.False(P2PFrameCodec.TryParseHeader(reserved, out _, out _));

        byte[] oversized = P2PFrameCodec.EncodeHeader(P2PMessageType.Hello, encrypted: false, 0);
        int length = P2PProtocol.MaxFramePayload + 1;
        oversized[8] = (byte)(length >> 24);
        oversized[9] = (byte)(length >> 16);
        oversized[10] = (byte)(length >> 8);
        oversized[11] = (byte)length;
        Assert.False(P2PFrameCodec.TryParseHeader(oversized, out _, out _));
    }

    [Fact]
    public async Task FrameCodec_RejectsOversizedLengthBeforeAllocating()
    {
        byte[] header = P2PFrameCodec.EncodeHeader(P2PMessageType.Hello, encrypted: false, 0);
        int length = P2PProtocol.MaxFramePayload + 1;
        header[8] = (byte)(length >> 24);
        header[9] = (byte)(length >> 16);
        header[10] = (byte)(length >> 8);
        header[11] = (byte)length;

        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<P2PProtocolException>(() =>
            P2PFrameCodec.ReadHeaderAsync(stream, CancellationToken.None));
    }

    [Fact]
    public void EncodeHeader_RejectsPayloadOverLimit()
    {
        Assert.Throws<P2PProtocolException>(() =>
            P2PFrameCodec.EncodeHeader(P2PMessageType.Hello, encrypted: false, P2PProtocol.MaxFramePayload + 1));
    }

    // ============================ AES-GCM 通道 ============================

    [Fact]
    public async Task SecureChannel_RoundTripsEncryptedFrames()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(16);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(16);
        var client = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: true);
        var server = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: false);

        byte[] chunkA = Enumerable.Range(0, 65536).Select(static i => (byte)(i % 251)).ToArray();
        byte[] chunkB = Encoding.UTF8.GetBytes("{\"ok\":true}");

        using var wire = new MemoryStream();
        await client.WriteAsync(wire, P2PMessageType.PutChunk, chunkA, CancellationToken.None);
        await client.WriteAsync(wire, P2PMessageType.ListWorkflows, chunkB, CancellationToken.None);
        wire.Position = 0;

        (P2PMessageType typeA, byte[] payloadA) = await server.ReadAsync(wire, CancellationToken.None);
        (P2PMessageType typeB, byte[] payloadB) = await server.ReadAsync(wire, CancellationToken.None);

        Assert.Equal(P2PMessageType.PutChunk, typeA);
        Assert.Equal(chunkA, payloadA);
        Assert.Equal(P2PMessageType.ListWorkflows, typeB);
        Assert.Equal(chunkB, payloadB);
        Assert.Equal(2UL, server.LastReceivedCounter);
    }

    [Fact]
    public async Task SecureChannel_RejectsTamperedFrame()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(16);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(16);
        var receiver = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: false);

        byte[] plaintext = Encoding.UTF8.GetBytes("attack at dawn");
        byte[] header = P2PFrameCodec.EncodeHeader(P2PMessageType.Auth, encrypted: true,
            P2PProtocol.NonceBytes + plaintext.Length + P2PProtocol.TagBytes);
        byte[] payload = P2PSecureChannel.EncryptPayload(
            key, clientNonce[..4], 1, plaintext, header);
        payload[^1] ^= 0xFF; // 破坏标签

        using var wire = new MemoryStream();
        wire.Write(header);
        wire.Write(payload);
        wire.Position = 0;

        P2PProtocolException error = await Assert.ThrowsAsync<P2PProtocolException>(() =>
            receiver.ReadAsync(wire, CancellationToken.None));
        Assert.Equal("auth_failed", error.Code);
    }

    [Fact]
    public async Task SecureChannel_RejectsReplayedCounter()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(16);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(16);
        var client = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: true);
        var server = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: false);

        byte[] first = await CaptureFrameAsync(client, P2PMessageType.PutChunk, "first");
        byte[] second = await CaptureFrameAsync(client, P2PMessageType.PutChunk, "second");

        using var stream = new MemoryStream();
        stream.Write(first);
        stream.Write(second);
        stream.Position = 0;

        await server.ReadAsync(stream, CancellationToken.None);
        await server.ReadAsync(stream, CancellationToken.None);

        using var replay = new MemoryStream(first);
        P2PProtocolException error = await Assert.ThrowsAsync<P2PProtocolException>(() =>
            server.ReadAsync(replay, CancellationToken.None));
        Assert.Equal("replay", error.Code);
    }

    [Fact]
    public async Task SecureChannel_RejectsPlaintextAfterAuthentication()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(16);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(16);
        var server = new P2PSecureChannel(key, clientNonce, serverNonce, isClient: false);

        using var wire = new MemoryStream();
        byte[] header = P2PFrameCodec.EncodeHeader(P2PMessageType.ListWorkflows, encrypted: false, 2);
        wire.Write(header);
        wire.Write(Encoding.UTF8.GetBytes("{}"));
        wire.Position = 0;

        P2PProtocolException error = await Assert.ThrowsAsync<P2PProtocolException>(() =>
            server.ReadAsync(wire, CancellationToken.None));
        Assert.Equal("bad_frame", error.Code);
    }

    // ============================ 传输计算 ============================

    [Fact]
    public void TransferId_MatchesProtocolFormula()
    {
        string actual = P2PTransferMath.ComputeTransferId("IMG_0001.jpg", 1234567, 1730000000000);
        string expected = ToHex(SHA256.HashData(
            Encoding.UTF8.GetBytes("IMG_0001.jpg|1234567|1730000000000")))[..32];

        Assert.Equal(expected, actual);
        Assert.Equal(32, actual.Length);
        Assert.True(P2PTransferMath.IsValidTransferId(actual));
    }

    [Fact]
    public void ChunkCount_AndExpectedLengths()
    {
        Assert.Equal(0, P2PTransferMath.ComputeChunkCount(0, 65536));
        Assert.Equal(1, P2PTransferMath.ComputeChunkCount(65536, 65536));
        Assert.Equal(2, P2PTransferMath.ComputeChunkCount(65537, 65536));
        Assert.Equal(2, P2PTransferMath.ComputeChunkCount(100000, 65536));

        Assert.Equal(65536, P2PTransferMath.GetExpectedChunkLength(0, 100000, 65536));
        Assert.Equal(34464, P2PTransferMath.GetExpectedChunkLength(1, 100000, 65536));
    }

    [Fact]
    public void Resume_TruncatesPartialChunkAndKeepsCompleteFile()
    {
        P2PResumeState partial = P2PTransferMath.ComputeResume(70000, 100000, 65536);
        Assert.Equal(65536, partial.TruncatedLength);
        Assert.Equal(1, partial.NextChunk);
        Assert.False(partial.Complete);

        P2PResumeState boundary = P2PTransferMath.ComputeResume(65536, 100000, 65536);
        Assert.Equal(65536, boundary.TruncatedLength);
        Assert.Equal(1, boundary.NextChunk);

        P2PResumeState complete = P2PTransferMath.ComputeResume(100000, 100000, 65536);
        Assert.Equal(100000, complete.TruncatedLength);
        Assert.Equal(2, complete.NextChunk);
        Assert.True(complete.Complete);

        P2PResumeState clamped = P2PTransferMath.ComputeResume(200000, 100000, 65536);
        Assert.Equal(100000, clamped.TruncatedLength);
        Assert.True(clamped.Complete);
    }

    [Fact]
    public void Crc32_MatchesKnownVector()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(0u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void ChunkCodec_RoundTripsAndRejectsCorruption()
    {
        byte[] data = Enumerable.Range(0, 1000).Select(static i => (byte)(i * 7)).ToArray();
        byte[] payload = P2PChunkCodec.Encode(3, data);

        Assert.True(P2PChunkCodec.TryDecode(
            payload, 65536, out int index, out int offset, out int length, out string? error));
        Assert.Null(error);
        Assert.Equal(3, index);
        Assert.Equal(12, offset);
        Assert.Equal(data.Length, length);
        Assert.Equal(data, payload.AsSpan(offset, length).ToArray());

        payload[20] ^= 0x5A;
        Assert.False(P2PChunkCodec.TryDecode(
            payload, 65536, out _, out _, out _, out string? crcError));
        Assert.Contains("CRC", crcError, StringComparison.OrdinalIgnoreCase);

        byte[] tooLong = P2PChunkCodec.Encode(0, new byte[100]);
        Assert.False(P2PChunkCodec.TryDecode(
            tooLong, 50, out _, out _, out _, out string? lengthError));
        Assert.False(string.IsNullOrWhiteSpace(lengthError));

        Assert.False(P2PChunkCodec.TryDecode(
            new byte[11], 65536, out _, out _, out _, out _));
    }

    // ============================ 中继首行解析 ============================

    [Theory]
    [InlineData("LCP2-RELAY abcd1234 pc", "abcd1234", "pc")]
    [InlineData("LCP2-RELAY ABCD1234 phone", "abcd1234", "phone")]
    [InlineData("LCP2-RELAY 00112233 PC\r\n", "00112233", "pc")]
    public void RelayHandshake_AcceptsValidLines(string line, string room, string role)
    {
        Assert.True(RelayHandshakeParser.TryParse(line, out string parsedRoom, out string parsedRole, out _));
        Assert.Equal(room, parsedRoom);
        Assert.Equal(role, parsedRole);
    }

    [Theory]
    [InlineData("")]
    [InlineData("LCP2-RELAY abc pc")]
    [InlineData("LCP2-RELAY abcd1234 tablet")]
    [InlineData("LCP2-RELAY abcd1234")]
    [InlineData("LCP2-RELAY abcd1234 pc extra")]
    [InlineData("lcp2-relay abcd1234 pc")]
    [InlineData("LCP2-RELAY zzzz1234 pc")]
    public void RelayHandshake_RejectsInvalidLines(string line)
    {
        Assert.False(RelayHandshakeParser.TryParse(line, out string room, out string role, out string? error));
        Assert.Equal(string.Empty, room);
        Assert.Equal(string.Empty, role);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // ============================ 工作流 id 白名单 ============================

    [Theory]
    [InlineData("portrait-enhance")]
    [InlineData("人像增强")]
    [InlineData("my_workflow.v2")]
    [InlineData("a b")]
    public void WorkflowId_AcceptsSafeNames(string id)
    {
        Assert.True(WorkflowIdRules.IsValid(id));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData(@"..\evil")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("a..b")]
    [InlineData(".hidden")]
    [InlineData("trailing.")]
    [InlineData("line\nbreak")]
    [InlineData(" leading")]
    public void WorkflowId_RejectsTraversalAndControlCharacters(string id)
    {
        Assert.False(WorkflowIdRules.IsValid(id));
    }

    [Fact]
    public void WorkflowId_ResolvesOnlyInsideWhitelistedDirectory()
    {
        using var temp = new TempDirectory();
        string workflowPath = temp.WriteFile("portrait-enhance.json", "{\"nodes\":[]}");
        string otherDir = Path.Combine(temp.Path, "other");
        Directory.CreateDirectory(otherDir);

        Assert.True(WorkflowIdRules.TryResolve(
            "portrait-enhance", [otherDir, temp.Path], out string resolved));
        Assert.Equal(Path.GetFullPath(workflowPath), Path.GetFullPath(resolved));

        Assert.False(WorkflowIdRules.TryResolve("../portrait-enhance", [temp.Path], out _));
        Assert.False(WorkflowIdRules.TryResolve("missing", [temp.Path], out _));
        Assert.False(WorkflowIdRules.TryResolve("portrait-enhance", [otherDir], out _));
    }

    // ============================ 旧记录 P2PKey 兼容 ============================

    [Fact]
    public void Settings_Normalize_DerivesLegacyP2PKeyForOldRecords()
    {
        string token = TokenHex;
        var settings = new PhoneSyncSettings
        {
            Devices =
            [
                new PairedDeviceRecord { Token = token, Name = "旧手机" },
            ],
        };

        settings.Normalize();

        Assert.Single(settings.Devices);
        string expected = P2PKeyDerivation.DeriveLegacyP2PKey(token);
        Assert.Equal(expected, settings.Devices[0].P2PKey);
        Assert.True(P2PKeyDerivation.IsValidKey(settings.Devices[0].P2PKey));
    }

    [Fact]
    public void Settings_Normalize_PreservesValidP2PKeyAndReplacesBrokenOne()
    {
        string valid = P2PKeyDerivation.NewKeyHex();
        var settings = new PhoneSyncSettings
        {
            Devices =
            [
                new PairedDeviceRecord { Token = TokenHex, Name = "新手机", P2PKey = valid.ToUpperInvariant() },
                new PairedDeviceRecord
                {
                    Token = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                    Name = "损坏手机",
                    P2PKey = "not-a-key",
                },
            ],
        };

        settings.Normalize();

        Assert.Equal(valid, settings.Devices.Single(static d => d.Name == "新手机").P2PKey);
        Assert.True(P2PKeyDerivation.IsValidKey(
            settings.Devices.Single(static d => d.Name == "损坏手机").P2PKey));
    }

    [Fact]
    public void Settings_RoundTrip_PersistsP2PKeyAndRelay()
    {
        using var temp = new TempDirectory();
        string path = Path.Combine(temp.Path, "phone-sync.json");
        var store = new PhoneSyncSettingsStore(path);
        string p2pKey = P2PKeyDerivation.NewKeyHex();

        Assert.True(store.Save(new PhoneSyncSettings
        {
            Devices =
            [
                new PairedDeviceRecord
                {
                    Token = TokenHex,
                    Name = "测试手机",
                    PairedAt = DateTimeOffset.UtcNow,
                    P2PKey = p2pKey,
                },
            ],
            RelayEnabled = true,
            RelayHost = "relay.example.com",
            RelayPort = 50000,
            RelayRoom = "00ff00ff",
        }));

        PhoneSyncSettings loaded = new PhoneSyncSettingsStore(path).Load();

        Assert.Equal(p2pKey, loaded.Devices[0].P2PKey);
        Assert.True(loaded.RelayEnabled);
        Assert.Equal("relay.example.com", loaded.RelayHost);
        Assert.Equal(50000, loaded.RelayPort);
        Assert.Equal("00ff00ff", loaded.RelayRoom);
    }

    // ============================ BLE 票据 ============================

    [Fact]
    public void BleTicket_IsSixteenHex_ExpiresAfterTenMinutes_AndIsOneTime()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
        var manager = new BlePairingTicketManager(() => clock.Now);

        string first = manager.CurrentTicket;
        Assert.True(BlePairingTicketManager.IsWellFormed(first));
        Assert.Equal(16, first.Length);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(10), manager.ExpiresAt);

        Assert.False(manager.TryConsume(new string('0', 16)));
        Assert.True(manager.TryConsume(first));
        Assert.False(manager.TryConsume(first));

        string second = manager.CurrentTicket;
        Assert.NotEqual(first, second);
        Assert.True(BlePairingTicketManager.IsWellFormed(second));

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.True(manager.EnsureFresh());
        string third = manager.CurrentTicket;
        Assert.NotEqual(second, third);
        Assert.False(manager.TryConsume(second));
    }

    // ============================ 辅助 ============================

    private static async Task<byte[]> CaptureFrameAsync(
        P2PSecureChannel channel,
        P2PMessageType type,
        string text)
    {
        using var stream = new MemoryStream();
        await channel.WriteAsync(stream, type, Encoding.UTF8.GetBytes(text), CancellationToken.None);
        return stream.ToArray();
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

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private sealed class FakeClock
    {
        public FakeClock(DateTimeOffset now)
        {
            Now = now;
        }

        public DateTimeOffset Now { get; private set; }

        public void Advance(TimeSpan delta)
        {
            Now += delta;
        }
    }
}
