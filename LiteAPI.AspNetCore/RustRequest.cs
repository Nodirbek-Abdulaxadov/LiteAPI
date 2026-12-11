using System.Buffers;
using System.Collections;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Threading.Tasks.Sources;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace LiteAPI.AspNetCore;

/// <summary>
/// One request from the listener: its whole feature collection and the
/// features themselves (as Kestrel's HttpProtocol is), pooled. The request is
/// copied out of native memory up front. The response is buffered and sent in
/// one <c>liteapi_complete</c>, or — when the app streams — sent with
/// <c>liteapi_begin</c> / <c>liteapi_write</c> (with the listener's flow
/// control) / <c>liteapi_end</c>.
/// </summary>
internal abstract class RustRequest :
    IFeatureCollection,
    IHttpRequestFeature,
    IHttpResponseFeature,
    IHttpResponseBodyFeature,
    IHttpRequestBodyDetectionFeature,
    IRequestBodyPipeFeature,
    IHttpRequestLifetimeFeature,
    IHttpRequestIdentifierFeature,
    IHttpConnectionFeature,
    IHttpMaxRequestBodySizeFeature,
    IValueTaskSource<bool>
{
    private static long s_traceIds;

    internal readonly LiteRustServerOptions Options;
    internal readonly nuint Context;

    private readonly HeaderDictionary _requestHeaders = new();
    private readonly HeaderDictionary _responseHeaders = new();
    private readonly RequestBody _requestBody = new();
    private readonly ResponseBodyWriter _responseBody;
    private readonly ResponseBodyStream _responseStream;
    private readonly ArrayBufferWriter<byte> _head = new(512);
    private readonly object _sync = new();

    private nint _handle;
    private ulong _requestId;
    private ulong _connectionId;

    private IHeaderDictionary _requestHeadersRef;
    private Stream _requestStreamRef;
    private PipeReader? _replacedBodyReader;
    private string? _rawTarget;
    private string? _traceId;

    private readonly byte[] _remoteIpText = new byte[64];
    private readonly byte[] _localIpText = new byte[64];
    private int _remoteIpLength;
    private int _localIpLength;
    private IPAddress? _remoteIp;
    private IPAddress? _localIp;
    private bool _remoteIpResolved;
    private bool _localIpResolved;
    private string? _connectionIdText;

    private IHeaderDictionary _responseHeadersRef;
    private Stream _responseStreamRef;
    private bool _hasStarted;
    private bool _streaming;
    private bool _responseSent;
    private bool _bufferingDisabled;
    private long _declaredLength = -1;
    private long _streamedBytes;
    private volatile bool _clientGone;
    private bool _abortRequested;
    private List<(Func<object, Task> Callback, object State)>? _onStarting;
    private List<(Func<object, Task> Callback, object State)>? _onCompleted;

    private CancellationTokenSource? _abortCts;
    private bool _aborted;
    private CancellationToken? _requestAbortedOverride;

    private ManualResetValueTaskSourceCore<bool> _drain;

    // Features set by the host and middleware: a few per request, so a short
    // list scanned by reference beats a dictionary.
    private Type?[] _extraKeys = new Type?[8];
    private object?[] _extraValues = new object?[8];
    private int _extraCount;
    private int _revision;

    protected RustRequest(LiteRustServerOptions options)
    {
        Options = options;
        _responseBody = new ResponseBodyWriter(this);
        _responseStream = new ResponseBodyStream(_responseBody, this);
        _requestHeadersRef = _requestHeaders;
        _responseHeadersRef = _responseHeaders;
        _requestStreamRef = Stream.Null;
        _responseStreamRef = _responseStream;
        _drain.RunContinuationsAsynchronously = true;
        Context = RequestSlots.Add(this);
    }

    /// <summary>Gives up the callback slot (the object leaves the pool).</summary>
    internal void Release() => RequestSlots.Remove(Context);

    // ---- request in -------------------------------------------------------

    public unsafe void Init(nint handle, Native.RequestView* view)
    {
        _handle = handle;
        _connectionId = view->ConnectionId;
        Method = InternMethod(view->Method.Span);
        Protocol = (view->Flags & Native.RequestHttp10) != 0 ? "HTTP/1.0" : "HTTP/1.1";

        var target = view->Target.Span;
        var q = target.IndexOf((byte)'?');
        Path = DecodePath(q < 0 ? target : target[..q]);
        QueryString = q < 0 || q == target.Length - 1 ? "" : Encoding.UTF8.GetString(target[q..]);

        for (nuint i = 0; i < view->HeaderCount; i++)
        {
            ref var h = ref view->Headers[i];
            var name = KnownHeaderNames.Get(h.Name.Span);
            var value = Encoding.Latin1.GetString(h.Value.Span);
            _requestHeaders[name] = _requestHeaders.TryGetValue(name, out var existing)
                ? StringValues.Concat(existing, value)
                : new StringValues(value);
        }

        _requestBody.Load(view->Body.Span);
        _requestStreamRef = view->Body.Len == 0 ? Stream.Null : _requestBody.Stream;

        _remoteIpLength = CopyAddress(view->RemoteIp.Span, _remoteIpText);
        _localIpLength = CopyAddress(view->LocalIp.Span, _localIpText);
        RemotePort = (int)view->RemotePort;
        LocalPort = (int)view->LocalPort;

        // Last: from here an abort callback for this request id may act.
        Volatile.Write(ref _requestId, view->RequestId);
    }

    private static int CopyAddress(ReadOnlySpan<byte> text, byte[] into)
    {
        if (text.Length > into.Length) return 0;
        text.CopyTo(into);
        return text.Length;
    }

    private static IPAddress? ParseAddress(byte[] text, int length)
    {
        if (length == 0) return null;
        Span<char> chars = stackalloc char[64];
        for (var i = 0; i < length; i++) chars[i] = (char)text[i];
        return IPAddress.TryParse(chars[..length], out var ip) ? ip : null;
    }

    private static string InternMethod(ReadOnlySpan<byte> method) => method switch
    {
        _ when method.SequenceEqual("GET"u8) => "GET",
        _ when method.SequenceEqual("POST"u8) => "POST",
        _ when method.SequenceEqual("PUT"u8) => "PUT",
        _ when method.SequenceEqual("DELETE"u8) => "DELETE",
        _ when method.SequenceEqual("PATCH"u8) => "PATCH",
        _ when method.SequenceEqual("HEAD"u8) => "HEAD",
        _ when method.SequenceEqual("OPTIONS"u8) => "OPTIONS",
        _ => Encoding.ASCII.GetString(method),
    };

    private static string DecodePath(ReadOnlySpan<byte> path)
    {
        if (path.Length == 1 && path[0] == (byte)'/') return "/";
        // absolute-form (GET http://host/path): keep the path.
        if (path.Length > 0 && path[0] != (byte)'/')
        {
            var scheme = path.IndexOf("://"u8);
            if (scheme > 0)
            {
                var rest = path[(scheme + 3)..];
                var slash = rest.IndexOf((byte)'/');
                path = slash < 0 ? "/"u8 : rest[slash..];
            }
        }
        var s = Encoding.UTF8.GetString(path);
        return path.IndexOf((byte)'%') < 0 ? s : PathString.FromUriComponent(s).Value ?? s;
    }

    // ---- response out -----------------------------------------------------

    /// <summary>No streaming and no callbacks left: the response can go out without awaiting anything.</summary>
    protected bool CanFinishSynchronously =>
        !_streaming
        && (_hasStarted || _onStarting is null || _onStarting.Count == 0)
        && (_onCompleted is null || _onCompleted.Count == 0);

    /// <summary>Sends what is left of the response (or a 500 / an abort), unless it went already.</summary>
    protected async ValueTask<Exception?> CompleteResponseAsync(Exception? error)
    {
        if (_responseSent) return error;
        if (!_hasStarted)
        {
            try
            {
                await FireOnStartingAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error ??= ex;
            }
        }
        if (_streaming)
            await EndStreamAsync(error).ConfigureAwait(false);
        else
            SendBuffered(error);
        return error;
    }

    protected async Task FireOnCompletedAsync()
    {
        if (_onCompleted is not { Count: > 0 } completed) return;
        for (var i = completed.Count - 1; i >= 0; i--)
        {
            try { await completed[i].Callback(completed[i].State).ConfigureAwait(false); }
            catch { }
        }
    }

    private async Task FireOnStartingAsync()
    {
        if (_hasStarted) return;
        _hasStarted = true;
        if (_onStarting is { } starting)
        {
            for (var i = starting.Count - 1; i >= 0; i--)
                await starting[i].Callback(starting[i].State).ConfigureAwait(false);
        }
    }

    /// <summary>The whole response in one piece, with Content-Length.</summary>
    protected unsafe void SendBuffered(Exception? error)
    {
        if (_responseSent) return;
        _responseSent = true;
        _hasStarted = true;
        var handle = _handle;
        _handle = 0;

        if (_abortRequested)
        {
            Native.liteapi_complete(handle, null, 0, null, 0, Native.CompleteAbort);
            return;
        }
        if (error is not null)
        {
            StatusCode = 500;
            ReasonPhrase = null;
            _responseHeadersRef = _responseHeaders;
            _responseHeaders.Clear();
            _responseBody.Reset();
        }

        var isHead = ReferenceEquals(Method, "HEAD");
        var body = isHead ? default : _responseBody.WrittenSpan;
        bool close;
        try
        {
            close = ResponseHead.Write(_head, StatusCode, ReasonPhrase, _responseHeadersRef,
                isHead ? BodyFraming.Head : BodyFraming.Length, _responseBody.WrittenCount);
        }
        catch
        {
            ResponseHead.SendFallback500(handle);
            return;
        }

        fixed (byte* h = _head.WrittenSpan)
        fixed (byte* b = body)
        {
            Native.liteapi_complete(handle, h, (nuint)_head.WrittenCount, b, (nuint)body.Length,
                close ? Native.CompleteClose : 0);
        }
    }

    /// <summary>A flush from the app (PipeWriter, Stream, SendFile): sends now if the response streams.</summary>
    internal ValueTask<FlushResult> FlushResponseAsync(CancellationToken cancellationToken)
    {
        if (_streaming)
        {
            if (_clientGone || _abortRequested)
            {
                _responseBody.Reset();
                return new(new FlushResult(isCanceled: false, isCompleted: true));
            }
            return WritePendingAsync();
        }
        if (_responseSent)
        {
            _responseBody.Reset();
            return new(new FlushResult(isCanceled: false, isCompleted: true));
        }
        return WantsStreaming() ? BeginStreamingAsync() : default;
    }

    /// <summary>After a Stream write: streams once over the buffer size, or always once streaming.</summary>
    internal ValueTask StreamWriteDoneAsync(CancellationToken cancellationToken)
    {
        if (!_streaming && _responseBody.WrittenCount <= Options.ResponseBufferSize) return default;
        var flush = FlushResponseAsync(cancellationToken);
        return flush.IsCompletedSuccessfully ? default : new ValueTask(flush.AsTask());
    }

    private bool WantsStreaming()
    {
        if (_abortRequested || ReferenceEquals(Method, "HEAD") || StatusCode is < 200 or 204 or 304) return false;
        if (!Options.BufferResponses || _bufferingDisabled || _responseBody.WrittenCount > Options.ResponseBufferSize)
            return true;
        return _responseHeadersRef.TryGetValue("Content-Type", out var type)
            && type.Count > 0
            && type[0] is { } t
            && t.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private async ValueTask<FlushResult> BeginStreamingAsync()
    {
        if (!_hasStarted) await FireOnStartingAsync().ConfigureAwait(false);

        BodyFraming framing;
        var flags = 0u;
        if (_responseHeadersRef.ContentLength is long declared)
        {
            framing = BodyFraming.Raw;
            _declaredLength = declared;
        }
        else if (Protocol == "HTTP/1.1")
        {
            framing = BodyFraming.Chunked;
            flags |= Native.BeginChunked;
        }
        else
        {
            framing = BodyFraming.CloseDelimited;
            flags |= Native.CompleteClose;
        }
        if (ResponseHead.Write(_head, StatusCode, ReasonPhrase, _responseHeadersRef, framing, 0))
            flags |= Native.CompleteClose;

        _streaming = true;
        var begun = await HandleWriteResultAsync(Begin(flags)).ConfigureAwait(false);
        return begun.IsCompleted ? begun : await WritePendingAsync().ConfigureAwait(false);
    }

    private unsafe int Begin(uint flags)
    {
        _drain.Reset();
        fixed (byte* h = _head.WrittenSpan)
            return Native.liteapi_begin(_handle, h, (nuint)_head.WrittenCount, flags);
    }

    private ValueTask<FlushResult> WritePendingAsync()
    {
        var length = _responseBody.WrittenCount;
        if (length == 0) return default;
        if (_declaredLength >= 0 && _streamedBytes + length > _declaredLength)
        {
            _responseBody.Reset();
            throw new InvalidOperationException(
                $"Response Content-Length mismatch: too many bytes written ({_streamedBytes + length} of {_declaredLength}).");
        }
        var rc = Write();
        _streamedBytes += length;
        _responseBody.Reset();
        return HandleWriteResultAsync(rc);
    }

    private unsafe int Write()
    {
        _drain.Reset();
        var data = _responseBody.WrittenSpan;
        fixed (byte* p = data)
            return Native.liteapi_write(_handle, p, (nuint)data.Length);
    }

    private ValueTask<FlushResult> HandleWriteResultAsync(int rc)
    {
        switch (rc)
        {
            case Native.WriteWait:
                return WaitForDrainAsync();
            case Native.ErrClosed:
                MarkClientGone();
                return new(new FlushResult(isCanceled: false, isCompleted: true));
            default:
                return default;
        }
    }

    /// <summary>Times a streamed response waited for the listener to drain (for tests).</summary>
    internal static long DrainWaits;

    private async ValueTask<FlushResult> WaitForDrainAsync()
    {
        Interlocked.Increment(ref DrainWaits);
        await new ValueTask<bool>(this, _drain.Version).ConfigureAwait(false);
        return new FlushResult(isCanceled: false, isCompleted: _clientGone);
    }

    private async ValueTask EndStreamAsync(Exception? error)
    {
        var flags = 0u;
        if (error is not null || _abortRequested)
        {
            // The status line is gone already: an error can only cut the response off.
            flags = Native.CompleteAbort;
        }
        else if (!_clientGone)
        {
            try
            {
                await WritePendingAsync().ConfigureAwait(false);
                if (_declaredLength >= 0 && _streamedBytes != _declaredLength) flags = Native.CompleteAbort;
            }
            catch
            {
                flags = Native.CompleteAbort;
            }
        }
        End(flags);
    }

    private unsafe void End(uint flags)
    {
        var handle = _handle;
        _handle = 0;
        _responseSent = true;
        Native.liteapi_end(handle, flags);
    }

    internal void OnDrained() => _drain.SetResult(true);

    bool IValueTaskSource<bool>.GetResult(short token) => _drain.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _drain.GetStatus(token);
    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _drain.OnCompleted(continuation, state, token, flags);

    // ---- abort ------------------------------------------------------------

    /// <summary>From an I/O thread: the client of <paramref name="requestId"/> went away.</summary>
    internal void OnClientGone(ulong requestId)
        => ThreadPool.UnsafeQueueUserWorkItem(static s => s.Request.CancelAborted(s.Id, clientGone: true),
            (Request: this, Id: requestId), preferLocal: false);

    private void MarkClientGone() => CancelAborted(Volatile.Read(ref _requestId), clientGone: true);

    private void CancelAborted(ulong requestId, bool clientGone)
    {
        lock (_sync)
        {
            // A late callback for a request this object served before.
            if (requestId == 0 || Volatile.Read(ref _requestId) != requestId) return;
            if (clientGone) _clientGone = true;
            if (_aborted) return;
            _aborted = true;
            _abortCts?.Cancel();
        }
    }

    public CancellationToken RequestAborted
    {
        get
        {
            if (_requestAbortedOverride is { } overridden) return overridden;
            var cts = _abortCts;
            if (cts is not null) return cts.Token;
            lock (_sync)
            {
                if (_abortCts is null)
                {
                    _abortCts = new CancellationTokenSource();
                    if (_aborted) _abortCts.Cancel();
                }
                return _abortCts.Token;
            }
        }
        set => _requestAbortedOverride = value;
    }

    public void Abort()
    {
        _abortRequested = true;
        CancelAborted(Volatile.Read(ref _requestId), clientGone: false);
    }

    // ---- reuse ------------------------------------------------------------

    protected void Reset()
    {
        lock (_sync)
        {
            Volatile.Write(ref _requestId, 0);
            _aborted = false;
            if (_abortCts is not null && !_abortCts.TryReset())
            {
                _abortCts.Dispose();
                _abortCts = null;
            }
        }
        _requestAbortedOverride = null;
        _clientGone = false;
        _abortRequested = false;
        _handle = 0;

        _requestHeaders.Clear();
        _responseHeaders.Clear();
        _requestHeadersRef = _requestHeaders;
        _responseHeadersRef = _responseHeaders;
        _requestBody.Clear();
        _responseBody.Reset();
        _requestStreamRef = Stream.Null;
        _responseStreamRef = _responseStream;
        _replacedBodyReader = null;
        _rawTarget = null;
        _traceId = null;
        _connectionIdText = null;
        _remoteIp = null;
        _localIp = null;
        _remoteIpResolved = false;
        _localIpResolved = false;
        PathBase = "";
        Scheme = "http";
        StatusCode = 200;
        ReasonPhrase = null;

        _hasStarted = false;
        _streaming = false;
        _responseSent = false;
        _bufferingDisabled = false;
        _declaredLength = -1;
        _streamedBytes = 0;
        _onStarting?.Clear();
        _onCompleted?.Clear();

        Array.Clear(_extraKeys, 0, _extraCount);
        Array.Clear(_extraValues, 0, _extraCount);
        _extraCount = 0;
        _revision++;
    }

    /// <summary>Answers 500 when there is no context to run (the host failed to create one).</summary>
    protected void FailWithoutContext()
    {
        ResponseHead.SendFallback500(_handle);
        _handle = 0;
    }

    // ---- IFeatureCollection -----------------------------------------------

    public bool IsReadOnly => false;
    public int Revision => _revision;

    public object? this[Type key]
    {
        get
        {
            for (var i = 0; i < _extraCount; i++)
                if (ReferenceEquals(_extraKeys[i], key)) return _extraValues[i];
            return IsOwnFeature(key) ? this : null;
        }
        set
        {
            _revision++;
            for (var i = 0; i < _extraCount; i++)
            {
                if (ReferenceEquals(_extraKeys[i], key))
                {
                    _extraValues[i] = value;
                    return;
                }
            }
            if (_extraCount == _extraKeys.Length)
            {
                Array.Resize(ref _extraKeys, _extraCount * 2);
                Array.Resize(ref _extraValues, _extraCount * 2);
            }
            _extraKeys[_extraCount] = key;
            _extraValues[_extraCount] = value;
            _extraCount++;
        }
    }

    private static readonly Type[] s_ownFeatures =
    [
        typeof(IHttpRequestFeature), typeof(IHttpResponseFeature), typeof(IHttpResponseBodyFeature),
        typeof(IHttpRequestBodyDetectionFeature), typeof(IRequestBodyPipeFeature), typeof(IHttpRequestLifetimeFeature),
        typeof(IHttpRequestIdentifierFeature), typeof(IHttpConnectionFeature), typeof(IHttpMaxRequestBodySizeFeature),
    ];

    private static bool IsOwnFeature(Type key)
    {
        foreach (var t in s_ownFeatures)
            if (ReferenceEquals(t, key)) return true;
        return false;
    }

    public TFeature? Get<TFeature>() => (TFeature?)this[typeof(TFeature)];

    public void Set<TFeature>(TFeature? instance) => this[typeof(TFeature)] = instance;

    public IEnumerator<KeyValuePair<Type, object>> GetEnumerator()
    {
        for (var i = 0; i < _extraCount; i++)
            if (_extraValues[i] is { } v) yield return new(_extraKeys[i]!, v);
        foreach (var t in s_ownFeatures)
            if (ReferenceEquals(this[t], this)) yield return new(t, this);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ---- IHttpRequestFeature ----------------------------------------------

    public string Protocol { get; set; } = "HTTP/1.1";
    public string Scheme { get; set; } = "http";
    public string Method { get; set; } = "GET";
    public string PathBase { get; set; } = "";
    public string Path { get; set; } = "/";
    public string QueryString { get; set; } = "";
    public string RawTarget { get => _rawTarget ??= Path + QueryString; set => _rawTarget = value; }
    IHeaderDictionary IHttpRequestFeature.Headers { get => _requestHeadersRef; set => _requestHeadersRef = value; }
    Stream IHttpRequestFeature.Body { get => _requestStreamRef; set => _requestStreamRef = value; }

    // ---- IHttpRequestBodyDetectionFeature / IRequestBodyPipeFeature -------

    public bool CanHaveBody => _requestBody.Length > 0;

    public PipeReader Reader =>
        ReferenceEquals(_requestStreamRef, _requestBody.Stream) || ReferenceEquals(_requestStreamRef, Stream.Null)
            ? _requestBody.Reader
            : _replacedBodyReader ??= PipeReader.Create(_requestStreamRef);

    // ---- IHttpMaxRequestBodySizeFeature -----------------------------------

    bool IHttpMaxRequestBodySizeFeature.IsReadOnly => true;

    long? IHttpMaxRequestBodySizeFeature.MaxRequestBodySize
    {
        get => Options.MaxRequestBodySize;
        set => throw new InvalidOperationException(
            "The body was read before the app ran; the limit is LiteRustServerOptions.MaxRequestBodySize.");
    }

    // ---- IHttpRequestIdentifierFeature / IHttpConnectionFeature -----------

    public string TraceIdentifier
    {
        get => _traceId ??= Interlocked.Increment(ref s_traceIds).ToString("X16");
        set => _traceId = value;
    }

    public string ConnectionId
    {
        get => _connectionIdText ??= _connectionId.ToString("X");
        set => _connectionIdText = value;
    }

    public IPAddress? RemoteIpAddress
    {
        get
        {
            if (!_remoteIpResolved)
            {
                _remoteIp = ParseAddress(_remoteIpText, _remoteIpLength);
                _remoteIpResolved = true;
            }
            return _remoteIp;
        }
        set
        {
            _remoteIp = value;
            _remoteIpResolved = true;
        }
    }

    public IPAddress? LocalIpAddress
    {
        get
        {
            if (!_localIpResolved)
            {
                _localIp = ParseAddress(_localIpText, _localIpLength);
                _localIpResolved = true;
            }
            return _localIp;
        }
        set
        {
            _localIp = value;
            _localIpResolved = true;
        }
    }

    public int RemotePort { get; set; }
    public int LocalPort { get; set; }

    // ---- IHttpResponseFeature ---------------------------------------------

    public int StatusCode { get; set; } = 200;
    public string? ReasonPhrase { get; set; }
    IHeaderDictionary IHttpResponseFeature.Headers { get => _responseHeadersRef; set => _responseHeadersRef = value; }
#pragma warning disable CS0618 // IHttpResponseFeature.Body is obsolete but still part of the contract.
    Stream IHttpResponseFeature.Body { get => _responseStreamRef; set => _responseStreamRef = value; }
#pragma warning restore CS0618
    public bool HasStarted => _hasStarted;

    public void OnStarting(Func<object, Task> callback, object state) => (_onStarting ??= []).Add((callback, state));
    public void OnCompleted(Func<object, Task> callback, object state) => (_onCompleted ??= []).Add((callback, state));

    // ---- IHttpResponseBodyFeature -----------------------------------------

    Stream IHttpResponseBodyFeature.Stream => _responseStreamRef;
    public PipeWriter Writer => _responseBody;
    public void DisableBuffering() => _bufferingDisabled = true;

    /// <summary>Headers are final from here (OnStarting runs); they still go out with the body unless the response streams.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default) => FireOnStartingAsync();

    public Task CompleteAsync() => _responseSent ? Task.CompletedTask : CompleteResponseAsync(null).AsTask();

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: true);
        if (offset > 0) file.Seek(offset, SeekOrigin.Begin);
        var remaining = count ?? file.Length - offset;
        while (remaining > 0)
        {
            var memory = _responseBody.GetMemory((int)Math.Min(remaining, 64 * 1024));
            var read = await file.ReadAsync(memory[..(int)Math.Min(remaining, memory.Length)], cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            _responseBody.Advance(read);
            remaining -= read;
            if (_responseBody.WrittenCount >= Options.ResponseBufferSize
                && (await FlushResponseAsync(cancellationToken).ConfigureAwait(false)).IsCompleted)
                break;
        }
    }
}

/// <summary>A <see cref="RustRequest"/> that runs the host's pipeline; the host keeps its HttpContext in <see cref="HostContext"/> across uses.</summary>
internal sealed class RustRequest<TContext>(Dispatcher<TContext> owner, IHttpApplication<TContext> app, LiteRustServerOptions options)
    : RustRequest(options), IThreadPoolWorkItem, IHostContextContainer<TContext>
    where TContext : notnull
{
    public TContext? HostContext { get; set; }

    public void Execute()
    {
        TContext context;
        try
        {
            context = app.CreateContext(this);
        }
        catch
        {
            FailWithoutContext();
            Reset();
            owner.Return(this);
            return;
        }

        Task task;
        try
        {
            task = app.ProcessRequestAsync(context);
        }
        catch (Exception ex)
        {
            Finish(context, ex);
            return;
        }

        if (task.IsCompletedSuccessfully)
            Finish(context, null);
        else
            _ = FinishWhenDoneAsync(task, context);
    }

    private async Task FinishWhenDoneAsync(Task task, TContext context)
    {
        Exception? error = null;
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        Finish(context, error);
    }

    private void Finish(TContext context, Exception? error)
    {
        if (CanFinishSynchronously)
        {
            SendBuffered(error);
            DisposeContext(context, error);
        }
        else
        {
            _ = FinishSlowAsync(context, error);
        }
    }

    private async Task FinishSlowAsync(TContext context, Exception? error)
    {
        error = await CompleteResponseAsync(error).ConfigureAwait(false);
        await FireOnCompletedAsync().ConfigureAwait(false);
        DisposeContext(context, error);
    }

    private void DisposeContext(TContext context, Exception? error)
    {
        try { app.DisposeContext(context, error); }
        catch { }
        Reset();
        owner.Return(this);
    }
}
