using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.PhoneSync;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>P2P v3 纯逻辑与回环测试：LCU2 编解码、信令加密、可靠 UDP 大文件传输。</summary>
public sealed class P2PUdpTests
{
    [Fact]
    public void UdpPacket_RoundTripsAndRejectsBadMagic()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello lcu2");
        byte[] packet = P2PUdpProtocol.Encode(
            P2PUdpProtocol.TypeData, 0x1234, 42, 7, payload);
        Assert.True(P2PUdpProtocol.TryParse(packet, out UdpDatagram parsed));
        Assert.Equal(P2PUdpProtocol.TypeData, parsed.Type);
        Assert.Equal((ushort)0x1234, parsed.ConnectionId);
        Assert.Equal(42u, parsed.Seq);
        Assert.Equal(7u, parsed.Ack);
        Assert.Equal(payload, parsed.Payload);

        packet[0] = 0;
        Assert.False(P2PUdpProtocol.TryParse(packet, out _));
    }

    [Fact]
    public void SignalCrypto_RoundTripsAndBindsTopic()
    {
        const string p2pKey =
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string topic = "lumacraft/p2p/v3/0123456789abcdef0123456789abcdef";
        const string json = "{\"v\":3,\"role\":\"phone\",\"candidates\":[]}";
        byte[] key = P2PSignalCrypto.DeriveSignalKey(p2pKey);
        string cipher = P2PSignalCrypto.EncryptSignal(key, topic, json);
        Assert.True(P2PSignalCrypto.TryDecryptSignal(key, topic, cipher, out string plain));
        Assert.Equal(json, plain);

        // 换主题不能解密（AAD 绑定）。
        Assert.False(P2PSignalCrypto.TryDecryptSignal(
            key, "lumacraft/p2p/v3/ffffffffffffffffffffffffffffffff", cipher, out _));

        // 篡改密文必须失败。
        byte[] raw = Convert.FromBase64String(cipher);
        raw[^1] ^= 0xFF;
        Assert.False(P2PSignalCrypto.TryDecryptSignal(
            key, topic, Convert.ToBase64String(raw), out _));
    }

    [Fact]
    public async Task ReliableUdpStream_TransfersOneMegabyteOverLoopback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverSocket = new Socket(
            AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var clientSocket = new Socket(
            AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        serverSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        clientSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEndPoint = (IPEndPoint)serverSocket.LocalEndPoint!;

        await using var serverDispatcher = new UdpConnectionDispatcher(serverSocket);
        await using var clientDispatcher = new UdpConnectionDispatcher(clientSocket);

        byte[] payload = RandomNumberGenerator.GetBytes(1024 * 1024);
        string expectedHash = Convert.ToHexString(SHA256.HashData(payload));
        var received = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        serverDispatcher.Accepted += async (_, stream) =>
        {
            try
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, timeout.Token);
                received.TrySetResult(Convert.ToHexString(SHA256.HashData(buffer.ToArray())));
            }
            catch (Exception ex)
            {
                received.TrySetException(ex);
            }
        };

        await using ReliableUdpStream client = await clientDispatcher.ConnectAsync(
            serverEndPoint, TimeSpan.FromSeconds(5), timeout.Token);
        await client.WriteAsync(payload, timeout.Token);
        await client.DisposeAsync();
        string actualHash = await received.Task.WaitAsync(timeout.Token);
        Assert.Equal(expectedHash, actualHash);
    }

    [Fact]
    public void SignalJson_MatchesCrossPlatformCamelCaseShape()
    {
        const string json = """
            {"v":3,"role":"phone","deviceId":"0123456789abcdef0123456789abcdef",
             "session":"00112233445566778899aabbccddeeff","ts":1799999999999,
             "candidates":[{"ip":"203.0.113.7","port":54321,"kind":"stun"}]}
            """;
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };
        P2PSignalMessage? message = JsonSerializer.Deserialize<P2PSignalMessage>(json, options);
        Assert.NotNull(message);
        Assert.Equal(3, message!.V);
        Assert.Equal("phone", message.Role);
        Assert.Equal("0123456789abcdef0123456789abcdef", message.DeviceId);
        Assert.Equal(1799999999999L, message.Ts);
        P2PCandidate candidate = Assert.Single(message.Candidates);
        Assert.Equal("203.0.113.7", candidate.Ip);
        Assert.Equal(54321, candidate.Port);
        Assert.Equal("stun", candidate.Kind);
    }

    [Fact]
    public void StunMappedAddressParsing_IsNotExposedButConstantsAreStable()
    {
        // 解析函数是私有的；这里锁定协议常量，防止跨端改动。
        Assert.Equal(20, P2PUdpProtocol.HeaderBytes);
        Assert.Equal(1180, P2PUdpProtocol.MaxPayload);
        Assert.Equal(0x4C435532u, P2PUdpProtocol.Magic);
        Assert.Equal(6, StunClient.DefaultServers.Length);
    }
}
