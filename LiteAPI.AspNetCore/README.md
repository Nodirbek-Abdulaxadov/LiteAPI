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
`RunHandlersInline`, `BufferResponses`, `ResponseBufferSize`).

- Responses are buffered and sent with a `Content-Length`; a response streams (chunked, with
  backpressure) when the app calls `DisableBuffering()`, sends `text/event-stream`, or writes more
  than `ResponseBufferSize` (64 KiB). `BufferResponses = false` sends every flush, as Kestrel.
- `HttpContext.Connection` (remote/local IP and port), `RequestAborted` (client disconnects) and
  `HttpContext.Abort()` work as with Kestrel.
- Plain HTTP/1.1 only: no TLS, HTTP/2/3 or WebSockets — put a TLS-terminating proxy in front.
- One listener per process; LiteAPI.Core's `RunWithRust` uses the same native library.
- Faster than Kestrel on Linux; on Windows it measured about 3× slower than Kestrel (2026-12-11) —
  keep Kestrel there for now.
