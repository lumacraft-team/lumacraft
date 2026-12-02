using LumaCraft.Core.PhoneSync;

// LumaCraft P2P 中继：仅按房间号转发 LCP2 字节，不解析照片内容。
// 用法：LumaCraft.Relay [port]（默认 47824，端口 0 由系统分配）。

int port = P2PProtocol.DefaultRelayPort;
foreach (string argument in args)
{
    if (argument is "-h" or "--help")
    {
        Console.WriteLine("用法：LumaCraft.Relay [port]");
        Console.WriteLine($"默认端口 {P2PProtocol.DefaultRelayPort}；端口 0 表示由系统分配。");
        return 0;
    }

    if (!int.TryParse(argument, out int parsed) || parsed is < 0 or > 65535)
    {
        Console.Error.WriteLine($"无效端口：{argument}（必须是 0..65535）");
        return 2;
    }

    port = parsed;
}

using var server = new P2PRelayServer(new P2PRelayServerOptions { Port = port });
server.Diagnostic += message => Console.WriteLine($"[relay] {message}");

if (!server.Start(out string? error))
{
    Console.Error.WriteLine(error);
    return 1;
}

Console.WriteLine($"LumaCraft Relay 正在监听 0.0.0.0:{server.Port}（Ctrl+C 停止）。");
Console.WriteLine("手机与电脑需使用相同房间号：LCP2-RELAY <room> <pc|phone>。");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cts.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, cts.Token);
}
catch (OperationCanceledException)
{
    // Ctrl+C
}

server.Stop();
Console.WriteLine("LumaCraft Relay 已停止。");
return 0;
