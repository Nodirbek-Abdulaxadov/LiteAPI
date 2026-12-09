using LiteAPI.Http;

public class LiteHttpContext
{
    private string? _traceId;
    private Dictionary<string, string>? _responseHeaders;

    /// <summary>
    /// The request id: the incoming <c>X-Request-Id</c> header when the client
    /// sent one, a generated id otherwise. Resolved on first access. Every
    /// response carries it back as <c>X-Request-Id</c> unless a middleware set
    /// that header itself.
    /// </summary>
    public string TraceId
    {
        get => _traceId ??= Request.TryGetHeader("X-Request-Id", out var incoming) && !string.IsNullOrWhiteSpace(incoming)
            ? incoming
            : RequestId.Next();
        set => _traceId = value;
    }

    public string Method => Request.Method;
    public string Path => Request.Path;

    public Dictionary<string, string> Headers => Request.Headers;
    public Dictionary<string, string> Query => Request.Query;
    public Dictionary<string, string> Params { get; internal set; }
    public long ContentLength => Request.ContentLength;
    public string? ContentType => Request.ContentType;

    public LiteRequest Request { get; }

    /// <summary>
    /// Response headers set by middlewares / features.
    /// In <see cref="HttpListener"/> mode these are flushed to the underlying
    /// <see cref="HttpListenerResponse"/> at write time — do not also write to
    /// <c>RawResponse.Headers</c> in user code, the host does it for you.
    /// </summary>
    public Dictionary<string, string> ResponseHeaders => _responseHeaders ??= new(StringComparer.OrdinalIgnoreCase);

    public HttpListenerRequest? RawRequest => Request.Raw;
    public HttpListenerResponse? RawResponse { get; }

    public Response? Response { get; set; }
    public RouteMetadata RouteMetadata { get; set; } = null!;

    public string? RemoteIp => Request.RemoteIp;

    /// <summary>Response headers, or null when nothing set any (no dictionary was made).</summary>
    internal Dictionary<string, string>? ResponseHeadersOrNull => _responseHeaders;

    /// <summary>The trace id if something already resolved it; does not resolve it.</summary>
    internal string? TraceIdIfResolved => _traceId;

    /// <summary>The matched route and body limit, for the request pipeline's terminal step.</summary>
    internal RouteDefinition? MatchedRoute { get; set; }
    internal long? MaxRequestBodyBytes { get; set; }

    public LiteHttpContext(HttpListenerContext context, Dictionary<string, string>? routeParams = null)
    {
        RawResponse = context.Response;
        Request = new LiteRequest(context.Request);
        Params = routeParams ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        RouteMetadata = new RouteMetadata();
    }

    internal LiteHttpContext(LiteRequest request, Dictionary<string, string>? routeParams = null)
    {
        Request = request;
        Params = routeParams ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        RouteMetadata = new RouteMetadata();
    }

    /// <summary>For hosts that set <see cref="Params"/> and <see cref="RouteMetadata"/> once the route is resolved.</summary>
    private protected LiteHttpContext(LiteRequest request, Dictionary<string, string> routeParams, RouteMetadata metadata)
    {
        Request = request;
        Params = routeParams;
        RouteMetadata = metadata;
    }

    /// <summary>
    /// Sets a response header. Header writes are buffered until the host
    /// flushes them onto the underlying response — calling this twice with
    /// the same name overwrites the previous value, never duplicates.
    /// </summary>
    public void SetResponseHeader(string name, string value)
        => ResponseHeaders[name] = value;
}
