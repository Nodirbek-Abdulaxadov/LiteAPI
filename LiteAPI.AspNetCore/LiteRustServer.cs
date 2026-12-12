using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using LiteAPI.Native;
using Microsoft.Extensions.Options;

namespace LiteAPI.AspNetCore;

/// <summary>Hosting extensions for LiteAPI's Rust listener.</summary>
public static class LiteRustWebHostBuilderExtensions
{
    /// <summary>
    /// Serves the app with LiteAPI's Rust HTTP/1.1 listener instead of Kestrel.
    /// The app itself (endpoints, controllers, middleware, services) is unchanged.
    /// </summary>
    public static IWebHostBuilder UseLiteRust(this IWebHostBuilder builder, Action<LiteRustServerOptions>? configure = null)
        => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IServer, LiteRustServer>();
            if (configure is not null) services.Configure(configure);
        });
}

/// <summary>Settings of <see cref="LiteRustServer"/>. Zero values use the listener's defaults (or its <c>LITEAPI_RUST_*</c> variables).</summary>
public sealed class LiteRustServerOptions
{
    /// <summary>I/O threads. 0: half the logical cores.</summary>
    public int WorkerThreads { get; set; }

    /// <summary>Requests inside the app at the same time. 0: no limit.</summary>
    public int MaxConcurrentRequests { get; set; }

    /// <summary>Larger request bodies are answered 413 before the app runs. <c>null</c>: no limit. Default: 30,000,000 bytes, as Kestrel.</summary>
    public long? MaxRequestBodySize { get; set; } = 30_000_000;

    /// <summary>Limit of the request line and headers together (431). 0: 64 KiB.</summary>
    public int MaxRequestHeadersTotalSize { get; set; }

    /// <summary>Time to receive a request once it started. <c>null</c>: 30 s.</summary>
    public TimeSpan? RequestTimeout { get; set; }

    /// <summary>Keep-alive idle time between requests. <c>null</c>: 15 s.</summary>
    public TimeSpan? KeepAliveTimeout { get; set; }

    /// <summary>
    /// Run the request pipeline on the I/O thread that read the request, with no hop to the
    /// thread pool: the fastest setting for short handlers, but a handler that blocks (long CPU
    /// work, a synchronous wait) holds up the other connections of that thread until its first
    /// real <c>await</c>. Default: false.
    /// </summary>
    public bool RunHandlersInline { get; set; }

    /// <summary>
    /// Keep a response in memory until it ends and send it in one piece with a
    /// <c>Content-Length</c> (default), unless the app streams: it calls
    /// <c>DisableBuffering()</c>, the content type is <c>text/event-stream</c>, or more than
    /// <see cref="ResponseBufferSize"/> bytes are written. Then flushes go out at once,
    /// chunked. False: every flush goes out at once, as with Kestrel.
    /// </summary>
    public bool BufferResponses { get; set; } = true;

    /// <summary>Buffered bytes past which a response streams. Default 64 KiB.</summary>
    public int ResponseBufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// Request bodies up to this size are read in full before the app runs (the fastest path);
    /// larger ones, and chunked ones, stream to the app as it reads them, with backpressure.
    /// Default 256 KiB.
    /// </summary>
    public long MaxBufferedRequestBodySize { get; set; } = 256 * 1024;

    /// <summary>
    /// The certificate for <c>https://</c> addresses (TLS 1.2/1.3 in the listener, rustls). Its key
    /// must be exportable: <c>X509Certificate2.CreateFromPemFile(cert, key)</c>, or a PFX loaded with
    /// <c>X509KeyStorageFlags.Exportable</c>.
    /// </summary>
    public X509Certificate2? ServerCertificate { get; set; }

    /// <summary>Intermediate certificates sent after <see cref="ServerCertificate"/>.</summary>
    public X509Certificate2Collection? ServerCertificateChain { get; set; }

    /// <summary>
    /// HTTP/2: over TLS when the client offers <c>h2</c> (ALPN), and in cleartext when a connection
    /// opens with the HTTP/2 preface (h2c, as gRPC clients do). Default: true.
    /// </summary>
    public bool EnableHttp2 { get; set; } = true;
}

/// <summary>
/// An ASP.NET Core <see cref="IServer"/> on LiteAPI's Rust listener (liteapi_rust, ABI v5).
/// Binds every address of the host (port 0 picks a free one; the bound ones are reported back).
/// </summary>
public sealed unsafe class LiteRustServer : IServer
{
    private readonly ServerAddressesFeature _addresses = new();
    private readonly LiteRustServerOptions _options;
    private nint _server;
    private int _state; // 0 new, 1 started, 2 stopped

    /// <summary>Created by the host; see <see cref="LiteRustWebHostBuilderExtensions.UseLiteRust"/>.</summary>
    public LiteRustServer(IOptions<LiteRustServerOptions> options)
    {
        _options = options.Value;
        Features.Set<IServerAddressesFeature>(_addresses);
    }

    /// <inheritdoc />
    public IFeatureCollection Features { get; } = new FeatureCollection();

    /// <inheritdoc />
    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            throw new InvalidOperationException("This server was started already.");

        var abi = NativeMethods.LoadedAbiVersion();
        if (abi != NativeMethods.AbiVersion)
        {
            _state = 0;
            throw new InvalidOperationException(
                $"The liteapi_rust native library speaks ABI v{abi}, LiteAPI.AspNetCore needs v{NativeMethods.AbiVersion}: they come from different builds.");
        }

        // The dispatcher stays reachable from native callbacks for the life of
        // the process: a request still out after a timed-out drain may call back.
        var dispatcher = new Dispatcher<TContext>(application, _options);
        var context = GCHandle.ToIntPtr(GCHandle.Alloc(dispatcher));
        var addresses = ResolveAddresses().ToList();
        var addr = string.Join(",", addresses);
        var addrBytes = Encoding.UTF8.GetBytes(addr);
        byte[]? certPem = null, keyPem = null;
        if (addresses.Any(a => a.StartsWith("https://", StringComparison.Ordinal)))
        {
            if (_options.ServerCertificate is null)
            {
                _state = 0;
                throw new InvalidOperationException(
                    "An https:// address needs LiteRustServerOptions.ServerCertificate (e.g. X509Certificate2.CreateFromPemFile(cert, key)).");
            }
            (certPem, keyPem) = TlsPem.Export(_options.ServerCertificate, _options.ServerCertificateChain);
        }
        int rc;
        nint server;
        fixed (byte* p = addrBytes)
        fixed (byte* cert = certPem)
        fixed (byte* key = keyPem)
        {
            var config = new NativeMethods.ListenerConfig
            {
                Size = (uint)sizeof(NativeMethods.ListenerConfig),
                AbiVersion = NativeMethods.AbiVersion,
                Addr = new NativeMethods.Slice { Ptr = p, Len = (nuint)addrBytes.Length },
                WorkerThreads = (uint)Math.Max(0, _options.WorkerThreads),
                MaxConcurrent = (uint)Math.Max(0, _options.MaxConcurrentRequests),
                MaxBodyBytes = _options.MaxRequestBodySize is long max && max > 0 ? (ulong)max : 0,
                MaxHeaderBytes = (uint)Math.Max(0, _options.MaxRequestHeadersTotalSize),
                ReadTimeoutMs = Milliseconds(_options.RequestTimeout),
                IdleTimeoutMs = Milliseconds(_options.KeepAliveTimeout),
                // The host logs "Now listening on" from the addresses feature.
                Flags = NativeMethods.ConfigQuiet | (_options.EnableHttp2 ? 0 : NativeMethods.ConfigHttp1Only),
                BodyStreamThreshold = (ulong)Math.Max(1, _options.MaxBufferedRequestBodySize),
                Context = (nuint)context,
                OnRequest = &Dispatcher.OnRequest,
                OnAbort = &Dispatcher.OnAbort,
                OnDrain = &Dispatcher.OnDrain,
                OnData = &Dispatcher.OnData,
                TlsCertPem = new NativeMethods.Slice { Ptr = cert, Len = (nuint)(certPem?.Length ?? 0) },
                TlsKeyPem = new NativeMethods.Slice { Ptr = key, Len = (nuint)(keyPem?.Length ?? 0) },
            };
            rc = NativeMethods.liteapi_start(&config, &server);
        }
        if (rc != 0)
        {
            _state = 0;
            throw new InvalidOperationException($"LiteAPI's Rust listener did not start on {addr}: {NativeMethods.DescribeError(rc)}.");
        }

        _server = server;
        _addresses.Addresses.Clear();
        foreach (var bound in NativeMethods.ServerAddresses(server))
            _addresses.Addresses.Add(bound.StartsWith("https://", StringComparison.Ordinal) ? bound : "http://" + bound);
        return Task.CompletedTask;
    }

    private static uint Milliseconds(TimeSpan? value)
        => value is { } t && t > TimeSpan.Zero ? (uint)Math.Min(t.TotalMilliseconds, uint.MaxValue) : 0;

    /// <summary>The host's addresses as <c>ip:port</c> (<c>https://ip:port</c> for TLS); <c>http://localhost:5000</c> when it has none.</summary>
    private IEnumerable<string> ResolveAddresses()
    {
        var urls = _addresses.Addresses.Count > 0 ? _addresses.Addresses.ToArray() : ["http://localhost:5000"];
        foreach (var url in urls)
        {
            var binding = BindingAddress.Parse(url);
            var https = string.Equals(binding.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            if (!https && !string.Equals(binding.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"LiteAPI's Rust listener serves http:// and https:// addresses, not '{url}'.");
            var host = binding.Host switch
            {
                "localhost" => "127.0.0.1",
                "*" or "+" or "" => "0.0.0.0",
                var h => h.Trim('[', ']'),
            };
            var hostPort = host.Contains(':') ? $"[{host}]:{binding.Port}" : $"{host}:{binding.Port}";
            yield return https ? "https://" + hostPort : hostPort;
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _state, 2, 1) != 1) return Task.CompletedTask;
        var server = _server;
        // liteapi_stop blocks while it drains; keep it off the caller's thread.
        return Task.Run(() => NativeMethods.liteapi_stop(server, 10_000), CancellationToken.None);
    }

    /// <inheritdoc />
    public void Dispose() => StopAsync(default).GetAwaiter().GetResult();
}

internal abstract unsafe class Dispatcher
{
    /// <summary>Copies the request out of native memory and runs or queues it. Throws only before that.</summary>
    internal abstract nuint Dispatch(nint handle, NativeMethods.RequestView* view);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static nuint OnRequest(nuint context, nint handle, NativeMethods.RequestView* view)
    {
        try
        {
            return ((Dispatcher)GCHandle.FromIntPtr((nint)context).Target!).Dispatch(handle, view);
        }
        catch
        {
            ResponseHead.SendFallback500(handle);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnAbort(nuint context, ulong requestId)
    {
        try { RequestSlots.Get(context)?.OnClientGone(requestId); }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnDrain(nuint context)
    {
        try { RequestSlots.Get(context)?.OnDrained(); }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnData(nuint context, ulong requestId, byte* data, nuint length, uint flags)
    {
        try { RequestSlots.Get(context)?.OnData(requestId, new ReadOnlySpan<byte>(data, checked((int)length)), flags); }
        catch { }
    }
}

internal sealed unsafe class Dispatcher<TContext>(IHttpApplication<TContext> app, LiteRustServerOptions options) : Dispatcher
    where TContext : notnull
{
    private const int MaxPooled = 1024;
    private readonly System.Collections.Concurrent.ConcurrentQueue<RustRequest<TContext>> _pool = new();
    private int _pooled;

    internal override nuint Dispatch(nint handle, NativeMethods.RequestView* view)
    {
        if (_pool.TryDequeue(out var request))
            Interlocked.Decrement(ref _pooled);
        else
            request = new RustRequest<TContext>(this, app, options);

        // Copying the request out waits for the thread pool, off the I/O thread,
        // unless its body streams (that view lasts only through this call).
        if (options.RunHandlersInline || (view->Flags & NativeMethods.RequestBodyStream) != 0)
            request.Init(handle, view);
        else
            request.Defer(handle, view);
        if (options.RunHandlersInline)
            request.Execute();
        else
            ThreadPool.UnsafeQueueUserWorkItem(request, preferLocal: false);
        return request.Context;
    }

    internal void Return(RustRequest<TContext> request)
    {
        if (Interlocked.Increment(ref _pooled) <= MaxPooled)
        {
            _pool.Enqueue(request);
        }
        else
        {
            Interlocked.Decrement(ref _pooled);
            request.Release();
        }
    }
}

/// <summary>
/// Request objects by the context number the listener hands back in its
/// callbacks. A slot can be reused once its object leaves the pool; a late
/// callback for the old request then fails the request-id check.
/// </summary>
internal static class RequestSlots
{
    private static readonly object s_lock = new();
    private static readonly Stack<int> s_free = new();
    private static RustRequest?[] s_slots = new RustRequest?[256];
    private static int s_next;

    public static nuint Add(RustRequest request)
    {
        lock (s_lock)
        {
            var i = s_free.Count > 0 ? s_free.Pop() : s_next++;
            if (i >= s_slots.Length)
            {
                var grown = new RustRequest?[s_slots.Length * 2];
                Array.Copy(s_slots, grown, s_slots.Length);
                Volatile.Write(ref s_slots, grown);
            }
            Volatile.Write(ref s_slots[i], request);
            return (nuint)(i + 1);
        }
    }

    public static void Remove(nuint context)
    {
        lock (s_lock)
        {
            var i = (int)context - 1;
            Volatile.Write(ref s_slots[i], null);
            s_free.Push(i);
        }
    }

    public static RustRequest? Get(nuint context)
    {
        var slots = Volatile.Read(ref s_slots);
        var i = (long)context - 1;
        return (ulong)i < (ulong)slots.Length ? Volatile.Read(ref slots[i]) : null;
    }
}
