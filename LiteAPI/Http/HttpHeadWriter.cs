using System.Buffers;
using System.Buffers.Text;

namespace LiteAPI.Http;

/// <summary>
/// Writes an HTTP/1.1 status line and header block as bytes, for the hosts
/// that frame responses themselves (the Rust listener). Status lines, the
/// <c>Date</c> header and common content types are pre-encoded.
/// </summary>
internal static class HttpHeadWriter
{
    private static readonly byte[]?[] s_statusLines = new byte[500][];
    private static Dictionary<string, byte[]> s_contentTypes = new(StringComparer.Ordinal);
    private static readonly object s_contentTypesLock = new();

    /// <summary>
    /// Writes the head of <paramref name="response"/> with the given body
    /// length. Returns true when the response asked for the connection to be
    /// closed (a <c>Connection: close</c> header set by the application) — the
    /// listener writes the <c>Connection</c> header itself.
    /// </summary>
    public static bool Write(IBufferWriter<byte> writer, LiteHttpContext context, Response response, int contentLength)
    {
        writer.Write(StatusLine(response.StatusCode));

        var close = false;
        var hasContentType = false;
        var hasDate = false;
        var hasRequestId = false;

        var headers = context.ResponseHeadersOrNull;
        if (headers is not null)
        {
            foreach (var h in headers)
            {
                var name = h.Key;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue; // framework-owned
                if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                {
                    close |= h.Value.Contains("close", StringComparison.OrdinalIgnoreCase);
                    continue; // the listener owns Connection
                }
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) hasContentType = true;
                else if (name.Equals("Date", StringComparison.OrdinalIgnoreCase)) hasDate = true;
                else if (name.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase)) hasRequestId = true;
                WriteHeader(writer, name, h.Value);
            }
        }

        if (!hasContentType && !string.IsNullOrWhiteSpace(response.ContentType))
            writer.Write(ContentTypeLine(response.ContentType));

        writer.Write("Content-Length: "u8);
        var span = writer.GetSpan(16);
        Utf8Formatter.TryFormat(contentLength, span, out var digits);
        writer.Advance(digits);
        writer.Write("\r\n"u8);

        if (!hasDate)
            writer.Write(DateHeader.Current);

        if (!hasRequestId)
        {
            writer.Write("X-Request-Id: "u8);
            if (context.TraceIdIfResolved is { } traceId)
            {
                WriteUtf8(writer, traceId);
            }
            else if (context.Request.TryGetHeader("X-Request-Id", out var incoming) && !string.IsNullOrWhiteSpace(incoming))
            {
                WriteUtf8(writer, incoming);
            }
            else
            {
                RequestId.WriteNext(writer.GetSpan(RequestId.Length));
                writer.Advance(RequestId.Length);
            }
            writer.Write("\r\n"u8);
        }

        writer.Write("\r\n"u8);
        return close;
    }

    public static ReadOnlySpan<byte> StatusLine(int statusCode)
    {
        if (statusCode is >= 100 and < 600)
        {
            return s_statusLines[statusCode - 100] ??= Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {statusCode} {ReasonPhrase(statusCode)}\r\n");
        }
        return Encoding.ASCII.GetBytes($"HTTP/1.1 {statusCode} {ReasonPhrase(statusCode)}\r\n");
    }

    private static byte[] ContentTypeLine(string contentType)
    {
        var map = Volatile.Read(ref s_contentTypes);
        if (map.TryGetValue(contentType, out var line)) return line;

        line = Encoding.UTF8.GetBytes("Content-Type: " + contentType + "\r\n");
        // Responses mostly reuse a handful of literal content types; cap the
        // cache so per-request generated values cannot grow it without bound.
        if (map.Count < 64)
        {
            lock (s_contentTypesLock)
            {
                var current = s_contentTypes;
                if (current.Count < 64 && !current.ContainsKey(contentType))
                {
                    // Copy-on-write: readers never see a dictionary being written.
                    var copy = new Dictionary<string, byte[]>(current, StringComparer.Ordinal) { [contentType] = line };
                    Volatile.Write(ref s_contentTypes, copy);
                }
            }
        }
        return line;
    }

    private static void WriteHeader(IBufferWriter<byte> writer, string name, string value)
    {
        WriteUtf8(writer, name);
        writer.Write(": "u8);
        // Header values go out as UTF-8 so non-ASCII text survives; for the
        // ASCII case it is the same bytes as Latin-1.
        WriteUtf8(writer, value);
        writer.Write("\r\n"u8);
    }

    private static void WriteUtf8(IBufferWriter<byte> writer, string text)
    {
        var span = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        var written = Encoding.UTF8.GetBytes(text, span);
        writer.Advance(written);
    }

    internal static string ReasonPhrase(int statusCode) => statusCode switch
    {
        100 => "Continue",
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        206 => "Partial Content",
        301 => "Moved Permanently",
        302 => "Found",
        303 => "See Other",
        304 => "Not Modified",
        307 => "Temporary Redirect",
        308 => "Permanent Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        406 => "Not Acceptable",
        408 => "Request Timeout",
        409 => "Conflict",
        410 => "Gone",
        412 => "Precondition Failed",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        422 => "Unprocessable Entity",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "OK"
    };

    /// <summary><c>Date: ...\r\n</c>, re-encoded at most once a second.</summary>
    private static class DateHeader
    {
        private static byte[] s_line = Build();
        private static long s_builtAt = Environment.TickCount64;

        public static ReadOnlySpan<byte> Current
        {
            get
            {
                var now = Environment.TickCount64;
                if (now - Volatile.Read(ref s_builtAt) >= 1000)
                {
                    Volatile.Write(ref s_line, Build());
                    Volatile.Write(ref s_builtAt, now);
                }
                return Volatile.Read(ref s_line);
            }
        }

        private static byte[] Build()
            => Encoding.ASCII.GetBytes("Date: " + DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture) + "\r\n");
    }
}
