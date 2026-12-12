using System.Runtime.InteropServices;
using System.Text;

namespace LiteAPI.Native;

/// <summary>
/// The ABI v5 contract with <c>liteapi_rust</c>. Layouts mirror the
/// <c>#[repr(C)]</c> structs in <c>LiteAPI/liteapi_rust/src/lib.rs</c>; change
/// both sides together and bump <see cref="AbiVersion"/>.
/// </summary>
internal static unsafe partial class NativeMethods
{
    private const string Lib = "liteapi_rust";

    internal const uint AbiVersion = 5;

    /// <summary><c>RequestView.Flags</c></summary>
    internal const uint RequestKeepAlive = 1;
    internal const uint RequestHttp10 = 2;
    /// <summary><c>Connection: upgrade</c> with an <c>Upgrade</c> header.</summary>
    internal const uint RequestUpgrade = 4;
    /// <summary>The body comes through <c>on_data</c>; the view is valid only during <c>on_request</c>.</summary>
    internal const uint RequestBodyStream = 8;
    /// <summary>The connection is TLS (an <c>https://</c> address).</summary>
    internal const uint RequestTls = 16;
    /// <summary>The request is an HTTP/2 stream.</summary>
    internal const uint RequestHttp2 = 32;

    /// <summary><c>liteapi_complete</c> / <c>liteapi_begin</c> / <c>liteapi_end</c>: close the connection afterwards.</summary>
    internal const uint CompleteClose = 1;
    /// <summary><c>liteapi_complete</c> / <c>liteapi_end</c>: drop the connection without (the rest of) the response.</summary>
    internal const uint CompleteAbort = 2;
    /// <summary><c>liteapi_begin</c>: frame each write as a chunk.</summary>
    internal const uint BeginChunked = 4;
    /// <summary><c>liteapi_begin</c>: a <c>101</c> head; the connection becomes a raw byte stream.</summary>
    internal const uint BeginUpgrade = 8;

    /// <summary><c>on_data</c> flags.</summary>
    internal const uint DataEnd = 1;
    internal const uint DataError = 2;

    /// <summary><c>ListenerConfig.Flags</c>: print nothing on start.</summary>
    internal const uint ConfigQuiet = 1;
    /// <summary><c>ListenerConfig.Flags</c>: no HTTP/2 (neither ALPN <c>h2</c> nor h2c).</summary>
    internal const uint ConfigHttp1Only = 2;

    internal const int WriteWait = 1;
    internal const int ErrClosed = -7;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Slice
    {
        public byte* Ptr;
        public nuint Len;

        public readonly ReadOnlySpan<byte> Span => Len == 0 ? default : new ReadOnlySpan<byte>(Ptr, checked((int)Len));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HeaderView
    {
        public Slice Name;
        public Slice Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RequestView
    {
        public Slice Method;
        /// <summary>Path plus <c>?query</c>, as sent.</summary>
        public Slice Target;
        public HeaderView* Headers;
        public nuint HeaderCount;
        public Slice Body;
        public Slice RemoteIp;
        public uint Flags;
        public uint RemotePort;
        public Slice LocalIp;
        public uint LocalPort;
        public ulong ConnectionId;
        public ulong RequestId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ListenerConfig
    {
        public uint Size;
        public uint AbiVersion;
        /// <summary>One address or several, comma-separated; port 0 picks a free one.</summary>
        public Slice Addr;
        public uint WorkerThreads;
        public uint MaxConcurrent;
        public ulong MaxBodyBytes;
        public uint MaxHeaderBytes;
        public uint ReadTimeoutMs;
        public uint IdleTimeoutMs;
        public uint Backlog;
        public uint Flags;
        /// <summary>Bodies larger than this (and chunked ones) stream through <c>OnData</c>, when set. 0: 256 KiB.</summary>
        public ulong BodyStreamThreshold;
        /// <summary>Passed back as the first argument of every <c>OnRequest</c>.</summary>
        public nuint Context;
        /// <summary>(context, handle, view) → request context for the callbacks below (0: none).</summary>
        public delegate* unmanaged[Cdecl]<nuint, nint, RequestView*, nuint> OnRequest;
        /// <summary>(request context, request id): the client went away.</summary>
        public delegate* unmanaged[Cdecl]<nuint, ulong, void> OnAbort;
        /// <summary>(request context): a streamed response may write again.</summary>
        public delegate* unmanaged[Cdecl]<nuint, void> OnDrain;
        /// <summary>(request context, request id, data, length, flags): inbound body or upgraded-connection bytes.</summary>
        public delegate* unmanaged[Cdecl]<nuint, ulong, byte*, nuint, uint, void> OnData;
        /// <summary>PEM certificate chain (leaf first) and private key, for <c>https://</c> addresses.</summary>
        public Slice TlsCertPem;
        public Slice TlsKeyPem;
    }

    [LibraryImport(Lib)]
    internal static partial uint liteapi_abi_version();

    [LibraryImport(Lib)]
    internal static partial int liteapi_start(ListenerConfig* config, nint* server);

    [LibraryImport(Lib)]
    internal static partial nint liteapi_server_addresses(nint server, byte* buffer, nuint capacity);

    [LibraryImport(Lib)]
    internal static partial int liteapi_stop(nint server, uint drainTimeoutMs);

    [LibraryImport(Lib)]
    internal static partial int liteapi_complete(nint handle, byte* head, nuint headLength, byte* body, nuint bodyLength, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_begin(nint handle, byte* head, nuint headLength, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_write(nint handle, byte* data, nuint length);

    [LibraryImport(Lib)]
    internal static partial int liteapi_end(nint handle, uint flags);

    /// <summary><c>liteapi_end</c> with trailer fields (<c>name: value\r\n</c> lines): HTTP/2 trailers, or the last chunk of a chunked HTTP/1.1 body.</summary>
    [LibraryImport(Lib)]
    internal static partial int liteapi_end_trailers(nint handle, byte* trailers, nuint length, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_consume(nint handle, nuint bytes);

    /// <summary>The ABI of the loaded native library (0 when it predates the version export).</summary>
    internal static uint LoadedAbiVersion()
    {
        try
        {
            return liteapi_abi_version();
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>The addresses the server bound: <c>ip:port</c>, or <c>https://ip:port</c> for TLS ones.</summary>
    internal static string[] ServerAddresses(nint server)
    {
        Span<byte> buffer = stackalloc byte[1024];
        nint length;
        fixed (byte* p = buffer)
            length = liteapi_server_addresses(server, p, (nuint)buffer.Length);
        if (length <= 0) return [];
        if (length > buffer.Length)
        {
            var big = new byte[length];
            fixed (byte* p = big)
                liteapi_server_addresses(server, p, (nuint)big.Length);
            return Encoding.UTF8.GetString(big).Split(',', StringSplitOptions.RemoveEmptyEntries);
        }
        return Encoding.UTF8.GetString(buffer[..(int)length]).Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    internal static string DescribeError(int code) => code switch
    {
        -1 => "invalid arguments",
        -2 => "ABI mismatch between the managed code and liteapi_rust",
        -4 => "the native I/O runtime could not be created",
        -5 => "an address could not be bound (in use, or not resolvable)",
        -6 => "no listener is running",
        -9 => "an https:// address needs a valid PEM certificate and private key",
        _ => $"error {code}",
    };
}
