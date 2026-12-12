using LiteAPI.Http;

/// <summary>
/// The managed half of one Rust listener (ABI v5). Rust reads and parses the
/// request and calls <see cref="OnRequest"/> with a view into its own buffers;
/// the request is queued to the thread pool (or run inline, see
/// <see cref="LiteServerOptions.RunHandlersInline"/>), goes through the same
/// pipeline as the managed host, and its response goes back with
/// <c>liteapi_complete</c> — whenever it is ready, from whatever thread. No
/// thread waits for a handler on either side.
/// </summary>
internal sealed unsafe class RustBridge
{
    private readonly LiteWebApplication _app;
    private readonly LiteServerOptions _options;
    private readonly bool _inline;
    // Never freed: a request still out after a timed-out drain may call back.
    private readonly GCHandle _self;
    private nint _server;
    private int _stopped;

    private RustBridge(LiteWebApplication app, LiteServerOptions options)
    {
        _app = app;
        _options = options;
        _inline = options.RunHandlersInline;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>The bound addresses (<c>ip:port</c>).</summary>
    public string[] Addresses => RustNative.ServerAddresses(_server);

    public static RustBridge Start(LiteWebApplication app, LiteServerOptions options)
    {
        var abi = RustNative.LoadedAbiVersion();
        if (abi != RustNative.AbiVersion)
        {
            throw new InvalidOperationException(abi == 0
                ? $"The liteapi_rust native library predates LiteAPI's native ABI v{RustNative.AbiVersion}. Rebuild it " +
                  "(scripts/build-rust-native.sh or .ps1) or restore the LiteAPI.Native package so the matching library is used."
                : $"The liteapi_rust native library speaks ABI v{abi}, this LiteAPI needs v{RustNative.AbiVersion}. " +
                  "The native library and LiteAPI.dll come from different builds.");
        }

        var bridge = new RustBridge(app, options);

        // LITEAPI_RUST_* are read here, through .NET, and passed in the
        // config: on Linux/macOS Environment.SetEnvironmentVariable does not
        // reach the native environment, so a value set from code (or a test)
        // would be invisible to the listener otherwise.
        var addr = Environment.GetEnvironmentVariable("LITEAPI_RUST_ADDR");
        var addrBytes = string.IsNullOrWhiteSpace(addr) ? null : Encoding.UTF8.GetBytes(addr.Trim());
        byte[]? certPem = null, keyPem = null;
        if (addr is not null && addr.Contains("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (options.ServerCertificate is null)
                throw new InvalidOperationException(
                    "An https:// address in LITEAPI_RUST_ADDR needs LiteServerOptions.ServerCertificate (e.g. X509Certificate2.CreateFromPemFile(cert, key)).");
            (certPem, keyPem) = LiteAPI.Native.TlsPem.Export(options.ServerCertificate, options.ServerCertificateChain);
        }

        int rc;
        nint server;
        fixed (byte* addrPtr = addrBytes)
        fixed (byte* cert = certPem)
        fixed (byte* key = keyPem)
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
                BodyStreamThreshold = (ulong)Math.Max(1, options.MaxBufferedRequestBodyBytes),
                Flags = options.EnableHttp2 ? 0 : RustNative.ConfigHttp1Only,
                Context = (nuint)GCHandle.ToIntPtr(bridge._self),
                OnRequest = &OnRequest,
                OnData = &OnData,
                TlsCertPem = new RustNative.Slice { Ptr = cert, Len = (nuint)(certPem?.Length ?? 0) },
                TlsKeyPem = new RustNative.Slice { Ptr = key, Len = (nuint)(keyPem?.Length ?? 0) },
            };
            rc = RustNative.liteapi_start(&config, &server);
        }

        if (rc != 0)
            throw new InvalidOperationException($"The Rust listener did not start: {RustNative.DescribeError(rc)}.");

        bridge._server = server;
        return bridge;
    }

    private static uint EnvUInt(string name)
        => uint.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static uint SecondsToMs(uint seconds) => (uint)Math.Min((ulong)seconds * 1000, uint.MaxValue);

    /// <summary>Stops accepting and waits up to <paramref name="drainTimeout"/> for open requests.</summary>
    public void Stop(TimeSpan drainTimeout)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        RustNative.liteapi_stop(_server, (uint)Math.Clamp(drainTimeout.TotalMilliseconds, 0, uint.MaxValue));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint OnRequest(nuint context, nint handle, RustNative.RequestView* view)
    {
        // Nothing may escape into native code from here.
        RustBridge bridge;
        RustHttpContext request;
        try
        {
            bridge = (RustBridge)GCHandle.FromIntPtr((nint)context).Target!;
            request = RustHttpContext.Create(handle, view, bridge._app, bridge._options);
        }
        catch (Exception ex)
        {
            RustHttpContext.CompleteWithError(handle, ex);
            return 0;
        }

        if (bridge._inline)
            request.Execute();
        else
            ThreadPool.UnsafeQueueUserWorkItem(request, preferLocal: false);

        // A context only for a body that streams in (on_data); none otherwise.
        return request.Slot;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnData(nuint context, ulong requestId, byte* data, nuint length, uint flags)
    {
        try { RustHttpContext.Slots.Get(context)?.OnData(requestId, new ReadOnlySpan<byte>(data, checked((int)length)), flags); }
        catch { }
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

    /// <summary>Requests whose body streams in, by the context number given to the listener.</summary>
    internal static readonly LiteAPI.Native.ContextSlots<RustHttpContext> Slots = new();

    private readonly nint _handle;
    private readonly object _sync = new();
    private LiteAPI.Native.InboundBuffer? _inbound;
    private ulong _requestId;

    /// <summary>The context number for on_data (0: the body arrived whole).</summary>
    internal nuint Slot { get; private set; }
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
        RustHttpContext? owner = null;
        LiteAPI.Native.InboundBuffer? inbound = null;
        if ((view->Flags & RustNative.RequestBodyStream) != 0)
        {
            // Too large (or chunked) to buffer: it follows through on_data.
            inbound = new LiteAPI.Native.InboundBuffer(taken => owner?.GiveCredit(taken));
            body = inbound;
            bodyLength = -1;
        }
        else if (bodyLength == 0)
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
        var context = new RustHttpContext(handle, request, app, options, isHead: ReferenceEquals(method, "HEAD"));
        if (inbound is not null)
        {
            // The view is valid only during on_request for a streamed body.
            request.MaterializeAndDetach();
            context._inbound = inbound;
            context._requestId = view->RequestId;
            owner = context;
            context.Slot = Slots.Add(context);
        }
        return context;
    }

    /// <summary>From an I/O thread: body bytes (or their end) for <paramref name="requestId"/>.</summary>
    internal void OnData(ulong requestId, ReadOnlySpan<byte> data, uint flags)
    {
        lock (_sync)
        {
            if (_inbound is not { } inbound || _requestId != requestId || _completed != 0) return;
            inbound.Append(data);
            if ((flags & RustNative.DataError) != 0)
                inbound.Complete(new IOException("The request body broke off: the client went away, or it was malformed or over the size limit."));
            else if ((flags & RustNative.DataEnd) != 0)
                inbound.Complete();
        }
    }

    /// <summary>The handler read <paramref name="bytes"/> of the body: the listener may send that much more.</summary>
    private unsafe void GiveCredit(long bytes)
    {
        lock (_sync)
        {
            if (_completed == 0 && bytes > 0) RustNative.liteapi_consume(_handle, (nuint)bytes);
        }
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
        if (_inbound is null)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        }
        else
        {
            // The body's reader may be giving credit back on another thread.
            lock (_sync)
            {
                if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            }
            Slots.Remove(Slot);
            _inbound.Complete();
        }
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
