using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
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
}

/// <summary>An ASP.NET Core <see cref="IServer"/> on LiteAPI's Rust listener (liteapi_rust, ABI v4). One per process.</summary>
public sealed unsafe class LiteRustServer : IServer
{
    private static int s_running;
    private readonly ServerAddressesFeature _addresses = new();
    private readonly LiteRustServerOptions _options;
    private bool _started;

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
        if (Interlocked.Exchange(ref s_running, 1) != 0)
            throw new InvalidOperationException("The LiteAPI Rust listener is already running in this process.");
        try
        {
            uint abi;
            try
            {
                abi = Native.liteapi_abi_version();
            }
            catch (EntryPointNotFoundException)
            {
                abi = 0;
            }
            if (abi != Native.AbiVersion)
                throw new InvalidOperationException(
                    $"The liteapi_rust native library speaks ABI v{abi}, LiteAPI.AspNetCore needs v{Native.AbiVersion}: they come from different builds.");

            Dispatcher.Current = new Dispatcher<TContext>(application, _options);
            var addr = ResolveAddress();
            var addrBytes = Encoding.UTF8.GetBytes(addr);
            int rc;
            fixed (byte* p = addrBytes)
            {
                var config = new Native.ListenerConfig
                {
                    Size = (uint)sizeof(Native.ListenerConfig),
                    AbiVersion = Native.AbiVersion,
                    Addr = new Native.Slice { Ptr = p, Len = (nuint)addrBytes.Length },
                    WorkerThreads = (uint)Math.Max(0, _options.WorkerThreads),
                    MaxConcurrent = (uint)Math.Max(0, _options.MaxConcurrentRequests),
                    MaxBodyBytes = _options.MaxRequestBodySize is long max && max > 0 ? (ulong)max : 0,
                    MaxHeaderBytes = (uint)Math.Max(0, _options.MaxRequestHeadersTotalSize),
                    ReadTimeoutMs = Milliseconds(_options.RequestTimeout),
                    IdleTimeoutMs = Milliseconds(_options.KeepAliveTimeout),
                    OnAbort = &Dispatcher.OnAbort,
                    OnDrain = &Dispatcher.OnDrain,
                };
                rc = Native.liteapi_start(&config, &Dispatcher.OnRequest);
            }
            if (rc != 0)
                throw new InvalidOperationException($"The LiteAPI Rust listener did not start on {addr}: {Native.DescribeError(rc)}.");

            _started = true;
            _addresses.Addresses.Clear();
            _addresses.Addresses.Add("http://" + addr);
            return Task.CompletedTask;
        }
        catch
        {
            Dispatcher.Current = null;
            Volatile.Write(ref s_running, 0);
            throw;
        }
    }

    private static uint Milliseconds(TimeSpan? value)
        => value is { } t && t > TimeSpan.Zero ? (uint)Math.Min(t.TotalMilliseconds, uint.MaxValue) : 0;

    private string ResolveAddress()
    {
        var url = _addresses.Addresses.FirstOrDefault() ?? "http://localhost:5000";
        var binding = BindingAddress.Parse(url);
        if (!string.Equals(binding.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"LiteAPI's Rust listener serves plain HTTP only; '{url}' needs a TLS-terminating proxy in front.");
        var host = binding.Host switch
        {
            "localhost" => "127.0.0.1",
            "*" or "+" or "" => "0.0.0.0",
            var h => h.Trim('[', ']'),
        };
        return host.Contains(':') ? $"[{host}]:{binding.Port}" : $"{host}:{binding.Port}";
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started) return Task.CompletedTask;
        _started = false;
        // liteapi_stop blocks while it drains; keep it off the caller's thread.
        return Task.Run(() =>
        {
            Native.liteapi_stop(10_000);
            Volatile.Write(ref s_running, 0);
        }, CancellationToken.None);
    }

    /// <inheritdoc />
    public void Dispose() => StopAsync(default).GetAwaiter().GetResult();
}

internal abstract unsafe class Dispatcher
{
    internal static Dispatcher? Current;

    /// <summary>Copies the request out of native memory and runs or queues it. Throws only before that.</summary>
    internal abstract nuint Dispatch(nint handle, Native.RequestView* view);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static nuint OnRequest(nint handle, Native.RequestView* view)
    {
        try
        {
            return Current!.Dispatch(handle, view);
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
}

internal sealed unsafe class Dispatcher<TContext>(IHttpApplication<TContext> app, LiteRustServerOptions options) : Dispatcher
    where TContext : notnull
{
    private const int MaxPooled = 1024;
    private readonly System.Collections.Concurrent.ConcurrentQueue<RustRequest<TContext>> _pool = new();
    private int _pooled;

    internal override nuint Dispatch(nint handle, Native.RequestView* view)
    {
        if (_pool.TryDequeue(out var request))
            Interlocked.Decrement(ref _pooled);
        else
            request = new RustRequest<TContext>(this, app, options);

        request.Init(handle, view);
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
