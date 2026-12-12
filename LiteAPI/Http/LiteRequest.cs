using System.Net;

namespace LiteAPI.Http;

/// <summary>
/// A host-independent view of the request. Headers, query and remote address
/// are materialized on first access: a handler that never looks at them costs
/// no dictionary and no strings for them.
/// </summary>
public sealed unsafe class LiteRequest
{
    private Dictionary<string, string>? _headers;
    private Dictionary<string, string>? _query;
    private string? _rawQuery;          // without '?'; managed and raw hosts
    private string? _contentType;
    private bool _contentTypeResolved;
    private string? _remoteIp;
    private bool _remoteIpResolved;

    // Rust host: the request lives in native memory until it is completed.
    private RustNative.RequestView* _view;
    private byte* _queryPtr;
    private int _queryLength;
    private bool _detached;

    public string Method { get; }
    public string Path { get; }

    public Dictionary<string, string> Headers => _headers ??= LoadHeaders();
    public Dictionary<string, string> Query => _query ??= LoadQuery();
    public long ContentLength { get; }

    public string? ContentType
    {
        get
        {
            if (!_contentTypeResolved)
            {
                _contentType = TryGetHeader("Content-Type", out var ct) ? ct : null;
                _contentTypeResolved = true;
            }
            return _contentType;
        }
    }

    public Stream BodyStream { get; }

    public string? RemoteIp
    {
        get
        {
            if (!_remoteIpResolved)
            {
                _remoteIp = LoadRemoteIp();
                _remoteIpResolved = true;
            }
            return _remoteIp;
        }
    }

    /// <summary>
    /// Available only when running via HttpListener.
    /// </summary>
    public HttpListenerRequest? Raw { get; }

    internal LiteRequest(HttpListenerRequest rawRequest)
    {
        Raw = rawRequest;
        Method = rawRequest.HttpMethod;
        Path = rawRequest.Url?.AbsolutePath ?? "/";
        ContentLength = rawRequest.ContentLength64;
        BodyStream = rawRequest.InputStream;
        _contentType = rawRequest.ContentType;
        _contentTypeResolved = true;

        var query = rawRequest.Url?.Query;
        _rawQuery = string.IsNullOrEmpty(query) ? null : query.TrimStart('?');
    }

    internal LiteRequest(
        string method,
        string path,
        Dictionary<string, string>? headers,
        Dictionary<string, string>? query,
        Stream bodyStream,
        long contentLength,
        string? contentType,
        string? remoteIp)
    {
        Method = method;
        Path = path;
        _headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _query = query ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        BodyStream = bodyStream;
        ContentLength = contentLength;
        _contentType = contentType;
        _contentTypeResolved = true;
        _remoteIp = remoteIp;
        _remoteIpResolved = true;
    }

    /// <summary>
    /// A request read by the Rust listener. <paramref name="view"/> stays valid
    /// until the host calls <see cref="DetachNative"/> right before completing.
    /// </summary>
    internal LiteRequest(RustNative.RequestView* view, string method, string path, byte* query, int queryLength, Stream bodyStream, long contentLength)
    {
        _view = view;
        Method = method;
        Path = path;
        _queryPtr = query;
        _queryLength = queryLength;
        BodyStream = bodyStream;
        ContentLength = contentLength;
    }

    /// <summary>
    /// Looks a header up without building the whole <see cref="Headers"/>
    /// dictionary (case-insensitive; the last occurrence wins).
    /// </summary>
    internal bool TryGetHeader(string name, out string value)
    {
        if (_headers is not null)
            return _headers.TryGetValue(name, out value!);

        if (_view is not null)
        {
            string? found = null;
            var headers = _view->Headers;
            for (nuint i = 0; i < _view->HeaderCount; i++)
            {
                if (AsciiEqualsIgnoreCase(headers[i].Name.Span, name))
                    found = Encoding.UTF8.GetString(headers[i].Value.Span).Trim();
            }
            value = found!;
            return found is not null;
        }

        if (Raw is not null)
        {
            value = Raw.Headers[name]!;
            return value is not null;
        }

        ThrowIfDetached();
        value = null!;
        return false;
    }

    /// <summary>
    /// The Rust host is about to hand the request memory back: anything not
    /// read by now cannot be read afterwards.
    /// </summary>
    /// <summary>
    /// Reads everything lazy out of the native view now, then detaches: for a
    /// request whose body streams, the view is valid only while it is handed over.
    /// </summary>
    internal void MaterializeAndDetach()
    {
        _ = Headers;
        _ = Query;
        _ = ContentType;
        _ = RemoteIp;
        DetachNative();
    }

    internal void DetachNative()
    {
        if (_view is null) return;
        _view = null;
        _queryPtr = null;
        _detached = true;
    }

    private Dictionary<string, string> LoadHeaders()
    {
        if (Raw is not null)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in Raw.Headers.AllKeys)
            {
                if (key is not null)
                    dict[key] = Raw.Headers[key]!;
            }
            return dict;
        }

        if (_view is not null)
        {
            var count = (int)_view->HeaderCount;
            var dict = new Dictionary<string, string>(count, StringComparer.OrdinalIgnoreCase);
            var headers = _view->Headers;
            for (int i = 0; i < count; i++)
            {
                var name = headers[i].Name.Span;
                if (name.IsEmpty) continue;
                dict[Encoding.UTF8.GetString(name)] = Encoding.UTF8.GetString(headers[i].Value.Span).Trim();
            }
            return dict;
        }

        ThrowIfDetached();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, string> LoadQuery()
    {
        string? raw = _rawQuery;
        if (raw is null && _queryLength > 0)
        {
            // The query string lived in native memory; gone once detached.
            if (_queryPtr is null) ThrowIfDetached();
            raw = Encoding.UTF8.GetString(_queryPtr, _queryLength);
        }

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(raw)) return dict;

        var parsed = HttpUtility.ParseQueryString(raw);
        foreach (string? key in parsed.AllKeys)
        {
            if (key is not null)
                dict[key] = parsed[key]!;
        }
        return dict;
    }

    private string? LoadRemoteIp()
    {
        if (Raw is not null)
            return Raw.RemoteEndPoint?.Address.ToString();
        if (_view is not null)
            return _view->RemoteIp.Len == 0 ? null : Encoding.ASCII.GetString(_view->RemoteIp.Span);
        ThrowIfDetached();
        return null;
    }

    private void ThrowIfDetached()
    {
        if (_detached)
            throw new InvalidOperationException(
                "The request has completed; headers, query and remote address that were not read during the request are no longer available.");
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> bytes, string text)
    {
        if (bytes.Length != text.Length) return false;
        for (int i = 0; i < bytes.Length; i++)
        {
            var a = bytes[i];
            var b = text[i];
            if (a == b) continue;
            if ((uint)((a | 0x20) - 'a') <= 'z' - 'a' && (a | 0x20) == (b | 0x20)) continue;
            return false;
        }
        return true;
    }
}
