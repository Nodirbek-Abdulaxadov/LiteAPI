/// <summary>
/// LiteWebApplication: signature-based routing with delegate support and auth.
/// </summary>
public class LiteWebApplication(
    Router router,
    ServiceCollection services,
    string[] urls,
    AuthenticationOptions authOptions,
    AuthorizationOptions authorizationOptions)
{
    private readonly HttpListener _listener = new();
    private readonly List<LiteMiddleware> _middlewares = [];
    private readonly CancellationTokenSource _shutdownCts = new();
    private Func<LiteHttpContext, Task>? _pipeline;

    public Router Router => router;
    public ServiceCollection Services => services;
    public AuthenticationOptions AuthOptions => authOptions;
    public AuthorizationOptions AuthorizationOptions => authorizationOptions;

    public static LiteWebApplicationBuilder CreateBuilder(string[] args) => new();

    #region Handlers
    public RouteDefinition Get(string path, Delegate handler) => router.Get(path, handler);
    public RouteDefinition Post(string path, Delegate handler) => router.Post(path, handler);
    public RouteDefinition Put(string path, Delegate handler) => router.Put(path, handler);
    public RouteDefinition Delete(string path, Delegate handler) => router.Delete(path, handler);
    public RouteDefinition Patch(string path, Delegate handler) => router.Patch(path, handler);
    public RouteDefinition Options(string path, Delegate handler) => router.Options(path, handler);
    public RouteDefinition Head(string path, Delegate handler) => router.Head(path, handler);
    public RouteDefinition Get(string path, RequestHandler handler) => router.Get(path, handler);
    public RouteDefinition Post(string path, RequestHandler handler) => router.Post(path, handler);
    public RouteDefinition Put(string path, RequestHandler handler) => router.Put(path, handler);
    public RouteDefinition Delete(string path, RequestHandler handler) => router.Delete(path, handler);
    public RouteDefinition Patch(string path, RequestHandler handler) => router.Patch(path, handler);
    public RouteDefinition Options(string path, RequestHandler handler) => router.Options(path, handler);
    public RouteDefinition Head(string path, RequestHandler handler) => router.Head(path, handler);

    /// <summary>Registration target of the LiteAPI source generator; see <see cref="Router.MapGenerated"/>.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public RouteDefinition MapGenerated(string method, string path, Delegate handler, Type delegateType, LiteAPI.Generated.RouteInvoker invoker)
        => router.MapGenerated(method, path, handler, delegateType, invoker);
    #endregion

    public void Use(LiteMiddleware middleware)
    {
        _middlewares.Add(middleware);
        _pipeline = null;
    }

    /// <summary>Use a middleware class implementing ILiteMiddleware.</summary>
    public void Use<T>() where T : ILiteMiddleware, new()
    {
        var instance = new T();
        Use(instance.InvokeAsync);
    }

    /// <summary>
    /// Signals every <c>Run*</c> loop to stop accepting new requests and let
    /// in-flight requests finish. Safe to call from a signal handler.
    /// </summary>
    public void StopAsync()
    {
        try { _shutdownCts.Cancel(); } catch { }
    }

    public void Run() => Run(new LiteServerOptions());

    internal Task<Response> ProcessRequestAsync(
        LiteHttpContext liteContext,
        RouteDefinition? matchedRoute,
        Dictionary<string, string> routeParams,
        LiteServerOptions options)
        => ProcessRequestCoreAsync(liteContext, matchedRoute, routeParams, options).AsTask();

    /// <summary>
    /// Runs the middleware pipeline and the matched route. With no middleware
    /// and a handler that finishes synchronously this completes without
    /// allocating a Task.
    /// </summary>
    internal ValueTask<Response> ProcessRequestCoreAsync(
        LiteHttpContext liteContext,
        RouteDefinition? matchedRoute,
        Dictionary<string, string> routeParams,
        LiteServerOptions options)
    {
        if (_middlewares.Count == 0)
        {
            if (matchedRoute is null)
            {
                var notFound = Response.NotFound();
                liteContext.Response = notFound;
                return new(notFound);
            }

            var pending = router.InvokeAsync(matchedRoute, liteContext.Request, routeParams, options.MaxRequestBodyBytes);
            if (pending.IsCompletedSuccessfully)
            {
                var response = pending.Result;
                liteContext.Response = response;
                return new(response ?? Response.NotFound());
            }
            return AwaitTerminalAsync(liteContext, pending);
        }

        liteContext.MatchedRoute = matchedRoute;
        liteContext.MaxRequestBodyBytes = options.MaxRequestBodyBytes;
        var pipeline = _pipeline ??= BuildPipeline();
        return RunPipelineAsync(liteContext, pipeline);
    }

    private static async ValueTask<Response> AwaitTerminalAsync(LiteHttpContext context, ValueTask<Response> pending)
    {
        var response = await pending.ConfigureAwait(false);
        context.Response = response;
        return response ?? Response.NotFound();
    }

    private static async ValueTask<Response> RunPipelineAsync(LiteHttpContext context, Func<LiteHttpContext, Task> pipeline)
    {
        await pipeline(context).ConfigureAwait(false);
        return context.Response ?? Response.NotFound();
    }

    /// <summary>
    /// Folds the middleware list into one delegate, once — not per request.
    /// Rebuilt if <see cref="Use(LiteMiddleware)"/> is called again.
    /// </summary>
    private Func<LiteHttpContext, Task> BuildPipeline()
    {
        Func<LiteHttpContext, Task> next = TerminalAsync;
        for (int i = _middlewares.Count - 1; i >= 0; i--)
        {
            var middleware = _middlewares[i];
            var inner = next;
            next = ctx => middleware(ctx, () => inner(ctx));
        }
        return next;
    }

    private async Task TerminalAsync(LiteHttpContext context)
    {
        context.Response = context.MatchedRoute is null
            ? Response.NotFound()
            : await router.InvokeAsync(context.MatchedRoute, context.Request, context.Params, context.MaxRequestBodyBytes).ConfigureAwait(false);
    }

    public void Run(LiteServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxConcurrentRequests < 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentRequests), "Must be >= 0 (0 = unlimited).");

        RunAsync(options).GetAwaiter().GetResult();
    }

    public async Task RunAsync(LiteServerOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new LiteServerOptions();
        using var concurrency = options.MaxConcurrentRequests > 0
            ? new SemaphoreSlim(options.MaxConcurrentRequests, options.MaxConcurrentRequests)
            : null;

        foreach (var url in urls)
            _listener.Prefixes.Add(url.EndsWith('/') ? url : url + "/");

        _listener.Start();
        Console.WriteLine($"LiteAPI listening on: {string.Join(", ", urls)}");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            try { _shutdownCts.Cancel(); } catch { }
        };

        // Lock-free in-flight tracking. ConcurrentDictionary's Add/Remove are
        // O(1) and don't contend with each other (unlike List<Task>.Remove which
        // is O(N) and forced everyone behind the same lock).
        var inFlight = new ConcurrentDictionary<Task, byte>();

        try
        {
            while (!linkedCts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().WaitAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (HttpListenerException) { break; }

                context.Request.SetServices(services);

                if (concurrency is not null)
                {
                    try
                    {
                        await concurrency.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        SafeClose(context);
                        break;
                    }
                }

                Task? task = null;
                task = Task.Run(async () =>
                {
                    try
                    {
                        await HandleContextAsync(context, options, linkedCts.Token);
                    }
                    finally
                    {
                        concurrency?.Release();
                        if (task is not null) inFlight.TryRemove(task, out _);
                    }
                });

                inFlight.TryAdd(task, 0);
            }
        }
        finally
        {
            var pending = inFlight.Keys.ToArray();
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { /* drain timeout — proceed with close */ }

            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, LiteServerOptions options, CancellationToken shutdownToken = default)
    {
        try
        {
            var request = context.Request;

            if (options.MaxRequestBodyBytes is long maxBytes
                && request.ContentLength64 > 0
                && request.ContentLength64 > maxBytes)
            {
                var tooLarge = Response.PayloadTooLarge($"Request body exceeds limit ({maxBytes} bytes).");
                await WriteResponseAsync(context.Response, tooLarge);
                return;
            }

            var method = request.HttpMethod.ToUpperInvariant();
            var path = request.Url!.AbsolutePath;

            router.TryResolve(method, path, out var matchedRoute, out var routeParams);

            var liteContext = context.GetContext(routeParams);
            liteContext.RouteMetadata = matchedRoute?.Metadata ?? new RouteMetadata { AllowAnonymous = true };

            var response = await ProcessRequestCoreAsync(liteContext, matchedRoute, routeParams, options).ConfigureAwait(false);

            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.ContentType;

            var hasRequestId = false;
            if (liteContext.ResponseHeadersOrNull is { } responseHeaders)
            {
                foreach (var header in responseHeaders)
                {
                    // ContentType/Length are properties on HttpListenerResponse;
                    // setting via Headers collection is rejected at runtime.
                    if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    hasRequestId |= string.Equals(header.Key, "X-Request-Id", StringComparison.OrdinalIgnoreCase);
                    context.Response.Headers[header.Key] = header.Value;
                }
            }
            if (!hasRequestId)
                context.Response.Headers["X-Request-Id"] = liteContext.TraceId;

            if (response.IsStreaming)
            {
                // Streaming: no Content-Length; flush incremental writes.
                // Pass the shutdown token so an SSE / long-poll handler stops
                // emitting promptly when the process is asked to drain.
                context.Response.SendChunked = true;
                await response.StreamWriter!(context.Response.OutputStream, shutdownToken).ConfigureAwait(false);
            }
            else if (response.HasDeferredBody)
            {
                // JSON helpers serialize straight into a pooled buffer.
                var buffer = LiteAPI.Http.PooledBufferWriter.Rent();
                try
                {
                    response.WriteDeferredBody(buffer);
                    context.Response.ContentLength64 = buffer.WrittenCount;
                    await context.Response.OutputStream.WriteAsync(buffer.WrittenMemory, shutdownToken).ConfigureAwait(false);
                }
                finally
                {
                    LiteAPI.Http.PooledBufferWriter.Return(buffer);
                }
            }
            else
            {
                context.Response.ContentLength64 = response.Body.Length;
                await context.Response.OutputStream.WriteAsync(response.Body, shutdownToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex}");
            try { context.Response.StatusCode = 500; } catch { }
        }
        finally
        {
            SafeClose(context);
        }
    }

    private static async Task WriteResponseAsync(HttpListenerResponse rawResponse, Response response)
    {
        rawResponse.StatusCode = response.StatusCode;
        rawResponse.ContentType = response.ContentType;
        rawResponse.ContentLength64 = response.Body.Length;
        if (response.Body.Length > 0)
            await rawResponse.OutputStream.WriteAsync(response.Body).ConfigureAwait(false);
    }

    private static void SafeClose(HttpListenerContext context)
    {
        try { context.Response.OutputStream.Close(); } catch { }
    }

    public void RunWithRust() => RunWithRust(new LiteServerOptions());

    public void RunWithRust(LiteServerOptions options)
        => RunWithRustAsync(options).GetAwaiter().GetResult();

    /// <summary>
    /// Serves through the embedded Rust listener until <paramref name="cancellationToken"/>
    /// fires, <see cref="StopAsync"/> is called or Ctrl+C is pressed; then
    /// stops accepting and lets in-flight requests finish for up to 10 seconds.
    /// The bind address comes from <c>LITEAPI_RUST_ADDR</c> (default <c>127.0.0.1:6080</c>;
    /// several, comma-separated, are bound together).
    /// </summary>
    public async Task RunWithRustAsync(LiteServerOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new LiteServerOptions();
        if (options.MaxConcurrentRequests < 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentRequests), "Must be >= 0 (0 = unlimited).");

        Console.WriteLine("Running LiteAPI using embedded Rust TCP listener...");
        var bridge = RustBridge.Start(this, options);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { _shutdownCts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            // Continuations run asynchronously: StopAsync() may be called from
            // a handler on an I/O thread, and the drain must not run there.
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (linkedCts.Token.Register(() => stopped.TrySetResult()))
            {
                await stopped.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            await Task.Run(() => bridge.Stop(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        }
    }
}
