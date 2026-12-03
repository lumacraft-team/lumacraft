using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.PhoneSync;
using Xunit;
using HttpParseException = LumaCraft.Core.PhoneSync.HttpProtocolException;

namespace LumaCraft.Tests;

/// <summary>
/// 手机同步（协议 v1）纯逻辑与环回集成测试：
/// 配对码 / token / 限流 / 文件名清理 / HTTP 请求解析 / 设置持久化 / 最小 HTTP 与 UDP 端点。
/// 集成测试全部绑定 127.0.0.1 的临时端口，不触碰真实局域网与 %LOCALAPPDATA%。
/// </summary>
public sealed class PhoneSyncTests
{
    // ============================ 配对码 ============================

    [Fact]
    public void PairingCode_IsSixDigits_AndRotatesAfterFiveMinutes()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var manager = new PairingCodeManager(() => clock.Now);

        string first = manager.CurrentCode;
        Assert.True(PairingCodeManager.IsWellFormedCode(first));
        Assert.True(manager.Validate(first));

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(manager.Validate(first));

        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.True(manager.EnsureFresh());

        string second = manager.CurrentCode;
        Assert.True(PairingCodeManager.IsWellFormedCode(second));
        Assert.NotEqual(first, second);
        Assert.False(manager.Validate(first));
        Assert.True(manager.Validate(second));
    }

    [Fact]
    public void PairingCode_RejectsMalformedInput()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var manager = new PairingCodeManager(() => clock.Now);

        Assert.False(manager.Validate(null));
        Assert.False(manager.Validate(string.Empty));
        Assert.False(manager.Validate("12345"));
        Assert.False(manager.Validate("1234567"));
        Assert.False(manager.Validate("abcdef"));
        Assert.False(manager.Validate(" 12345"));
        Assert.False(PairingCodeManager.IsWellFormedCode("12 456"));
    }

    [Fact]
    public void PairingCode_RefreshInvalidatesOldCodeImmediately()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var manager = new PairingCodeManager(() => clock.Now);
        string oldCode = manager.CurrentCode;

        string refreshed = manager.Refresh();

        Assert.NotEqual(oldCode, refreshed);
        Assert.False(manager.Validate(oldCode));
        Assert.True(manager.Validate(refreshed));
        Assert.True(manager.Remaining <= PhoneSyncProtocol.PairingCodeLifetime);
    }

    [Fact]
    public void PairingCode_PersistedStateIsReusedOnlyWithinLifetime()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var first = new PairingCodeManager(() => clock.Now);
        (string code, DateTimeOffset issuedAt) = first.ExportState();

        var reused = new PairingCodeManager(() => clock.Now, code, issuedAt);
        Assert.Equal(code, reused.CurrentCode);

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = new PairingCodeManager(() => clock.Now, code, issuedAt);
        Assert.NotEqual(code, expired.CurrentCode);
        Assert.True(PairingCodeManager.IsWellFormedCode(expired.CurrentCode));
    }

    // ============================ token ============================

    [Fact]
    public void Token_IsSixtyFourHexAndUnique()
    {
        string first = PairingToken.Create();
        string second = PairingToken.Create();

        Assert.Equal(64, first.Length);
        Assert.True(PairingToken.IsWellFormed(first));
        Assert.True(PairingToken.IsWellFormed(first.ToUpperInvariant()));
        Assert.NotEqual(first, second);
        Assert.True(PairingToken.FixedTimeEquals(first, first));
        Assert.False(PairingToken.FixedTimeEquals(first, second));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Token_RejectsMalformedValues(string? token)
    {
        Assert.False(PairingToken.IsWellFormed(token));
    }

    // ============================ 文件名清理 ============================

    [Fact]
    public void UploadFileName_DecodesPercentEncodedUtf8()
    {
        string encoded = Uri.EscapeDataString("微信 图片_20261201.jpg");

        Assert.True(UploadFileName.TryNormalize(encoded, out string fileName));
        Assert.Equal("微信 图片_20261201.jpg", fileName);
    }

    [Theory]
    [InlineData("../../../etc/passwd", "passwd")]
    [InlineData("..%2F..%2Fevil.jpg", "evil.jpg")]
    [InlineData(@"C:\Windows\System32\evil.exe", "evil.exe")]
    [InlineData("dir/sub/photo.png", "photo.png")]
    [InlineData(@"..\..\photo.jpg", "photo.jpg")]
    public void UploadFileName_StripsPathTraversal(string raw, string expected)
    {
        Assert.True(UploadFileName.TryNormalize(raw, out string fileName));
        Assert.Equal(expected, fileName);
        Assert.DoesNotContain("..", fileName);
        Assert.DoesNotContain('/', fileName);
        Assert.DoesNotContain('\\', fileName);
    }

    [Fact]
    public void UploadFileName_ReplacesIllegalCharacters()
    {
        Assert.True(UploadFileName.TryNormalize("a<b>c:d\"e|f?g*h.jpg", out string fileName));

        Assert.Equal("a_b_c_d_e_f_g_h.jpg", fileName);
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            Assert.DoesNotContain(invalid, fileName);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("%20%20")]
    [InlineData("...")]
    [InlineData("..")]
    public void UploadFileName_RejectsEmptyNames(string? raw)
    {
        Assert.False(UploadFileName.TryNormalize(raw, out string fileName));
        Assert.Equal(string.Empty, fileName);
    }

    [Fact]
    public void UploadFileName_AcceptsSlamRelativeDirectory()
    {
        string encoded = Uri.EscapeDataString("LumaCamera_20261203_120000_123/imu0");

        Assert.True(UploadFileName.TryNormalizeRelativeDirectory(encoded, out string[] segments));
        Assert.Equal(
            new[] { "LumaCamera_20261203_120000_123", "imu0" },
            segments);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("base/../evil")]
    [InlineData("base/%2e%2e/evil")]
    [InlineData(@"base\..\evil")]
    [InlineData("a/b/c/d/e")]
    [InlineData("")]
    [InlineData(null)]
    public void UploadFileName_RejectsUnsafeRelativeDirectory(string? raw)
    {
        Assert.False(UploadFileName.TryNormalizeRelativeDirectory(raw, out string[] segments));
        Assert.Empty(segments);
    }

    [Theory]
    [InlineData("CON.jpg", "_CON.jpg")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("LPT9.png", "_LPT9.png")]
    public void UploadFileName_PrefixesWindowsReservedNames(string raw, string expected)
    {
        Assert.True(UploadFileName.TryNormalize(raw, out string fileName));
        Assert.Equal(expected, fileName);
    }

    [Fact]
    public void UploadFileName_TruncatesLongNamePreservingExtension()
    {
        string raw = new string('a', 400) + ".jpg";

        Assert.True(UploadFileName.TryNormalize(raw, out string fileName));
        Assert.True(fileName.Length <= UploadFileName.MaxFileNameLength);
        Assert.EndsWith(".jpg", fileName, StringComparison.Ordinal);
    }

    [Fact]
    public void UniqueFileWriter_AppendsNumericSuffix()
    {
        using var temp = new TempDirectory();

        using (FileStream first = UniqueFileWriter.CreateNew(temp.Path, "photo.jpg", out string first2, out string firstPath))
        {
            Assert.Equal("photo.jpg", first2);
            first.WriteByte(1);
        }

        using (FileStream second = UniqueFileWriter.CreateNew(temp.Path, "photo.jpg", out string second2, out string secondPath))
        {
            Assert.Equal("photo_1.jpg", second2);
            second.WriteByte(2);
        }

        using (FileStream third = UniqueFileWriter.CreateNew(temp.Path, "photo.jpg", out string third2, out string thirdPath))
        {
            Assert.Equal("photo_2.jpg", third2);
            third.WriteByte(3);
        }

        Assert.True(File.Exists(Path.Combine(temp.Path, "photo.jpg")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "photo_1.jpg")));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(temp.Path, "photo.jpg")));
    }

    // ============================ 限流 ============================

    [Fact]
    public void PairFailureLimiter_BlocksAfterFiveConsecutiveFailures()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var limiter = new PairFailureLimiter();
        const string ip = "192.168.1.50";

        for (int i = 0; i < PhoneSyncProtocol.PairFailureLimit; i++)
        {
            Assert.False(limiter.IsBlocked(ip, clock.Now));
            limiter.RecordFailure(ip, clock.Now);
        }

        Assert.True(limiter.IsBlocked(ip, clock.Now));
        Assert.False(limiter.IsBlocked("192.168.1.51", clock.Now));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True(limiter.IsBlocked(ip, clock.Now));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(limiter.IsBlocked(ip, clock.Now));
        Assert.Equal(0, limiter.GetFailureCount(ip));
    }

    [Fact]
    public void PairFailureLimiter_SuccessResetsCounter()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var limiter = new PairFailureLimiter();
        const string ip = "10.0.0.8";

        for (int i = 0; i < 4; i++)
        {
            limiter.RecordFailure(ip, clock.Now);
        }

        limiter.Reset(ip);
        Assert.Equal(0, limiter.GetFailureCount(ip));

        for (int i = 0; i < 4; i++)
        {
            limiter.RecordFailure(ip, clock.Now);
        }

        Assert.False(limiter.IsBlocked(ip, clock.Now));
    }

    // ============================ HTTP 解析 ============================

    [Fact]
    public async Task HttpRequestParser_ParsesRequestLineAndHeaders()
    {
        string raw =
            "POST /api/upload?x=1 HTTP/1.1\r\n" +
            "Host: 192.168.1.10:47821\r\n" +
            "content-length: 1234\r\n" +
            "X-Luma-Token: ABCDEF\r\n" +
            "X-Luma-Filename: %E5%BE%AE%E4%BF%A1.jpg\r\n" +
            "\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));

        HttpRequestHead? head = await HttpRequestParser.ReadHeadAsync(stream, 4096);

        Assert.NotNull(head);
        Assert.Equal("POST", head!.Method);
        Assert.Equal("/api/upload", head.Path);
        Assert.Equal("x=1", head.Query);
        Assert.Equal("HTTP/1.1", head.Version);
        Assert.Equal(1234, head.ContentLength);
        Assert.Equal("ABCDEF", head.GetHeader("X-Luma-Token"));
        Assert.Equal("ABCDEF", head.GetHeader("x-luma-token"));
        Assert.Equal("%E5%BE%AE%E4%BF%A1.jpg", head.GetHeader("X-Luma-Filename"));
    }

    [Fact]
    public async Task HttpRequestParser_ReturnsBodyBytesReadAhead()
    {
        string raw =
            "POST /api/pair HTTP/1.1\r\n" +
            "Content-Length: 5\r\n" +
            "\r\n" +
            "hello";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));

        HttpRequestHead? head = await HttpRequestParser.ReadHeadAsync(stream, 4096);

        Assert.NotNull(head);
        Assert.Equal(5, head!.ContentLength);
        Assert.Equal("hello", Encoding.UTF8.GetString(head.BodyPrefix.Span));
    }

    [Fact]
    public async Task HttpRequestParser_ReturnsNullOnEmptyConnection()
    {
        using var stream = new MemoryStream();

        HttpRequestHead? head = await HttpRequestParser.ReadHeadAsync(stream, 4096);

        Assert.Null(head);
    }

    [Fact]
    public async Task HttpRequestParser_RejectsMalformedRequests()
    {
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("GET / HTTP/1.1\r\nBadHeader\r\n\r\n"));
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("GET /\r\n\r\n"));
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("GET http://evil/ HTTP/1.1\r\n\r\n"));
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("GET / HTTP/2.0\r\n\r\n"));
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("POST / HTTP/1.1\r\nContent-Length: abc\r\n\r\n"));
        await Assert.ThrowsAsync<HttpParseException>(() => ParseAsync("GET / HTTP/1.1\r\n"));
    }

    [Fact]
    public async Task HttpRequestParser_RejectsOversizedHeader()
    {
        string raw = "GET / HTTP/1.1\r\nX-Large: " + new string('a', 600) + "\r\n\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));

        await Assert.ThrowsAsync<HttpParseException>(() => HttpRequestParser.ReadHeadAsync(stream, 256));
    }

    private static async Task<HttpRequestHead?> ParseAsync(string raw)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        return await HttpRequestParser.ReadHeadAsync(stream, 4096);
    }

    // ============================ 设置持久化 ============================

    [Fact]
    public void Settings_RoundTrip_PersistsTokensDevicesAndCounters()
    {
        using var temp = new TempDirectory();
        string path = Path.Combine(temp.Path, "phone-sync.json");
        string syncDirectory = Path.Combine(temp.Path, "Pictures", "LumaCraft Sync");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string token = PairingToken.Create();

        var store = new PhoneSyncSettingsStore(path);
        Assert.True(store.Save(new PhoneSyncSettings
        {
            ServerName = "TEST-PC",
            SyncDirectory = syncDirectory,
            PairingCode = "123456",
            PairingCodeIssuedAt = now,
            Received = 7,
            LastConnection = now,
            Devices =
            [
                new PairedDeviceRecord
                {
                    Token = token,
                    Name = "测试手机",
                    PairedAt = now,
                    LastSeen = now,
                },
            ],
        }));

        PhoneSyncSettings loaded = new PhoneSyncSettingsStore(path).Load();

        Assert.Equal("TEST-PC", loaded.ServerName);
        Assert.Equal(Path.GetFullPath(syncDirectory), Path.GetFullPath(loaded.SyncDirectory), ignoreCase: true);
        Assert.Equal(7, loaded.Received);
        Assert.Single(loaded.Devices);
        Assert.Equal(token, loaded.Devices[0].Token);
        Assert.Equal("测试手机", loaded.Devices[0].Name);
    }

    [Fact]
    public void Settings_DefaultPathMatchesProtocolLocation()
    {
        string directory = PhoneSyncSettingsStore.DefaultDirectory;
        string path = PhoneSyncSettingsStore.DefaultSettingsPath;

        Assert.Equal("LumaCraft Studio", Path.GetFileName(directory));
        Assert.Equal("phone-sync.json", Path.GetFileName(path));
        Assert.Equal(Path.Combine(directory, "phone-sync.json"), path);
    }

    [Fact]
    public void Settings_CorruptJson_FallsBackToDefaultsWithoutThrowing()    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile("phone-sync.json", "{ this is not json");

        PhoneSyncSettings loaded = new PhoneSyncSettingsStore(path).Load();

        Assert.Equal(Environment.MachineName, loaded.ServerName);
        Assert.Empty(loaded.Devices);
        Assert.Equal(0, loaded.Received);
        Assert.Contains("LumaCraft Sync", loaded.SyncDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Settings_Normalize_DropsInvalidTokensAndDuplicates()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string token = PairingToken.Create();
        var settings = new PhoneSyncSettings
        {
            Devices =
            [
                new PairedDeviceRecord { Token = "not-a-token", Name = "坏设备", PairedAt = now },
                new PairedDeviceRecord { Token = token, Name = "好设备", PairedAt = now },
                new PairedDeviceRecord { Token = token.ToUpperInvariant(), Name = "重复设备", PairedAt = now },
            ],
        };

        settings.Normalize();

        Assert.Single(settings.Devices);
        Assert.Equal(token, settings.Devices[0].Token);
        Assert.Equal("好设备", settings.Devices[0].Name);
    }

    // ============================ 服务端环回集成 ============================

    [Fact]
    public async Task Server_ImplementsPingPairUploadStatusAndRateLimit()
    {
        using var temp = new TempDirectory();
        string syncDirectory = Path.Combine(temp.Path, "Pictures", "LumaCraft Sync");
        var store = new PhoneSyncSettingsStore(Path.Combine(temp.Path, "phone-sync.json"));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(store.Save(new PhoneSyncSettings
        {
            ServerName = "TEST-PC",
            SyncDirectory = syncDirectory,
            PairingCode = "123456",
            PairingCodeIssuedAt = now,
        }));

        using var server = new PhoneSyncServer(store, new PhoneSyncServerOptions
        {
            BindAddress = IPAddress.Loopback,
            HttpPort = 0,
            EnableDiscovery = false,
        });

        Assert.True(server.Start(out string? warning));
        Assert.Null(warning);
        int port = server.GetSnapshot().HttpPort;
        Assert.True(port > 0);

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(10),
        };

        // GET /api/ping
        using (JsonDocument ping = JsonDocument.Parse(await http.GetStringAsync("/api/ping")))
        {
            Assert.Equal("lumacraft-sync", ping.RootElement.GetProperty("service").GetString());
            Assert.Equal(1, ping.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("TEST-PC", ping.RootElement.GetProperty("name").GetString());
        }

        // POST /api/pair
        string token;
        using (var pairContent = new StringContent(
                   "{\"code\":\"123456\",\"device\":\"测试手机\"}", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage pairResponse = await http.PostAsync("/api/pair", pairContent))
        {
            Assert.Equal(HttpStatusCode.OK, pairResponse.StatusCode);
            using JsonDocument pair = JsonDocument.Parse(await pairResponse.Content.ReadAsStringAsync());
            token = pair.RootElement.GetProperty("token").GetString()!;
            Assert.True(PairingToken.IsWellFormed(token));
            Assert.Equal("TEST-PC", pair.RootElement.GetProperty("serverName").GetString());
        }

        // GET /api/status
        using (var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
        {
            statusRequest.Headers.Add("X-Luma-Token", token);
            using HttpResponseMessage statusResponse = await http.SendAsync(statusRequest);
            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
            using JsonDocument status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
            Assert.True(status.RootElement.GetProperty("paired").GetBoolean());
            Assert.Equal(0, status.RootElement.GetProperty("received").GetInt32());
            string folder = status.RootElement.GetProperty("folder").GetString()!;
            Assert.Equal(Path.GetFullPath(syncDirectory), Path.GetFullPath(folder), ignoreCase: true);
        }

        // POST /api/upload（原始字节 + percent 编码文件名）
        byte[] payload = Enumerable.Range(0, 4096).Select(static i => (byte)(i % 251)).ToArray();
        string firstSaved = await UploadAsync(http, token, "测试 照片.jpg", payload);
        Assert.Equal("测试 照片.jpg", firstSaved);
        string firstPath = Path.Combine(syncDirectory, firstSaved);
        Assert.True(File.Exists(firstPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(firstPath));

        // 重名追加 _1
        string secondSaved = await UploadAsync(http, token, "测试 照片.jpg", payload);
        Assert.Equal("测试 照片_1.jpg", secondSaved);
        Assert.True(File.Exists(Path.Combine(syncDirectory, secondSaved)));

        // 路径穿越被剥离，文件仍落在同步目录内
        string traversalSaved = await UploadAsync(http, token, "../../evil.jpg", payload);
        Assert.Equal("evil.jpg", traversalSaved);
        Assert.True(File.Exists(Path.Combine(syncDirectory, "evil.jpg")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "evil.jpg")));

        // SLAM 数据集：相对目录在同步目录内创建子文件夹
        string nestedSaved = await UploadAsync(
            http, token, "data.csv", payload, "LumaCamera_test/imu0");
        string nestedPath = Path.Combine(syncDirectory, "LumaCamera_test", "imu0", nestedSaved);
        Assert.True(File.Exists(nestedPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(nestedPath));

        // 接收数 + 最近连接已持久化
        PhoneSyncSettings persisted = new PhoneSyncSettingsStore(store.SettingsPath).Load();
        Assert.Equal(4, persisted.Received);
        Assert.NotNull(persisted.LastConnection);
        Assert.Single(persisted.Devices);

        // 无效 token → 401
        using (var badRequest = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
        {
            badRequest.Headers.Add("X-Luma-Token", new string('a', 64));
            using HttpResponseMessage badResponse = await http.SendAsync(badRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, badResponse.StatusCode);
        }

        // 超过 512 MB 的 Content-Length → 413，且服务端不在内存中缓冲请求体
        string oversized = await SendRawAsync(
            port,
            "POST /api/upload HTTP/1.1\r\n" +
            "Host: 127.0.0.1\r\n" +
            $"X-Luma-Token: {token}\r\n" +
            "X-Luma-Filename: big.jpg\r\n" +
            $"Content-Length: {PhoneSyncProtocol.MaxUploadBytes + 1}\r\n" +
            "\r\n");
        Assert.Contains("413", oversized, StringComparison.Ordinal);

        // 同一 IP 连续 5 次错误配对 → 第 6 次 429
        for (int i = 0; i < PhoneSyncProtocol.PairFailureLimit; i++)
        {
            using var wrongContent = new StringContent(
                "{\"code\":\"000000\",\"device\":\"攻击者\"}", Encoding.UTF8, "application/json");
            using HttpResponseMessage wrongResponse = await http.PostAsync("/api/pair", wrongContent);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
        }

        using (var blockedContent = new StringContent(
                   "{\"code\":\"123456\",\"device\":\"攻击者\"}", Encoding.UTF8, "application/json"))
        using (HttpResponseMessage blockedResponse = await http.PostAsync("/api/pair", blockedContent))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, blockedResponse.StatusCode);
        }

        server.Stop();
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task Server_RepliesToUdpDiscovery()
    {
        using var temp = new TempDirectory();
        var store = new PhoneSyncSettingsStore(Path.Combine(temp.Path, "phone-sync.json"));
        Assert.True(store.Save(new PhoneSyncSettings
        {
            ServerName = "DISCOVERY-PC",
            SyncDirectory = Path.Combine(temp.Path, "sync"),
            PairingCode = "123456",
            PairingCodeIssuedAt = DateTimeOffset.UtcNow,
        }));

        using var server = new PhoneSyncServer(store, new PhoneSyncServerOptions
        {
            BindAddress = IPAddress.Loopback,
            DiscoveryBindAddress = IPAddress.Loopback,
            HttpPort = 0,
            DiscoveryPort = 0,
            EnableDiscovery = true,
        });

        Assert.True(server.Start(out string? warning));
        Assert.True(string.IsNullOrEmpty(warning));

        PhoneSyncSnapshot snapshot = server.GetSnapshot();
        var diagnostics = new System.Collections.Concurrent.ConcurrentQueue<string>();
        server.Diagnostic += message => diagnostics.Enqueue(message);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        byte[] request = Encoding.UTF8.GetBytes(PhoneSyncProtocol.DiscoveryRequest);
        await udp.SendAsync(request, request.Length, new IPEndPoint(IPAddress.Loopback, snapshot.DiscoveryPort));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        UdpReceiveResult result;
        try
        {
            result = await udp.ReceiveAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"未收到 UDP 发现回复（端口 {snapshot.DiscoveryPort}）。诊断：{string.Join(" | ", diagnostics)}");
            throw;
        }

        using JsonDocument reply = JsonDocument.Parse(result.Buffer);

        Assert.Equal("lumacraft-sync", reply.RootElement.GetProperty("service").GetString());
        Assert.Equal(1, reply.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("DISCOVERY-PC", reply.RootElement.GetProperty("name").GetString());
        Assert.Equal("127.0.0.1", reply.RootElement.GetProperty("ip").GetString());
        Assert.Equal(snapshot.HttpPort, reply.RootElement.GetProperty("port").GetInt32());
    }

    [Fact]
    public void Server_StartReportsPortConflictWithoutThrowing()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        int busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        try
        {
            using var temp = new TempDirectory();
            var store = new PhoneSyncSettingsStore(Path.Combine(temp.Path, "phone-sync.json"));
            using var server = new PhoneSyncServer(store, new PhoneSyncServerOptions
            {
                BindAddress = IPAddress.Loopback,
                HttpPort = busyPort,
                EnableDiscovery = false,
            });

            bool started = server.Start(out string? error);

            Assert.False(started);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(server.IsRunning);
        }
        finally
        {
            blocker.Stop();
        }
    }

    private static async Task<string> UploadAsync(
        HttpClient http,
        string token,
        string rawFileName,
        byte[] payload,
        string? relativePath = null)
    {
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/upload");
        upload.Headers.Add("X-Luma-Token", token);
        upload.Headers.Add("X-Luma-Filename", Uri.EscapeDataString(rawFileName));
        if (!string.IsNullOrEmpty(relativePath))
        {
            upload.Headers.Add("X-Luma-Relative-Path", Uri.EscapeDataString(relativePath));
        }
        upload.Content = new ByteArrayContent(payload);

        using HttpResponseMessage response = await http.SendAsync(upload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(payload.Length, body.RootElement.GetProperty("bytes").GetInt64());
        return body.RootElement.GetProperty("saved").GetString()!;
    }

    private static async Task<string> SendRawAsync(int port, string requestText)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        byte[] request = Encoding.UTF8.GetBytes(requestText);
        await stream.WriteAsync(request);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: false);
        return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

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
