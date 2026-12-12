using System.Buffers;
using System.Buffers.Text;
using System.Text;
using LiteAPI.Native;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace LiteAPI.AspNetCore;

internal enum BodyFraming
{
    /// <summary>The whole body is known: <c>Content-Length</c> is its size.</summary>
    Length,
    /// <summary>HEAD: no body; the app's <c>Content-Length</c> is kept, else the size it wrote.</summary>
    Head,
    /// <summary>Streamed, <c>Transfer-Encoding: chunked</c>.</summary>
    Chunked,
    /// <summary>Streamed with the app's own <c>Content-Length</c>.</summary>
    Raw,
    /// <summary>Streamed to HTTP/1.0: the end of the body is the end of the connection.</summary>
    CloseDelimited,
    /// <summary>A <c>101</c>: no body framing; <c>Connection</c> / <c>Upgrade</c> go out as the app set them.</summary>
    Upgrade,
}

internal static unsafe class ResponseHead
{
    private static readonly byte[]?[] s_statusLines = new byte[]?[600];
    private static readonly byte[] s_fallback500 =
        "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
    private static long s_dateSecond = -1;
    private static byte[] s_dateLine = [];

    /// <summary>Writes the status line and headers; returns whether the app asked to close the connection.</summary>
    public static bool Write(ArrayBufferWriter<byte> head, int status, string? reason, IHeaderDictionary headers,
        BodyFraming framing, long length)
    {
        head.ResetWrittenCount();
        if (reason is null && status is >= 100 and < 600)
        {
            head.Write(s_statusLines[status] ??= Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {ReasonPhrases.GetReasonPhrase(status)}\r\n"));
        }
        else
        {
            WriteLatin1(head, $"HTTP/1.1 {status} {reason ?? ReasonPhrases.GetReasonPhrase(status)}\r\n");
        }

        var close = false;
        var keepLength = framing is BodyFraming.Raw or BodyFraming.Head;
        var keepConnection = framing is BodyFraming.Upgrade;
        if (headers is HeaderDictionary dictionary)
        {
            foreach (var header in dictionary)
                WriteHeader(head, header.Key, header.Value, keepLength, keepConnection, ref close);
        }
        else
        {
            foreach (var header in headers)
                WriteHeader(head, header.Key, header.Value, keepLength, keepConnection, ref close);
        }

        var bodyless = status < 200 || status == 204 || status == 304;
        switch (framing)
        {
            case BodyFraming.Length when !bodyless:
                WriteContentLength(head, length);
                break;
            case BodyFraming.Head when !bodyless && headers.ContentLength is null:
                WriteContentLength(head, length);
                break;
            case BodyFraming.Chunked:
                head.Write("Transfer-Encoding: chunked\r\n"u8);
                break;
        }
        head.Write(DateLine());
        head.Write("\r\n"u8);
        return close;
    }

    private static void WriteHeader(ArrayBufferWriter<byte> head, string name, StringValues values, bool keepLength,
        bool keepConnection, ref bool close)
    {
        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            if (!keepLength) return;
        }
        else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) && !keepConnection)
        {
            // The listener writes Connection itself, from this flag and the request.
            close |= values.ToString().Contains("close", StringComparison.OrdinalIgnoreCase);
            return;
        }

        foreach (var value in values)
        {
            WriteLatin1(head, name);
            head.Write(": "u8);
            WriteLatin1(head, value ?? "");
            head.Write("\r\n"u8);
        }
    }

    private static void WriteContentLength(ArrayBufferWriter<byte> head, long length)
    {
        head.Write("Content-Length: "u8);
        Utf8Formatter.TryFormat(length, head.GetSpan(20), out var written);
        head.Advance(written);
        head.Write("\r\n"u8);
    }

    private static void WriteLatin1(ArrayBufferWriter<byte> head, string s)
    {
        var n = Encoding.Latin1.GetBytes(s, head.GetSpan(s.Length));
        head.Advance(n);
    }

    private static byte[] DateLine()
    {
        var now = DateTimeOffset.UtcNow;
        var second = now.ToUnixTimeSeconds();
        if (second != Volatile.Read(ref s_dateSecond))
        {
            s_dateLine = Encoding.ASCII.GetBytes($"Date: {now:r}\r\n");
            Volatile.Write(ref s_dateSecond, second);
        }
        return s_dateLine;
    }

    public static void SendFallback500(nint handle)
    {
        if (handle == 0) return;
        fixed (byte* h = s_fallback500)
        {
            NativeMethods.liteapi_complete(handle, h, (nuint)s_fallback500.Length, null, 0, NativeMethods.CompleteClose);
        }
    }
}

internal static class KnownHeaderNames
{
    private static readonly (byte[] Bytes, string Name)[] s_known = new[]
    {
        "Host", "User-Agent", "Accept", "Accept-Encoding", "Accept-Language", "Connection", "Content-Type",
        "Content-Length", "Cookie", "Authorization", "Cache-Control", "Origin", "Referer", "Transfer-Encoding",
        "Expect", "If-None-Match", "If-Modified-Since", "X-Forwarded-For", "X-Forwarded-Proto", "X-Request-Id",
        "Upgrade", "Pragma", "Sec-Fetch-Mode", "Sec-Fetch-Site", "Sec-Fetch-Dest",
    }.Select(n => (Encoding.ASCII.GetBytes(n), n)).ToArray();

    public static int Count => s_known.Length;

    /// <summary>The header's name, as a shared string when it is a common one (<paramref name="index"/> ≥ 0).</summary>
    public static string Get(ReadOnlySpan<byte> name, out int index)
    {
        for (var i = 0; i < s_known.Length; i++)
        {
            var (bytes, known) = s_known[i];
            if (bytes.Length == name.Length && Ascii.EqualsIgnoreCase(name, bytes))
            {
                index = i;
                return known;
            }
        }
        index = -1;
        return Encoding.ASCII.GetString(name);
    }
}
