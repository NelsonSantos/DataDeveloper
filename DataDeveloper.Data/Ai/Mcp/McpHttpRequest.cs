using System.Globalization;
using System.Text;

namespace DataDeveloper.Data.Ai.Mcp;

/// <summary>A request that cannot be accepted, answered with the given status.</summary>
internal sealed class McpHttpException(int statusCode) : Exception
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Reads one HTTP/1.1 request from a stream, with hard limits on its size. The head is read first so the caller can
/// authenticate before the body is accepted.
/// </summary>
internal sealed class McpHttpRequest
{
    public const int MaxHeadBytes = 16 * 1024;
    public const int MaxBodyBytes = 64 * 1024;

    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[4096];
    private int _start;
    private int _end;

    private McpHttpRequest(Stream stream) => _stream = stream;

    public string Method { get; private set; } = string.Empty;
    public string Path { get; private set; } = string.Empty;
    public IReadOnlyDictionary<string, string> Headers { get; private set; } = new Dictionary<string, string>();

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public static async Task<McpHttpRequest> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var request = new McpHttpRequest(stream);
        var remaining = MaxHeadBytes;

        async Task<string> NextLineAsync()
        {
            var line = await request.ReadLineAsync(remaining, cancellationToken);
            remaining -= line.Length + 2;
            return line;
        }

        var parts = (await NextLineAsync()).Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new McpHttpException(400);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await NextLineAsync() is { Length: > 0 } line)
        {
            var colon = line.IndexOf(':');
            // A repeated header would make the checks below ambiguous.
            if (colon <= 0 || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
                throw new McpHttpException(400);
        }

        request.Method = parts[0];
        request.Path = parts[1];
        request.Headers = headers;
        return request;
    }

    public async Task<string> ReadBodyAsync(CancellationToken cancellationToken)
    {
        var encoding = Header("Transfer-Encoding");
        var length = Header("Content-Length");
        if (encoding is not null && (length is not null || !encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase)))
            throw new McpHttpException(400);

        if (string.Equals(Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase))
            await _stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), cancellationToken);

        var body = new MemoryStream();
        if (encoding is not null)
        {
            await ReadChunksAsync(body, cancellationToken);
        }
        else
        {
            if (length is null)
                throw new McpHttpException(411);
            if (!long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                throw new McpHttpException(400);
            if (count > MaxBodyBytes)
                throw new McpHttpException(413);

            await CopyAsync(body, (int)count, cancellationToken);
        }

        return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
    }

    private async Task ReadChunksAsync(MemoryStream body, CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await ReadLineAsync(1024, cancellationToken);
            var size = line.Split(';')[0].Trim();
            if (!int.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var count) || count < 0)
                throw new McpHttpException(400);

            if (count == 0)
                break;
            if (count > MaxBodyBytes - body.Length)
                throw new McpHttpException(413);

            await CopyAsync(body, count, cancellationToken);
            if ((await ReadLineAsync(2, cancellationToken)).Length != 0)
                throw new McpHttpException(400);
        }

        var remaining = MaxHeadBytes;
        while (await ReadLineAsync(remaining, cancellationToken) is { Length: > 0 } trailer)
            remaining -= trailer.Length + 2;
    }

    private async Task<string> ReadLineAsync(int limit, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (_start == _end)
                await FillAsync(cancellationToken);

            var next = (char)_buffer[_start++];
            if (next == '\n')
                return line.Length > 0 && line[^1] == '\r' ? line.ToString(0, line.Length - 1) : line.ToString();

            if (line.Length > limit)
                throw new McpHttpException(431);

            line.Append(next);
        }
    }

    private async Task CopyAsync(MemoryStream target, int count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            if (_start == _end)
                await FillAsync(cancellationToken);

            var take = Math.Min(count, _end - _start);
            target.Write(_buffer, _start, take);
            _start += take;
            count -= take;
        }
    }

    private async Task FillAsync(CancellationToken cancellationToken)
    {
        _start = 0;
        _end = await _stream.ReadAsync(_buffer, cancellationToken);
        if (_end == 0)
            throw new IOException("The client closed the connection before the request ended.");
    }
}
