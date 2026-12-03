using System.Security.Cryptography;
using LumaCraft.Core.PhoneSync;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>
/// LCT1 公共 MQTT 小文件中继：帧编解码、篡改拒绝、双向可靠流与丢包重传。
/// 不依赖真实 broker，用内存链路模拟两个方向的 PUBLISH。
/// </summary>
public sealed class MqttTunnelTests
{
    private const string P2PKeyHex =
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private const string DeviceId = "00112233445566778899aabbccddeeff";

    [Fact]
    public void Frame_RoundTrips_AndRejectsTampering()
    {
        byte[] key = MqttTunnelProtocol.DeriveKey(P2PKeyHex);
        string topic = MqttTunnelProtocol.UpTopic(DeviceId);
        byte[] payload = RandomNumberGenerator.GetBytes(1024);

        byte[] frame = MqttTunnelProtocol.EncodeFrame(
            key, topic, MqttTunnelProtocol.TypeData, 7, 42, 99, payload);
        Assert.True(MqttTunnelProtocol.TryDecodeFrame(key, topic, frame, out MqttTunnelFrame decoded));
        Assert.Equal(MqttTunnelProtocol.TypeData, decoded.Type);
        Assert.Equal(7u, decoded.Session);
        Assert.Equal(42u, decoded.Seq);
        Assert.Equal(99u, decoded.Ack);
        Assert.Equal(payload, decoded.Payload);

        // 换密钥必须失败。
        byte[] otherKey = MqttTunnelProtocol.DeriveKey(
            "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100");
        Assert.False(MqttTunnelProtocol.TryDecodeFrame(otherKey, topic, frame, out _));

        // 篡改任意密文字节必须失败。
        frame[20] ^= 0x5A;
        Assert.False(MqttTunnelProtocol.TryDecodeFrame(key, topic, frame, out _));
    }

    [Fact]
    public void Capabilities_NegotiateAndClamp()
    {
        byte[] proposal = MqttTunnelProtocol.EncodeCapabilities(32 * 1024, 16);
        Assert.True(MqttTunnelProtocol.TryNegotiate(proposal, out int chunk, out int window));
        Assert.Equal(32 * 1024, chunk);
        Assert.Equal(16, window);

        // 空 payload 是旧版客户端：回落到 4 KiB / 8 帧。
        Assert.False(MqttTunnelProtocol.TryNegotiate([], out chunk, out window));
        Assert.Equal(MqttTunnelProtocol.DefaultChunkSize, chunk);
        Assert.Equal(MqttTunnelProtocol.DefaultWindowFrames, window);

        // 越界值必须被夹紧到协议范围。
        byte[] extreme = MqttTunnelProtocol.EncodeCapabilities(1024 * 1024, 999);
        Assert.True(MqttTunnelProtocol.TryNegotiate(extreme, out chunk, out window));
        Assert.Equal(MqttTunnelProtocol.MaxChunkSize, chunk);
        Assert.Equal(MqttTunnelProtocol.MaxWindowFrames, window);
    }

    [Fact]
    public void Topics_AreStableAndDirectional()
    {
        Assert.Equal(
            "lumacraft/p2p/v3/00112233445566778899aabbccddeeff/lct1/up",
            MqttTunnelProtocol.UpTopic(DeviceId.ToUpperInvariant()));
        Assert.Equal(
            "lumacraft/p2p/v3/00112233445566778899aabbccddeeff/lct1/down",
            MqttTunnelProtocol.DownTopic(DeviceId));
    }

    [Fact]
    public async Task Stream_TransfersBothDirections()
    {
        byte[] key = MqttTunnelProtocol.DeriveKey(P2PKeyHex);
        const uint session = 0x12345678;
        var phoneLink = new MemoryLink(key);
        var pcLink = new MemoryLink(key);

        await using var phone = new MqttTunnelStream(
            phoneLink,
            MqttTunnelProtocol.UpTopic(DeviceId),
            MqttTunnelProtocol.DownTopic(DeviceId),
            key,
            session);
        await using var pc = new MqttTunnelStream(
            pcLink,
            MqttTunnelProtocol.DownTopic(DeviceId),
            MqttTunnelProtocol.UpTopic(DeviceId),
            key,
            session);
        phoneLink.Peer = pc;
        pcLink.Peer = phone;

        byte[] upload = RandomNumberGenerator.GetBytes(96 * 1024);
        byte[] download = RandomNumberGenerator.GetBytes(40 * 1024);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task write = phone.WriteAsync(upload, timeout.Token).AsTask();
        byte[] received = new byte[upload.Length];
        await pc.ReadExactlyAsync(received, timeout.Token);
        await write;
        Assert.Equal(upload, received);

        Task reply = pc.WriteAsync(download, timeout.Token).AsTask();
        byte[] replyReceived = new byte[download.Length];
        await phone.ReadExactlyAsync(replyReceived, timeout.Token);
        await reply;
        Assert.Equal(download, replyReceived);
    }

    [Fact]
    public async Task Stream_TransfersNegotiatedLargeChunks()
    {
        byte[] key = MqttTunnelProtocol.DeriveKey(P2PKeyHex);
        const uint session = 0x0BADF00D;
        var phoneLink = new MemoryLink(key);
        var pcLink = new MemoryLink(key);

        // 协商后的 32 KiB × 16 帧：验证跨越多个窗口的大块传输。
        await using var phone = new MqttTunnelStream(
            phoneLink,
            MqttTunnelProtocol.UpTopic(DeviceId),
            MqttTunnelProtocol.DownTopic(DeviceId),
            key,
            session,
            chunkSize: 32 * 1024,
            windowFrames: 16);
        await using var pc = new MqttTunnelStream(
            pcLink,
            MqttTunnelProtocol.DownTopic(DeviceId),
            MqttTunnelProtocol.UpTopic(DeviceId),
            key,
            session,
            chunkSize: 32 * 1024,
            windowFrames: 16);
        phoneLink.Peer = pc;
        pcLink.Peer = phone;

        byte[] payload = RandomNumberGenerator.GetBytes(320 * 1024);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task write = phone.WriteAsync(payload, timeout.Token).AsTask();
        byte[] received = new byte[payload.Length];
        await pc.ReadExactlyAsync(received, timeout.Token);
        await write;
        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task Stream_RetransmitsDroppedDataFrames()
    {
        byte[] key = MqttTunnelProtocol.DeriveKey(P2PKeyHex);
        const uint session = 0x0BADF00D;
        var phoneLink = new MemoryLink(key)
        {
            DropDataFrames = 2,
        };
        var pcLink = new MemoryLink(key);

        await using var phone = new MqttTunnelStream(
            phoneLink,
            MqttTunnelProtocol.UpTopic(DeviceId),
            MqttTunnelProtocol.DownTopic(DeviceId),
            key,
            session);
        await using var pc = new MqttTunnelStream(
            pcLink,
            MqttTunnelProtocol.DownTopic(DeviceId),
            MqttTunnelProtocol.UpTopic(DeviceId),
            key,
            session);
        phoneLink.Peer = pc;
        pcLink.Peer = phone;

        byte[] payload = RandomNumberGenerator.GetBytes(9 * 1024);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task write = phone.WriteAsync(payload, timeout.Token).AsTask();
        byte[] received = new byte[payload.Length];
        await pc.ReadExactlyAsync(received, timeout.Token);
        await write;
        Assert.Equal(payload, received);
        Assert.True(phoneLink.DroppedData >= 2);
    }

    /// <summary>内存 PUBLISH 链路：按主题解码后直接投递给对端。</summary>
    private sealed class MemoryLink : IMqttTunnelPublisher
    {
        private readonly byte[] _key;

        public MemoryLink(byte[] key)
        {
            _key = key;
        }

        public MqttTunnelStream? Peer { get; set; }

        public int DropDataFrames { get; set; }

        public int DroppedData { get; private set; }

        public Task PublishAsync(
            string topic,
            byte[] payload,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MqttTunnelProtocol.TryDecodeFrame(_key, topic, payload, out MqttTunnelFrame frame))
            {
                return Task.CompletedTask;
            }

            if (frame.Type == MqttTunnelProtocol.TypeData && DropDataFrames > 0)
            {
                DropDataFrames--;
                DroppedData++;
                return Task.CompletedTask;
            }

            Peer?.HandleFrame(frame);
            return Task.CompletedTask;
        }
    }
}
