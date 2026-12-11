using System.Runtime.InteropServices;

namespace LiteAPI.AspNetCore;

/// <summary>
/// liteapi_rust, ABI v4. Layouts mirror the <c>#[repr(C)]</c> structs in
/// LiteAPI/liteapi_rust/src/lib.rs (and LiteAPI/Interop/RustNative.cs).
/// </summary>
internal static unsafe partial class Native
{
    private const string Lib = "liteapi_rust";

    internal const uint AbiVersion = 4;

    /// <summary><c>RequestView.Flags</c></summary>
    internal const uint RequestHttp10 = 2;

    /// <summary>complete / begin / end: close the connection afterwards.</summary>
    internal const uint CompleteClose = 1;
    /// <summary>complete / end: drop the connection without (the rest of) the response.</summary>
    internal const uint CompleteAbort = 2;
    /// <summary>begin: frame each write as a chunk.</summary>
    internal const uint BeginChunked = 4;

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
        public delegate* unmanaged[Cdecl]<nuint, ulong, void> OnAbort;
        public delegate* unmanaged[Cdecl]<nuint, void> OnDrain;
    }

    [LibraryImport(Lib)]
    internal static partial uint liteapi_abi_version();

    [LibraryImport(Lib)]
    internal static partial int liteapi_start(ListenerConfig* config, delegate* unmanaged[Cdecl]<nint, RequestView*, nuint> onRequest);

    [LibraryImport(Lib)]
    internal static partial int liteapi_complete(nint handle, byte* head, nuint headLength, byte* body, nuint bodyLength, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_begin(nint handle, byte* head, nuint headLength, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_write(nint handle, byte* data, nuint length);

    [LibraryImport(Lib)]
    internal static partial int liteapi_end(nint handle, uint flags);

    [LibraryImport(Lib)]
    internal static partial int liteapi_stop(uint drainTimeoutMs);

    internal static string DescribeError(int code) => code switch
    {
        -1 => "invalid arguments",
        -2 => "ABI mismatch between LiteAPI.AspNetCore and liteapi_rust",
        -3 => "a listener is already running in this process",
        -4 => "the native I/O runtime could not be created",
        -5 => "the address could not be bound (in use, or not resolvable)",
        -6 => "no listener is running",
        _ => $"error {code}",
    };
}
