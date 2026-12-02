using System.Globalization;
using System.Text;

namespace LumaCraft.Core.PhoneSync;

/// <summary>HTTP 请求解析失败；携带可直接回给手机的 HTTP 状态码与错误码。</summary>
public sealed class HttpProtocolException : Exception
{
    public HttpProtocolException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    /// <summary>建议返回的 HTTP 状态码。</summary>
    public int StatusCode { get; }

    /// <summary>JSON 响应中的 error 字段值。</summary>
    public string ErrorCode { get; }
}

/// <summary>
/// 最小 HTTP/1.1 请求头。只服务于手机同步的 4 个 API：
/// 方法、路径、查询串与大小写不敏感的请求头即可，不做 chunked/连接复用。
/// </summary>
public sealed class HttpRequestHead
{
    private readonly Dictionary<string, string> _headers;

    internal HttpRequestHead(
        string method,
        string target,
        string version,
        Dictionary<string, string> headers,
        ReadOnlyMemory<byte> bodyPrefix)
    {
        Method = method;
        Target = target;
        Version = version;
        _headers = headers;
        BodyPrefix = bodyPrefix;

        int queryIndex = target.IndexOf('?');
        Path = queryIndex >= 0 ? target[..queryIndex] : target;
        Query = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;

        if (headers.TryGetValue("Content-Length", out string? rawLength) && rawLength.Length > 0)
        {
            if (!long.TryParse(rawLength, NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                length < 0)
            {
                throw new HttpProtocolException(400, "invalid_content_length", "Content-Length 非法。");
            }

            ContentLength = length;
        }
    }

    public string Method { get; }

    /// <summary>原始请求目标（含查询串）。</summary>
    public string Target { get; }

    public string Version { get; }

    /// <summary>不含查询串的路径。</summary>
    public string Path { get; }

    public string Query { get; }

    public IReadOnlyDictionary<string, string> Headers => _headers;

    /// <summary>Content-Length；未提供时为 null。</summary>
    public long? ContentLength { get; }

    /// <summary>
    /// 读取请求头时一并读到的请求体前缀字节。调用方读取请求体时必须先消费这部分，
    /// 否则在“请求头与请求体同一 TCP 段到达”时会丢失开头数据。
    /// </summary>
    public ReadOnlyMemory<byte> BodyPrefix { get; }

    /// <summary>按大小写不敏感方式读取请求头；不存在返回 null。</summary>
    public string? GetHeader(string name)
    {
        return _headers.TryGetValue(name, out string? value) ? value : null;
    }
}

/// <summary>
/// 手写的最小 HTTP/1.1 请求头解析器：
/// - 逐块读取直到空行（CRLF CRLF，兼容 LF LF），限制总字节数防慢速攻击；
/// - 请求行必须是 `METHOD /path HTTP/1.x`；
/// - 请求头名大小写不敏感，重复项后者覆盖；
/// - 只解析请求头；同一次读取若带入了请求体开头，会通过 <see cref="HttpRequestHead.BodyPrefix"/>
///   交还调用方，避免同一 TCP 段内的文件字节被丢弃。
/// </summary>
public static class HttpRequestParser
{
    /// <summary>
    /// 读取并解析请求头。连接在发送任何字节前关闭时返回 null；
    /// 格式错误抛出 <see cref="HttpProtocolException"/>。
    /// </summary>
    public static async Task<HttpRequestHead?> ReadHeadAsync(
        Stream stream,
        int maxHeaderBytes = PhoneSyncProtocol.MaxHeaderBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxHeaderBytes < 256)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeaderBytes));
        }

        var data = new List<byte>(1024);
        var buffer = new byte[1024];

        while (true)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (data.Count == 0)
                {
                    return null;
                }

                throw new HttpProtocolException(400, "incomplete_request", "请求头不完整。");
            }

            for (int i = 0; i < read; i++)
            {
                data.Add(buffer[i]);
                if (data.Count > maxHeaderBytes)
                {
                    throw new HttpProtocolException(431, "headers_too_large", "请求头超过大小上限。");
                }
            }

            if (TryFindHeaderEnd(data, out int headerLength, out int bodyStart))
            {
                return Parse(data, headerLength, bodyStart);
            }
        }
    }

    private static bool TryFindHeaderEnd(List<byte> data, out int headerLength, out int bodyStart)
    {
        for (int i = 3; i < data.Count; i++)
        {
            if (data[i - 3] == (byte)'\r' && data[i - 2] == (byte)'\n' &&
                data[i - 1] == (byte)'\r' && data[i] == (byte)'\n')
            {
                headerLength = i - 3;
                bodyStart = i + 1;
                return true;
            }
        }

        // 兼容只使用 LF 的客户端
        for (int i = 1; i < data.Count; i++)
        {
            if (data[i - 1] == (byte)'\n' && data[i] == (byte)'\n')
            {
                headerLength = i - 1;
                bodyStart = i + 1;
                return true;
            }
        }

        headerLength = 0;
        bodyStart = 0;
        return false;
    }

    private static HttpRequestHead Parse(List<byte> data, int headerLength, int bodyStart)
    {
        var bytes = new byte[headerLength];
        data.CopyTo(0, bytes, 0, headerLength);

        int prefixLength = data.Count - bodyStart;
        var prefix = new byte[prefixLength];
        if (prefixLength > 0)
        {
            data.CopyTo(bodyStart, prefix, 0, prefixLength);
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new HttpProtocolException(400, "invalid_request", "请求头不是合法 UTF-8。");
        }

        string[] lines = text.Split('\n');
        string requestLine = lines[0].TrimEnd('\r');
        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            throw new HttpProtocolException(400, "invalid_request_line", "请求行格式非法。");
        }

        string method = parts[0];
        string target = parts[1];
        string version = parts[2];

        if (!IsToken(method))
        {
            throw new HttpProtocolException(400, "invalid_method", "HTTP 方法非法。");
        }

        if (!target.StartsWith('/'))
        {
            throw new HttpProtocolException(400, "invalid_target", "仅支持 origin-form 请求目标。");
        }

        if (!string.Equals(version, "HTTP/1.1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(version, "HTTP/1.0", StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpProtocolException(400, "unsupported_version", "仅支持 HTTP/1.0 与 HTTP/1.1。");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                throw new HttpProtocolException(400, "invalid_header", "请求头格式非法。");
            }

            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (!IsToken(name))
            {
                throw new HttpProtocolException(400, "invalid_header", "请求头名称非法。");
            }

            headers[name] = value;
        }

        return new HttpRequestHead(method, target, version, headers, prefix);
    }

    private static bool IsToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char c in value)
        {
            // RFC 7230 token：可见 ASCII，排除分隔符
            bool separator = c is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/'
                or '[' or ']' or '?' or '=' or '{' or '}' or ' ' or '\t';
            if (c <= 32 || c >= 127 || separator)
            {
                return false;
            }
        }

        return true;
    }
}
