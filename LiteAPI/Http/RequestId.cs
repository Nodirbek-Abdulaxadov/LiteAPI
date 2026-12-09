using System.Security.Cryptography;

namespace LiteAPI.Http;

/// <summary>
/// Request ids for <c>X-Request-Id</c>: a random per-process prefix and a
/// counter, as 32 lowercase hex digits (the same shape as <c>Guid.ToString("n")</c>).
/// Cheaper than a <see cref="Guid"/> per request, and the Rust host writes it
/// straight into the response bytes without making a string at all.
/// </summary>
internal static class RequestId
{
    public const int Length = 32;

    private static readonly ulong s_prefix = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    private static long s_counter;

    public static string Next()
        => string.Create(Length, (ulong)Interlocked.Increment(ref s_counter), static (span, n) =>
        {
            WriteHex(s_prefix, span[..16]);
            WriteHex(n, span[16..]);
        });

    public static void WriteNext(Span<byte> destination)
    {
        var n = (ulong)Interlocked.Increment(ref s_counter);
        WriteHex(s_prefix, destination[..16]);
        WriteHex(n, destination.Slice(16, 16));
    }

    private static void WriteHex(ulong value, Span<char> destination)
    {
        for (int i = 15; i >= 0; i--)
        {
            destination[i] = "0123456789abcdef"[(int)(value & 0xF)];
            value >>= 4;
        }
    }

    private static void WriteHex(ulong value, Span<byte> destination)
    {
        for (int i = 15; i >= 0; i--)
        {
            destination[i] = "0123456789abcdef"u8[(int)(value & 0xF)];
            value >>= 4;
        }
    }
}
