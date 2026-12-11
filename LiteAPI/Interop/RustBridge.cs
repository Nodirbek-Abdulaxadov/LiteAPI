using LiteAPI.Http;

/// <summary>
/// The managed half of the Rust listener (ABI v4). Rust reads and parses the
/// request and calls <see cref="OnRequest"/> with a view into its own buffers;
/// the request is queued to the thread pool (or run inline, see
/// <see cref="LiteServerOptions.RunHandlersInline"/>), goes through the same
/// pipeline as the managed host, and its response goes back with
/// <c>liteapi_complete</c> — whenever it is ready, from whatever thread. No
/// thread waits for a handler on either side.
/// </summary>
internal static unsafe class RustBridge
{
    private static LiteWebApplication? s_app;
    private static LiteServerOptions s_options = new();
    private static bool s_inline;
    private static int s_running;

    public static void Start(LiteWebApplication app, LiteServerOptions options)
    {
        if (Interlocked.CompareExchange(ref s_running, 1, 0) != 0)
            throw new InvalidOperationException("The Rust listener is already running in this process.");

        try
        {
            uint abi;
            try
            {
                abi = RustNative.liteapi_abi_version();
            }
            catch (EntryPointNotFoundException)
            {
                throw new InvalidOperationException(
                    "The liteapi_rust native library predates LiteAPI's native ABI v4. Rebuild it " +
                    "(scripts/build-rust-native.sh or .ps1) or restore the LiteAPI.Core package so the matching library is used.");
            }
            if (abi != RustNative.AbiVersion)
            {
                throw new InvalidOperationException(
                    $"The liteapi_rust native library speaks ABI v{abi}, this LiteAPI needs v{RustNative.AbiVersion}. " +
                    "The native library and LiteAPI.dll come from different builds.");
            }

            s_app = app;
            s_options = options;
            s_inline = options.RunHandlersInline;

            // LITEAPI_RUST_* are read here, through .NET, and passed in the
            // config: on Linux/macOS Environment.SetEnvironmentVariable does
            // not reach the native environment, so a value set from code (or
            // a test) would be invisible to the listener otherwise.
            var addr = Environment.GetEnvironmentVariable("LITEAPI_RUST_ADDR");
            var addrBytes = string.IsNullOrWhiteSpace(addr) ? null : Encoding.UTF8.GetBytes(addr.Trim());

            int rc;
            fixed (byte* addrPtr = addrBytes)
            {
                var config = new RustNative.ListenerConfig
                {
                    Size = (uint)sizeof(RustNative.ListenerConfig),
                    AbiVersion = RustNative.AbiVersion,
                    Addr = new RustNative.Slice { Ptr = addrPtr, Len = (nuint)(addrBytes?.Length ?? 0) },
                    WorkerThreads = EnvUInt("LITEAPI_RUST_WORKER_THREADS"),
                    MaxConcurrent = options.MaxConcurrentRequests > 0
                        ? (uint)options.MaxConcurrentRequests
                        : EnvUInt("LITEAPI_RUST_MAX_CONCURRENT"),
                    MaxBodyBytes = options.MaxRequestBodyBytes is long max && max > 0 ? (ulong)max : 0,
                    MaxHeaderBytes = EnvUInt("LITEAPI_RUST_MAX_HEADER_BYTES"),
                    ReadTimeoutMs = SecondsToMs(EnvUInt("LITEAPI_RUST_READ_TIMEOUT_SECS")),
                    IdleTimeoutMs = SecondsToMs(EnvUInt("LITEAPI_RUST_IDLE_TIMEOUT_SECS")),
                };
                rc = RustNative.liteapi_start(&config, &OnRequest);
            }

            if (rc != 0)
                throw new InvalidOperationException($"The Rust listener did not start: {RustNative.DescribeError(rc)}.");
        }
        catch
        {
            s_app = null;
            Volatile.Write(ref s_running, 0);
            throw;
        }
    }

    private static uint EnvUInt(string name)
        => uint.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static uint SecondsToMs(uint seconds) => (uint)Math.Min((ulong)seconds * 1000, uint.MaxValue);

    /// <summary>Stops accepting and waits up to <paramref name="drainTimeout"/> for open requests.</summary>
    public static void Stop(TimeSpan drainTimeout)
    {
        if (Interlocked.CompareExchange(ref s_running, 0, 1) != 1) return;
        RustNative.liteapi_stop((uint)Math.Clamp(drainTimeout.TotalMilliseconds, 0, uint.MaxValue));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint OnRequest(nint handle, RustNative.RequestView* view)
    {
        // Nothing may escape into native code from here.
        RustHttpContext context;
        try
        {
            context = RustHttpContext.Create(handle, view, s_app!, s_options);
        }
        catch (Exception ex)
        {
            RustHttpContext.CompleteWithError(handle, ex);
            return 0;
        }

        if (s_inline)
            context.Execute();
        else
            ThreadPool.UnsafeQueueUserWorkItem(context, preferLocal: false);

        // No context: this host does not take abort / drain callbacks.
        return 0;
    }
}

/// <summary>
/// One request from the Rust listener: the context the pipeline sees, and the
/// thread-pool work item that runs it.
/// </summary>
internal sealed class RustHttpContext : LiteHttpContext, IThreadPoolWorkItem
{
    private static readonly Dictionary<string, string> s_noParams = new(StringComparer.OrdinalIgnoreCase);
    private static readonly RouteMetadata s_unresolved = new();
    private static readonly byte[] s_fallback500 =
        "HTTP/1.1 500 Internal Server Error\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private readonly nint _handle;
    private readonly LiteWebApplication _app;
    private readonly LiteServerOptions _options;
    private readonly bool _isHead;
    private int _completed;

    private RustHttpContext(nint handle, LiteRequest request, LiteWebApplication app, LiteServerOptions options, bool isHead)
        : base(request, s_noParams, s_unresolved)
    {
        _handle = handle;
        _app = app;
        _options = options;
        _isHead = isHead;
    }

    public static unsafe RustHttpContext Create(nint handle, RustNative.RequestView* view, LiteWebApplication app, LiteServerOptions options)
    {
        var method = InternMethod(view->Method.Span);

        var target = view->Target.Span;
        var q = target.IndexOf((byte)'?');
        var pathBytes = q < 0 ? target : target[..q];
        var path = pathBytes.IsEmpty ? "/" : Encoding.UTF8.GetString(pathBytes);

        byte* query = null;
        var queryLength = 0;
        if (q >= 0 && q + 1 < target.Length)
        {
            query = view->Target.Ptr + q + 1;
            queryLength = target.Length - q - 1;
        }

        // The body is copied out of native memory: a stream a handler keeps
        // past the response must never read memory the listener reuses.
        var bodyLength = checked((int)view->Body.Len);
        Stream body;
        if (bodyLength == 0)
        {
            body = Stream.Null;
        }
        else
        {
            var bytes = GC.AllocateUninitializedArray<byte>(bodyLength);
            view->Body.Span.CopyTo(bytes);
            body = new MemoryStream(bytes, 0, bodyLength, writable: false, publiclyVisible: true);
        }

        var request = new LiteRequest(view, method, path, query, queryLength, body, bodyLength);
        return new RustHttpContext(handle, request, app, options, isHead: ReferenceEquals(method, "HEAD"));
    }

    /// <summary>Runs the request. Never throws: whatever happens, the request is completed once.</summary>
    public void Execute()
    {
        ValueTask<Response> pending;
        try
        {
            _app.Router.TryResolve(Request.Method, Request.Path, out var route, out var routeParams);
            Params = routeParams;
            RouteMetadata = route?.Metadata ?? new RouteMetadata { AllowAnonymous = true };
            pending = _app.ProcessRequestCoreAsync(this, route, routeParams, _options);
        }
        catch (Exception ex)
        {
            Finish(Response.InternalServerError(ex.Message));
            return;
        }

        if (pending.IsCompletedSuccessfully)
            Finish(pending.Result);
        else
            _ = FinishWhenDoneAsync(pending);
    }

    private async Task FinishWhenDoneAsync(ValueTask<Response> pending)
    {
        Response response;
        try
        {
            response = await pending.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response = Response.InternalServerError(ex.Message);
        }
        Finish(response);
    }

    private void Finish(Response response)
    {
        if (response.IsStreaming && !_isHead)
        {
            _ = FinishStreamingAsync(response);
            return;
        }

        try
        {
            Complete(response, streamedBody: null);
        }
        catch (Exception ex)
        {
            CompleteAfterFailure(ex);
        }
    }

    private async Task FinishStreamingAsync(Response response)
    {
        try
        {
            // The listener takes one buffer per response, so a streamed body is
            // collected first (the managed host streams it chunked).
            var collected = new MemoryStream();
            await response.StreamWriter!(collected, CancellationToken.None).ConfigureAwait(false);
            Complete(response, new ArraySegment<byte>(collected.GetBuffer(), 0, (int)collected.Length));
        }
        catch (Exception ex)
        {
            CompleteAfterFailure(ex);
        }
    }

    private void Complete(Response response, ArraySegment<byte>? streamedBody)
    {
        var head = PooledBufferWriter.Rent();
        PooledBufferWriter? json = null;
        try
        {
            ReadOnlySpan<byte> body;
            if (_isHead)
            {
                body = default;
            }
            else if (streamedBody is { } streamed)
            {
                body = streamed;
            }
            else if (response.HasDeferredBody)
            {
                json = PooledBufferWriter.Rent();
                response.WriteDeferredBody(json);
                body = json.WrittenSpan;
            }
            else
            {
                body = response.Body;
            }

            var close = HttpHeadWriter.Write(head, this, response, body.Length);
            Send(head.WrittenSpan, body, close);
        }
        finally
        {
            PooledBufferWriter.Return(head);
            if (json is not null) PooledBufferWriter.Return(json);
        }
    }

    private void CompleteAfterFailure(Exception ex)
    {
        try
        {
            Complete(Response.InternalServerError(ex.Message), streamedBody: null);
        }
        catch
        {
            Send(s_fallback500, default, close: true);
        }
    }

    /// <summary>Hands the response to the listener. After this the request's native memory is gone.</summary>
    private unsafe void Send(ReadOnlySpan<byte> head, ReadOnlySpan<byte> body, bool close)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        Request.DetachNative();
        fixed (byte* h = head)
        fixed (byte* b = body)
        {
            RustNative.liteapi_complete(_handle, h, (nuint)head.Length, b, (nuint)body.Length, close ? RustNative.CompleteClose : 0);
        }
    }

    /// <summary>For a request that failed before it had a context.</summary>
    public static unsafe void CompleteWithError(nint handle, Exception ex)
    {
        try { Console.Error.WriteLine($"LiteAPI: could not read a request from the Rust listener: {ex}"); } catch { }
        fixed (byte* h = s_fallback500)
        {
            RustNative.liteapi_complete(handle, h, (nuint)s_fallback500.Length, null, 0, RustNative.CompleteClose);
        }
    }

    private static string InternMethod(ReadOnlySpan<byte> method)
    {
        switch (method.Length)
        {
            case 3:
                if (method.SequenceEqual("GET"u8)) return "GET";
                if (method.SequenceEqual("PUT"u8)) return "PUT";
                break;
            case 4:
                if (method.SequenceEqual("POST"u8)) return "POST";
                if (method.SequenceEqual("HEAD"u8)) return "HEAD";
                break;
            case 5:
                if (method.SequenceEqual("PATCH"u8)) return "PATCH";
                break;
            case 6:
                if (method.SequenceEqual("DELETE"u8)) return "DELETE";
                break;
            case 7:
                if (method.SequenceEqual("OPTIONS"u8)) return "OPTIONS";
                break;
        }
        return Encoding.ASCII.GetString(method);
    }
}
