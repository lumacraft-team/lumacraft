using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.PhoneSync;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>
/// P2P v2 环回集成测试：真实配对 → LCP2 握手 → AES-GCM 会话 → 分片上传 / 断点续传，
/// 以及中继服务双端配对转发。全部绑定 127.0.0.1 的临时端口。
/// </summary>
public sealed class P2PIntegrationTests
{
    [Fact]
    public async Task P2PServer_PairThenHandshakeListWorkflowsAndUpload()
    {
        using var temp = new TempDirectory();
        string syncDirectory = Path.Combine(temp.Path, "sync");
        using var server = CreateServer(temp, syncDirectory);
        Assert.True(server.Start(out string? warning), warning);

        PhoneSyncSnapshot snapshot = server.GetSnapshot();
        (string p2pKey, int p2pPort) = await PairAsync(snapshot.HttpPort, "P2P 测试机");
        Assert.True(p2pPort > 0);

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, p2pPort);
        using NetworkStream stream = client.GetStream();
        P2PSecureChannel channel = await HandshakeAsync(stream, p2pKey, "P2P 测试机");

        // LIST_WORKFLOWS：未注入处理宿主时返回空列表。
        await channel.WriteAsync(stream, P2PMessageType.ListWorkflows, Utf8("{}"), CancellationToken.None);
        (P2PMessageType workflowsType, byte[] workflowsPayload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Workflows, workflowsType);
        using (JsonDocument workflows = JsonDocument.Parse(workflowsPayload))
        {
            Assert.Empty(workflows.RootElement.GetProperty("workflows").EnumerateArray());
        }

        // 两片上传（65536 + 34464）。
        byte[] payload = CreatePayload(100_000);
        const string fileName = "手机 照片.jpg";
        long lastModified = 1730000000000;
        string transferId = P2PTransferMath.ComputeTransferId(fileName, payload.Length, lastModified);
        string sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        await SendPutBeginAsync(channel, stream, transferId, fileName, payload.Length, sha256, lastModified);
        (P2PMessageType ackType, byte[] ackPayload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Ack, ackType);
        using (JsonDocument ack = JsonDocument.Parse(ackPayload))
        {
            Assert.Equal(0, ack.RootElement.GetProperty("nextChunk").GetInt32());
            Assert.False(ack.RootElement.GetProperty("complete").GetBoolean());
        }

        await channel.WriteAsync(stream, P2PMessageType.PutChunk,
            P2PChunkCodec.Encode(0, payload.AsSpan(0, 65536)), CancellationToken.None);
        await channel.WriteAsync(stream, P2PMessageType.PutChunk,
            P2PChunkCodec.Encode(1, payload.AsSpan(65536)), CancellationToken.None);
        await channel.WriteAsync(stream, P2PMessageType.PutEnd,
            Utf8(JsonSerializer.Serialize(new { transferId })), CancellationToken.None);

        JsonDocument finalAck = await ReadAckUntilCompleteAsync(channel, stream);
        using (finalAck)
        {
            Assert.True(finalAck.RootElement.GetProperty("complete").GetBoolean());
            Assert.Equal(payload.Length, finalAck.RootElement.GetProperty("receivedBytes").GetInt64());
            string saved = finalAck.RootElement.GetProperty("saved").GetString()!;
            Assert.Equal(fileName, saved);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(syncDirectory, saved)));
        }
    }

    [Fact]
    public async Task P2PServer_ResumesTruncatedPartFile()
    {
        using var temp = new TempDirectory();
        string syncDirectory = Path.Combine(temp.Path, "sync");
        using var server = CreateServer(temp, syncDirectory);
        Assert.True(server.Start(out _), "server start");

        PhoneSyncSnapshot snapshot = server.GetSnapshot();
        (string p2pKey, int p2pPort) = await PairAsync(snapshot.HttpPort, "续传测试机");

        byte[] payload = CreatePayload(100_000);
        const string fileName = "resume.jpg";
        long lastModified = 1730000001000;
        string transferId = P2PTransferMath.ComputeTransferId(fileName, payload.Length, lastModified);
        string sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        // 模拟上一次连接在第二个分片中途断开：.part 70000 字节（半个分片）。
        string partDirectory = Path.Combine(syncDirectory, ".lumacraft-part");
        Directory.CreateDirectory(partDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(partDirectory, transferId + ".part"), payload.AsSpan(0, 70_000).ToArray());
        await File.WriteAllTextAsync(
            Path.Combine(partDirectory, transferId + ".json"),
            JsonSerializer.Serialize(new
            {
                transferId,
                fileName,
                size = payload.Length,
                sha256,
                chunkSize = 65536,
                workflowId = (string?)null,
                lastModifiedMs = lastModified,
            }));

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, p2pPort);
        using NetworkStream stream = client.GetStream();
        P2PSecureChannel channel = await HandshakeAsync(stream, p2pKey, "续传测试机");

        await SendPutBeginAsync(channel, stream, transferId, fileName, payload.Length, sha256, lastModified);
        (P2PMessageType ackType, byte[] ackPayload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Ack, ackType);
        using (JsonDocument ack = JsonDocument.Parse(ackPayload))
        {
            Assert.Equal(1, ack.RootElement.GetProperty("nextChunk").GetInt32());
            Assert.Equal(65536, ack.RootElement.GetProperty("receivedBytes").GetInt64());
            Assert.False(ack.RootElement.GetProperty("complete").GetBoolean());
        }

        // 服务端已把 .part 截断到 65536，客户端从第 1 片重传剩余 34464 字节。
        await channel.WriteAsync(stream, P2PMessageType.PutChunk,
            P2PChunkCodec.Encode(1, payload.AsSpan(65536)), CancellationToken.None);
        await channel.WriteAsync(stream, P2PMessageType.PutEnd,
            Utf8(JsonSerializer.Serialize(new { transferId })), CancellationToken.None);

        JsonDocument finalAck = await ReadAckUntilCompleteAsync(channel, stream);
        using (finalAck)
        {
            Assert.True(finalAck.RootElement.GetProperty("complete").GetBoolean());
            string saved = finalAck.RootElement.GetProperty("saved").GetString()!;
            Assert.Equal(fileName, saved);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(syncDirectory, saved)));
        }
    }

    [Fact]
    public async Task Pairing_OldRequestWithoutClientKeyReturnsLegacyP2PKey()
    {
        using var temp = new TempDirectory();
        using var server = CreateServer(temp, Path.Combine(temp.Path, "sync"));
        Assert.True(server.Start(out _), "server start");

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.GetSnapshot().HttpPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var content = new StringContent(
            JsonSerializer.Serialize(new { code = "123456", device = "老客户端" }),
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage response = await http.PostAsync("/api/pair", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string token = document.RootElement.GetProperty("token").GetString()!;
        string p2pKey = document.RootElement.GetProperty("p2pKey").GetString()!;
        Assert.Equal(P2PKeyDerivation.DeriveLegacyP2PKey(token), p2pKey);
        Assert.True(document.RootElement.GetProperty("p2pPort").GetInt32() > 0);
        Assert.True(document.RootElement.TryGetProperty("p2pHosts", out JsonElement hosts));
        Assert.Contains(
            hosts.EnumerateArray(),
            element => element.GetString() == IPAddress.Loopback.ToString());
        Assert.True(document.RootElement.TryGetProperty("relay", out JsonElement relay));
        Assert.Equal(string.Empty, relay.GetProperty("host").GetString());
    }

    [Fact]
    public async Task Pairing_DeviceIdIsolatesSameNameDevicesAndRotatesKeys()
    {
        using var temp = new TempDirectory();
        string settingsPath = Path.Combine(temp.Path, "phone-sync.json");
        using var server = CreateServer(temp, Path.Combine(temp.Path, "sync"));
        Assert.True(server.Start(out string? warning), warning);
        int httpPort = server.GetSnapshot().HttpPort;

        string deviceIdA = P2PKeyDerivation.NewNonceHex();
        string deviceIdB = P2PKeyDerivation.NewNonceHex();
        (string tokenA1, string keyA1) = await PairDeviceAsync(httpPort, "同名手机", deviceIdA);
        (string tokenB, string keyB) = await PairDeviceAsync(httpPort, "同名手机", deviceIdB);

        var store = new PhoneSyncSettingsStore(settingsPath);
        PhoneSyncSettings settings = store.Load();
        Assert.Equal(2, settings.Devices.Count);
        Assert.Equal(2, settings.Devices.Select(device => device.Token).Distinct().Count());
        Assert.Equal(2, settings.Devices.Select(device => device.P2PKey).Distinct().Count());
        Assert.Contains(settings.Devices, device => device.DeviceId == deviceIdA);
        Assert.Contains(settings.Devices, device => device.DeviceId == deviceIdB);

        // 同一设备重配对：只更新该设备，且 token/p2pKey 都重新生成。
        (string tokenA2, string keyA2) = await PairDeviceAsync(httpPort, "同名手机", deviceIdA);
        Assert.NotEqual(tokenA1, tokenA2);
        Assert.NotEqual(keyA1, keyA2);
        settings = store.Load();
        Assert.Equal(2, settings.Devices.Count);
        PairedDeviceRecord recordA = settings.Devices.Single(device => device.DeviceId == deviceIdA);
        PairedDeviceRecord recordB = settings.Devices.Single(device => device.DeviceId == deviceIdB);
        Assert.Equal(tokenA2, recordA.Token);
        Assert.Equal(keyA2, recordA.P2PKey);
        Assert.Equal(tokenB, recordB.Token);
        Assert.Equal(keyB, recordB.P2PKey);

        // 取消配对删除该设备的 token/p2pKey，不影响另一台同名设备。
        Assert.True(server.RemoveDevice(tokenA2));
        settings = store.Load();
        Assert.Single(settings.Devices);
        Assert.Equal(deviceIdB, settings.Devices[0].DeviceId);
    }

    private static async Task<(string Token, string P2PKey)> PairDeviceAsync(
        int httpPort, string device, string? deviceId)
    {
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{httpPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        var payload = new Dictionary<string, object?>
        {
            ["code"] = "123456",
            ["device"] = device,
            ["clientKey"] = P2PKeyDerivation.NewKeyHex(),
        };
        if (deviceId is not null)
        {
            payload["deviceId"] = deviceId;
        }

        using var content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage response = await http.PostAsync("/api/pair", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string token = document.RootElement.GetProperty("token").GetString()!;
        string p2pKey = document.RootElement.GetProperty("p2pKey").GetString()!;
        Assert.True(P2PKeyDerivation.IsValidKey(p2pKey));
        return (token, p2pKey);
    }

    [Fact]
    public async Task Pairing_BleTicketIsOneTime()
    {
        using var temp = new TempDirectory();
        using var server = CreateServer(temp, Path.Combine(temp.Path, "sync"));
        Assert.True(server.Start(out _), "server start");

        string ticket = server.GetSnapshot().P2P.BleTicket;
        Assert.True(BlePairingTicketManager.IsWellFormed(ticket));

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.GetSnapshot().HttpPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };

        using (var content = new StringContent(
                   JsonSerializer.Serialize(new { device = "蓝牙手机", bleTicket = ticket }),
                   Encoding.UTF8,
                   "application/json"))
        using (HttpResponseMessage response = await http.PostAsync("/api/pair", content))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(PairingToken.IsWellFormed(document.RootElement.GetProperty("token").GetString()));
            Assert.True(P2PKeyDerivation.IsValidKey(
                document.RootElement.GetProperty("p2pKey").GetString()));
        }

        // 同一票据第二次使用必须失败（一次性）。
        using (var content = new StringContent(
                   JsonSerializer.Serialize(new { device = "蓝牙手机", bleTicket = ticket }),
                   Encoding.UTF8,
                   "application/json"))
        using (HttpResponseMessage response = await http.PostAsync("/api/pair", content))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("invalid_ticket", document.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task P2PServer_ProcessesWorkflowAndReturnsResultChunks()
    {
        using var temp = new TempDirectory();
        string syncDirectory = Path.Combine(temp.Path, "sync");
        using var server = CreateServer(temp, syncDirectory);

        byte[] resultBytes = CreatePayload(70_000);
        var host = new FakeProcessingHost("结果 照片_pc.jpg", resultBytes);
        server.ProcessingHost = host;

        Assert.True(server.Start(out _), "server start");
        PhoneSyncSnapshot snapshot = server.GetSnapshot();
        (string p2pKey, int p2pPort) = await PairAsync(snapshot.HttpPort, "处理测试机");

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, p2pPort);
        using NetworkStream stream = client.GetStream();
        P2PSecureChannel channel = await HandshakeAsync(stream, p2pKey, "处理测试机");

        await channel.WriteAsync(stream, P2PMessageType.ListWorkflows, Utf8("{}"), CancellationToken.None);
        (P2PMessageType listType, byte[] listPayload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Workflows, listType);
        using (JsonDocument workflows = JsonDocument.Parse(listPayload))
        {
            JsonElement item = Assert.Single(workflows.RootElement.GetProperty("workflows").EnumerateArray());
            Assert.Equal("fake-flow", item.GetProperty("id").GetString());
        }

        byte[] image = CreatePayload(1000);
        string transferId = P2PTransferMath.ComputeTransferId("input.jpg", image.Length, 42);
        string imageSha = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
        byte[] begin = Utf8(JsonSerializer.Serialize(new
        {
            transferId,
            fileName = "input.jpg",
            size = image.Length,
            sha256 = imageSha,
            chunkSize = P2PProtocol.ChunkSize,
            workflowId = "fake-flow",
            returnResult = true,
            lastModifiedMs = 42,
        }));
        await channel.WriteAsync(stream, P2PMessageType.PutBegin, begin, CancellationToken.None);
        (P2PMessageType beginAckType, byte[] beginAckPayload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Ack, beginAckType);
        using (JsonDocument beginAck = JsonDocument.Parse(beginAckPayload))
        {
            Assert.Equal(0, beginAck.RootElement.GetProperty("nextChunk").GetInt32());
        }

        await channel.WriteAsync(stream, P2PMessageType.PutChunk,
            P2PChunkCodec.Encode(0, image), CancellationToken.None);
        await channel.WriteAsync(stream, P2PMessageType.PutEnd,
            Utf8(JsonSerializer.Serialize(new { transferId })), CancellationToken.None);

        string? jobId = null;
        string? resultSha = null;
        long resultSize = 0;
        string? resultName = null;
        int resultChunkSize = 0;
        int nextIndex = 0;
        using var received = new MemoryStream();

        for (int frame = 0; frame < 40; frame++)
        {
            (P2PMessageType type, byte[] payload) = await ReadEncryptedAsync(channel, stream);
            switch (type)
            {
                case P2PMessageType.Ack:
                    break;
                case P2PMessageType.JobAccepted:
                    using (JsonDocument accepted = JsonDocument.Parse(payload))
                    {
                        jobId = accepted.RootElement.GetProperty("jobId").GetString();
                        Assert.False(string.IsNullOrWhiteSpace(jobId));
                    }

                    break;
                case P2PMessageType.JobProgress:
                    break;
                case P2PMessageType.ResultBegin:
                    using (JsonDocument beginDoc = JsonDocument.Parse(payload))
                    {
                        resultName = beginDoc.RootElement.GetProperty("fileName").GetString();
                        resultSize = beginDoc.RootElement.GetProperty("size").GetInt64();
                        resultSha = beginDoc.RootElement.GetProperty("sha256").GetString();
                        resultChunkSize = beginDoc.RootElement.GetProperty("chunkSize").GetInt32();
                    }

                    break;
                case P2PMessageType.ResultChunk:
                    Assert.True(P2PChunkCodec.TryDecode(
                        payload, resultChunkSize, out int index, out int offset, out int length, out string? error),
                        error);
                    Assert.Equal(nextIndex, index);
                    await received.WriteAsync(payload.AsMemory(offset, length));
                    nextIndex++;
                    break;
                case P2PMessageType.ResultEnd:
                    goto ResultDone;
                case P2PMessageType.JobError:
                case P2PMessageType.Error:
                    throw new InvalidOperationException(
                        $"服务端返回错误：{Encoding.UTF8.GetString(payload)}");
            }
        }

    ResultDone:
        Assert.Equal(resultBytes.Length, resultSize);
        Assert.Equal(resultBytes.Length, received.Length);
        Assert.Equal(resultBytes, received.ToArray());
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant(),
            resultSha);
        Assert.Equal("结果 照片_pc.jpg", resultName);
        Assert.False(string.IsNullOrWhiteSpace(jobId));
    }

    [Fact]
    public async Task RelayClientMode_ServesLcp2OverRelay()
    {
        using var temp = new TempDirectory();
        using var relay = new P2PRelayServer(new P2PRelayServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = 0,
            RoomWaitTimeout = TimeSpan.FromSeconds(15),
        });
        Assert.True(relay.Start(out string? relayError), relayError);

        string syncDirectory = Path.Combine(temp.Path, "sync");
        using var server = CreateServer(temp, syncDirectory);
        Assert.True(
            server.TrySetRelaySettings(true, "127.0.0.1", relay.Port, "a1b2c3d4", out string? settingsError),
            settingsError);
        Assert.True(server.Start(out _), "server start");

        PhoneSyncSnapshot snapshot = server.GetSnapshot();
        (string p2pKey, _) = await PairAsync(snapshot.HttpPort, "中继手机");
        Assert.True(snapshot.P2P.RelayEnabled);

        using var phone = new TcpClient(AddressFamily.InterNetwork);
        await phone.ConnectAsync(IPAddress.Loopback, relay.Port);
        using NetworkStream stream = phone.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("LCP2-RELAY a1b2c3d4 phone\n"));
        await stream.FlushAsync();
        await ReadRelayUntilOkAsync(stream);

        P2PSecureChannel channel = await HandshakeAsync(stream, p2pKey, "中继手机");
        await channel.WriteAsync(stream, P2PMessageType.ListWorkflows, Utf8("{}"), CancellationToken.None);
        (P2PMessageType type, byte[] payload) = await ReadEncryptedAsync(channel, stream);
        Assert.Equal(P2PMessageType.Workflows, type);
        using JsonDocument workflows = JsonDocument.Parse(payload);
        Assert.Empty(workflows.RootElement.GetProperty("workflows").EnumerateArray());
    }

    [Fact]
    public async Task RelayServer_PairsTwoClientsAndForwardsBytes()
    {
        using var relay = new P2PRelayServer(new P2PRelayServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = 0,
            RoomWaitTimeout = TimeSpan.FromSeconds(10),
        });
        Assert.True(relay.Start(out string? error), error);
        Assert.True(relay.Port > 0);

        using var phone = new TcpClient(AddressFamily.InterNetwork);
        await phone.ConnectAsync(IPAddress.Loopback, relay.Port);
        using NetworkStream phoneStream = phone.GetStream();
        await phoneStream.WriteAsync(Encoding.ASCII.GetBytes("LCP2-RELAY a1b2c3d4 phone\n"));
        await phoneStream.FlushAsync();
        Assert.Equal("LCP2-RELAY WAIT", await ReadAsciiLineAsync(phoneStream));

        using var pc = new TcpClient(AddressFamily.InterNetwork);
        await pc.ConnectAsync(IPAddress.Loopback, relay.Port);
        using NetworkStream pcStream = pc.GetStream();
        await pcStream.WriteAsync(Encoding.ASCII.GetBytes("LCP2-RELAY a1b2c3d4 pc\n"));
        await pcStream.FlushAsync();

        Assert.Equal("LCP2-RELAY OK", await ReadAsciiLineAsync(pcStream));
        Assert.Equal("LCP2-RELAY OK", await ReadAsciiLineAsync(phoneStream));

        byte[] phoneMessage = Encoding.UTF8.GetBytes("hello-from-phone");
        await phoneStream.WriteAsync(phoneMessage);
        await phoneStream.FlushAsync();
        Assert.Equal(phoneMessage, await ReadExactAsync(pcStream, phoneMessage.Length));

        byte[] pcMessage = Encoding.UTF8.GetBytes("hello-from-pc!!");
        await pcStream.WriteAsync(pcMessage);
        await pcStream.FlushAsync();
        Assert.Equal(pcMessage, await ReadExactAsync(phoneStream, pcMessage.Length));
    }

    // ============================ 辅助 ============================

    private sealed class FakeProcessingHost : IPhoneProcessingHost
    {
        private readonly string _resultFileName;
        private readonly byte[] _resultBytes;

        public FakeProcessingHost(string resultFileName, byte[] resultBytes)
        {
            _resultFileName = resultFileName;
            _resultBytes = resultBytes;
        }

        public IReadOnlyList<PhoneWorkflowInfo> ListWorkflows()
        {
            return [new PhoneWorkflowInfo("fake-flow", "测试工作流", "集成测试用")];
        }

        public async Task<PhoneProcessingResult> ProcessAsync(
            PhoneProcessingRequest request,
            IProgress<PhoneProcessingProgress>? progress,
            CancellationToken cancellationToken)
        {
            progress?.Report(new PhoneProcessingProgress(request.JobId, 50, "处理中"));
            string path = Path.Combine(request.OutputDirectory, _resultFileName);
            await File.WriteAllBytesAsync(path, _resultBytes, cancellationToken);
            string sha = Convert.ToHexString(SHA256.HashData(_resultBytes)).ToLowerInvariant();
            return new PhoneProcessingResult(
                request.JobId, path, _resultFileName, _resultBytes.Length, sha);
        }
    }

    private static PhoneSyncServer CreateServer(TempDirectory temp, string syncDirectory)
    {
        var store = new PhoneSyncSettingsStore(Path.Combine(temp.Path, "phone-sync.json"));
        Assert.True(store.Save(new PhoneSyncSettings
        {
            ServerName = "P2P-TEST-PC",
            SyncDirectory = syncDirectory,
            PairingCode = "123456",
            PairingCodeIssuedAt = DateTimeOffset.UtcNow,
        }));

        return new PhoneSyncServer(store, new PhoneSyncServerOptions
        {
            BindAddress = IPAddress.Loopback,
            HttpPort = 0,
            P2PPort = 0,
            P2PBindAddress = IPAddress.Loopback,
            EnableDiscovery = false,
        });
    }

    private static async Task<(string P2PKey, int P2PPort)> PairAsync(int httpPort, string device)
    {
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{httpPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };

        string clientKey = P2PKeyDerivation.NewKeyHex();
        using var content = new StringContent(
            JsonSerializer.Serialize(new { code = "123456", device, clientKey }),
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage response = await http.PostAsync("/api/pair", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string p2pKey = document.RootElement.GetProperty("p2pKey").GetString()!;
        Assert.True(P2PKeyDerivation.IsValidKey(p2pKey));
        int p2pPort = document.RootElement.GetProperty("p2pPort").GetInt32();
        Assert.True(p2pPort > 0);
        return (p2pKey, p2pPort);
    }

    private static async Task<P2PSecureChannel> HandshakeAsync(
        NetworkStream stream,
        string p2pKey,
        string device)
    {
        string clientNonce = P2PKeyDerivation.NewNonceHex();
        byte[] hello = Utf8(JsonSerializer.Serialize(new { v = 2, clientNonce, device }));
        await P2PFrameCodec.WritePlainFrameAsync(stream, P2PMessageType.Hello, hello, CancellationToken.None);

        (P2PMessageType challengeType, byte[] challengePayload) = await ReadPlainAsync(stream);
        Assert.Equal(P2PMessageType.Challenge, challengeType);

        string serverNonce;
        using (JsonDocument challenge = JsonDocument.Parse(challengePayload))
        {
            serverNonce = challenge.RootElement.GetProperty("serverNonce").GetString()!;
            string keyId = challenge.RootElement.GetProperty("p2pKeyId").GetString()!;
            Assert.Equal(P2PProtocol.KeyId(p2pKey), keyId);
        }

        Assert.True(P2PKeyDerivation.IsValidNonce(serverNonce));
        P2PSessionKeys keys = P2PKeyDerivation.DeriveSessionKeys(p2pKey, clientNonce, serverNonce);

        byte[] auth = Utf8(JsonSerializer.Serialize(new { proof = keys.ClientProofHex }));
        await P2PFrameCodec.WritePlainFrameAsync(stream, P2PMessageType.Auth, auth, CancellationToken.None);

        (P2PMessageType authOkType, byte[] authOkPayload) = await ReadPlainAsync(stream);
        Assert.Equal(P2PMessageType.AuthOk, authOkType);
        using (JsonDocument authOk = JsonDocument.Parse(authOkPayload))
        {
            Assert.Equal(
                keys.ServerProofHex,
                authOk.RootElement.GetProperty("proof").GetString());
        }

        return P2PSecureChannel.FromSessionKeys(keys, clientNonce, serverNonce, isClient: true);
    }

    private static async Task<(P2PMessageType Type, byte[] Payload)> ReadPlainAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await P2PFrameCodec.ReadPlainFrameAsync(stream, cts.Token);
    }

    private static async Task<(P2PMessageType Type, byte[] Payload)> ReadEncryptedAsync(
        P2PSecureChannel channel,
        NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await channel.ReadAsync(stream, cts.Token);
    }

    private static async Task SendPutBeginAsync(
        P2PSecureChannel channel,
        NetworkStream stream,
        string transferId,
        string fileName,
        long size,
        string sha256,
        long lastModifiedMs)
    {
        byte[] begin = Utf8(JsonSerializer.Serialize(new
        {
            transferId,
            fileName,
            size,
            sha256,
            chunkSize = P2PProtocol.ChunkSize,
            workflowId = (string?)null,
            returnResult = false,
            lastModifiedMs,
        }));
        await channel.WriteAsync(stream, P2PMessageType.PutBegin, begin, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReadAckUntilCompleteAsync(
        P2PSecureChannel channel,
        NetworkStream stream)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            (P2PMessageType type, byte[] payload) = await ReadEncryptedAsync(channel, stream);
            if (type == P2PMessageType.Error || type == P2PMessageType.JobError)
            {
                throw new InvalidOperationException($"服务端返回错误：{Encoding.UTF8.GetString(payload)}");
            }

            if (type != P2PMessageType.Ack)
            {
                continue;
            }

            JsonDocument document = JsonDocument.Parse(payload);
            if (document.RootElement.GetProperty("complete").GetBoolean())
            {
                return document;
            }

            document.Dispose();
        }

        throw new InvalidOperationException("未在限定帧数内收到完成 ACK。");
    }

    private static byte[] CreatePayload(int length)
    {
        var payload = new byte[length];
        for (int i = 0; i < length; i++)
        {
            payload[i] = (byte)((i * 31 + 7) % 251);
        }

        return payload;
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task<string> ReadAsciiLineAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return (await RelayHandshakeParser.ReadLineAsync(stream, 128, cts.Token)).Trim();
    }

    private static async Task ReadRelayUntilOkAsync(NetworkStream stream)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            string line = await ReadAsciiLineAsync(stream);
            if (string.Equals(line, "LCP2-RELAY OK", StringComparison.Ordinal))
            {
                return;
            }

            Assert.Equal("LCP2-RELAY WAIT", line);
        }

        throw new InvalidOperationException("中继未在限定行数内返回 OK。");
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length)
    {
        var buffer = new byte[length];
        int read = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (read < length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token);
            if (n == 0)
            {
                throw new IOException("中继连接提前关闭。");
            }

            read += n;
        }

        return buffer;
    }
}
