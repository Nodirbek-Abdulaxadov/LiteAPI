using System.Runtime.InteropServices;

/// <summary>
/// The ABI v4 contract with <c>liteapi_rust</c>. Layouts mirror the
/// <c>#[repr(C)]</c> structs in <c>liteapi_rust/src/lib.rs</c>; change both
/// sides together and bump <see cref="AbiVersion"/>.
/// </summary>
internal static unsafe partial class RustNative
{
    private const string Lib = "liteapi_rust";

    internal const uint AbiVersion = 4;

    /// <summary><c>RequestView.Flags</c></summary>
    internal const uint RequestKeepAlive = 1;
    internal const uint RequestHttp10 = 2;

    /// <summary><c>liteapi_complete</c> flags</summary>
    internal const uint CompleteClose = 1;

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
        public Slice Addr;
        public uint WorkerThreads;
        public uint MaxConcurrent;
        public ulong MaxBodyBytes;
        public uint MaxHeaderBytes;
        public uint ReadTimeoutMs;
        public uint IdleTimeoutMs;
        public uint Backlog;
        /// <summary>Client-disconnect notification; unused by LiteAPI's host (null).</summary>
        public delegate* unmanaged[Cdecl]<nuint, ulong, void> OnAbort;
        /// <summary>Streamed-write flow control; unused by LiteAPI's host (null).</summary>
        public delegate* unmanaged[Cdecl]<nuint, void> OnDrain;
    }

    [LibraryImport(Lib)]
    internal static partial uint liteapi_abi_version();

    [LibraryImport(Lib)]
    internal static partial int liteapi_start(ListenerConfig* config, delegate* unmanaged[Cdecl]<nint, RequestView*, nuint> onRequest);

    [LibraryImport(Lib)]
    internal static partial int liteapi_complete(nint handle, byte* head, nuint headLength, byte* body, nuint bodyLength, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_stop(uint drainTimeoutMs);

    internal static string DescribeError(int code) => code switch
    {
        -1 => "invalid arguments",
        -2 => "ABI mismatch between LiteAPI and liteapi_rust",
        -3 => "a listener is already running in this process",
        -4 => "the native I/O runtime could not be created",
        -5 => "the address could not be bound (in use, or not resolvable)",
        -6 => "no listener is running",
        _ => $"error {code}"
    };
}
