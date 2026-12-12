# LiteAPI.AspNetCore

Runs an ASP.NET Core app on LiteAPI's Rust (tokio) HTTP/1.1 listener instead of Kestrel.
Endpoints, controllers, middleware and services stay as they are.

```bash
dotnet add package LiteAPI.AspNetCore
```

```csharp
using LiteAPI.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseLiteRust();          // the only change

var app = builder.Build();
app.MapGet("/", () => "Hello");
app.Run("http://0.0.0.0:8080");
```

Options: `builder.WebHost.UseLiteRust(o => { o.WorkerThreads = 8; o.MaxRequestBodySize = 10_000_000; })`
(`MaxConcurrentRequests`, `MaxRequestHeadersTotalSize`, `RequestTimeout`, `KeepAliveTimeout`,
`RunHandlersInline`, `BufferResponses`, `ResponseBufferSize`, `MaxBufferedRequestBodySize`).

- Binds every address of the host (`app.Urls`, `ASPNETCORE_URLS`); port 0 picks a free port and the
  bound one is reported back. Several servers can run in one process.
- Responses are buffered and sent with a `Content-Length`; a response streams (chunked, with
  backpressure) when the app calls `DisableBuffering()`, sends `text/event-stream`, or writes more
  than `ResponseBufferSize` (64 KiB). `BufferResponses = false` sends every flush, as Kestrel.
- Request bodies up to `MaxBufferedRequestBodySize` (256 KiB) arrive in full; larger and chunked
  ones stream to the app as it reads them, with backpressure.
- WebSockets (`app.UseWebSockets()`, SignalR) work through `IHttpUpgradeFeature`.
- `https://` addresses with `ServerCertificate` (TLS 1.2/1.3, rustls); HTTP/2 over TLS (ALPN) and
  in cleartext with prior knowledge (h2c), with response trailers — `EnableHttp2 = false` turns it off.
- `HttpContext.Connection` (remote/local IP and port), `RequestAborted` (client disconnects) and
  `HttpContext.Abort()` work as with Kestrel.
- Not there: HTTP/3, WebSockets over HTTP/2, client certificates, several certificates (SNI).
- Measured against Kestrel with the same app: Linux ~15% (Minimal API) to ~21% (controllers) more
  RPS; Windows about on par (−4% to −6%; +18% with `RunHandlersInline` against Kestrel's inline mode).
- The native listener comes from the `LiteAPI.Native` package (shared with LiteAPI.Core), which also
  sets the thread-pool spin limit to 20 in the app's runtimeconfig, except on Windows
  (`<LiteApiThreadPoolSpinLimit>false</LiteApiThreadPoolSpinLimit>` keeps the runtime's default).
