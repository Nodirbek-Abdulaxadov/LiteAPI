# Changelog

## [Unreleased]

### Performance — direct writes

- A keep-alive HTTP/1.1 response is written to the socket by the thread that completes it (`liteapi_complete`), and the connection does not wait for it: it sleeps until the client's next request, which comes only after the response anyway. Before, every response woke the connection's I/O thread a second time to write it — a cross-thread wake per request (on Windows a completion-port post). Pipelined requests, TLS, HTTP/2, streamed bodies and streamed responses keep the old path. On by default except on Windows: a 4-vCPU Windows Server runner (2 CPUs for the server) measured it 13–20% slower for Minimal API on the listener and 3% for LiteAPI.Core, where Linux on 2 CPUs measured it 48% faster — mio's readiness emulation there costs more than the wake it saves. `LITEAPI_RUST_DIRECT_WRITE=1` / `0` turns it on / off on any OS.
- LiteAPI.AspNetCore copies a request out of the native view on the thread pool, as the request starts, instead of on the I/O thread (still on the I/O thread when its body streams: that view lasts only through `on_request`).
- `SendFileAsync` (static files) reads the file on the request's own thread, except on Windows: elsewhere an async file read only blocks another pool thread, two hops for nothing (+5–11% RPS on top of direct writes). `MapStaticAssets` serving a brotli `app.css` at 64 connections: 2.5.0 was 7–8% behind Kestrel (414–425k vs 452–456k RPS), now 670k.
- Measured with the server on its own cores (Linux, 8 P-cores for the server, 12 E-cores for bombardier, `/json`): Minimal API on the listener at 256 connections 846k → 1.10–1.13M RPS against Kestrel's 1.08–1.15M, 6.1 µs CPU per request (8.2 before; Kestrel 6.0), p99 0.68–0.77 ms (Kestrel 0.88–1.24); controllers 7.2 µs CPU per request against Kestrel's 7.5–7.8 (7.9 before); at 8 connections 443k vs 395k before and Kestrel's 342k. LiteAPI.Core on the listener: 853k → 1.12M at 256 connections, 369k → 434k at 8. (Earlier numbers here were measured with server and client sharing all 20 cores, which hid how much CPU the listener spent per request.)

### Added — TLS and HTTP/2 in the Rust listener

- **TLS** (rustls, TLS 1.2/1.3): `https://` addresses next to `http://` ones; the certificate comes from .NET (`LiteRustServerOptions.ServerCertificate` / `LiteServerOptions.ServerCertificate`, plus an optional chain; the key must be exportable — `X509Certificate2.CreateFromPemFile` works). `Request.IsHttps` / `Scheme` are set.
- **HTTP/2** (the `h2` crate): over TLS when ALPN picks `h2`, and in cleartext with prior knowledge (h2c, as gRPC clients use it). Streams multiplex on one connection, responses stream under HTTP/2 flow control, request bodies stream with the same credit as HTTP/1.1, a client's RST_STREAM cancels `RequestAborted`, and response **trailers** go out (`IHttpResponseTrailersFeature`; also in chunked HTTP/1.1 bodies at the ABI level). `application/grpc` responses stream. `EnableHttp2 = false` turns it off. LiteAPI.Core serves HTTP/2 requests through the same pipeline.
- Measured (Linux, Minimal API `/json`, 256 connections, one machine): TLS + HTTP/1.1 941–964k RPS vs Kestrel's 563–634k (+50–67%), p99 0.87 vs 1.57 ms; TLS + HTTP/2 186–192k vs 168–171k (+11%; both bound by bombardier's Go HTTP/2 client, which also got 5–6k errors from Kestrel and none here); plain HTTP/1.1 1.03–1.07M vs 763–783k.
- The native library grows from 0.55 to 2 MB (rustls, ring, h2).

### Added — LiteAPI.Core

- Request bodies over `LiteServerOptions.MaxBufferedRequestBodyBytes` (256 KiB) and chunked ones stream into `LiteRequest.BodyStream` with backpressure instead of being buffered whole (the request's headers and query are read out of the native view up front then).

### Added — `LiteAPI.Native` package

- The Rust listener's binaries (win/linux/osx × x64/arm64) and its interop now live in one package that LiteAPI.Core and LiteAPI.AspNetCore both depend on. One copy of the native library per app (referencing both packages no longer puts two `liteapi_rust` files in the publish output), one C# definition of the ABI structs instead of two.
- Its build targets write a thread-pool spin limit of 20 into the app's runtimeconfig (`<LiteApiThreadPoolSpinLimit>false</LiteApiThreadPoolSpinLimit>` keeps the runtime's 70), except for Windows targets (a `win-*` RuntimeIdentifier, or a build on Windows without one): there it cost 21% RPS at 8 connections and 4% at 256. The listener hands the pool one small work item per request from its own threads, and with the default limit idle workers spun and yielded the CPU between them — 1.4 involuntary context switches per request against Kestrel's 0.2. Minimal API on the listener at 256 connections: +12–15% RPS and p99 1.0 → 0.85 ms; at 64 connections +7–18%; at 8 unchanged. Kestrel itself did not gain from it at saturation.

### Changed — native ABI v5

- **Server handles:** `liteapi_start(cfg, &server)` / `liteapi_stop(server, ..)`; any number of listeners per process. `on_request(context, handle, view)` gets the config's context back.
- **Several addresses and free ports:** `cfg.addr` takes a comma-separated list; port 0 picks a free port; `liteapi_server_addresses` reports what was bound.
- **Streamed request bodies:** with `on_data` set, bodies over `body_stream_threshold` (256 KiB) and chunked ones are not buffered: the request goes out at once and the body follows through `on_data`, flow-controlled by `liteapi_consume` credit (256 KiB window).
- **Upgrades (WebSockets):** `REQ_FLAG_UPGRADE` requests can be answered with `liteapi_begin(.., BEGIN_FLAG_UPGRADE)`; the connection then carries raw bytes both ways.
- LiteAPI.Core: one listener per `LiteWebApplication` instead of one per process; `LITEAPI_RUST_ADDR` may list several addresses. It does not take streamed bodies (they stay buffered).

### Changed — LiteAPI.AspNetCore

- Binds every address of the host (before: the first one only, silently), supports port 0 (the bound port is reported to `IServerAddressesFeature`), and several servers can run in one process.
- **WebSockets** through `IHttpUpgradeFeature` (`app.UseWebSockets()`, SignalR).
- Request bodies over `MaxBufferedRequestBodySize` (256 KiB, new option) and chunked ones stream to the app with backpressure instead of being held in memory twice; a body the app never reads closes the connection after the response.
- Request header values, path and query reuse the previous request's strings when the bytes match.
- Benchmark (Linux, same app, 3 rounds; `benchmarks/results/2026-12-12-linux-abi5.md`): Minimal API 923,322 vs Kestrel 739,035 RPS (+25%, was +13–15%), controllers 765,132 vs 634,342 (+21%), p99 0.91 vs 1.20 ms and 1.05 vs 1.42 ms; LiteAPI on the listener 981,963.

## [2.5.0] — 2026-12-12

### Added — `LiteAPI.AspNetCore` package

- **Any ASP.NET Core app on the Rust listener:** `builder.WebHost.UseLiteRust()` replaces Kestrel with an `IServer` on `liteapi_rust`; endpoints, controllers, middleware and DI are unchanged. Measured on the repo benchmark (same app, same machine, 6 endpoints): Minimal API ~15% and controllers ~21% more requests per second than on Kestrel, p99 10–20% lower (`benchmarks/results/2026-12-11-linux-aspnetcore.md`).
- The request object is the whole feature collection (request, response, body, connection, lifetime, identifier, body-size features) and is pooled with the host's `HttpContext`, as Kestrel's is.
- Responses are buffered and sent once with `Content-Length`; a response streams (chunked, or with the app's own `Content-Length`) when the app calls `DisableBuffering()`, sends `text/event-stream` or writes past `ResponseBufferSize`. `BufferResponses = false` sends every flush, as Kestrel does.
- `HttpContext.Connection` (remote/local address and port, connection id), `RequestAborted` (cancelled when the client disconnects or a streamed write fails) and `HttpContext.Abort()` (drops the connection).
- Options: `WorkerThreads`, `MaxConcurrentRequests`, `MaxRequestBodySize` (30 MB, as Kestrel), `MaxRequestHeadersTotalSize`, `RequestTimeout`, `KeepAliveTimeout`, `RunHandlersInline`, `BufferResponses`, `ResponseBufferSize`.
- Plain HTTP/1.1 only (no TLS, HTTP/2/3, WebSockets).
- **Windows** (same machine, Windows 11, sharded runtime): about on par with Kestrel — Minimal API 752,025 vs 797,747 RPS (−6%), controllers 703,977 vs 735,192 (−4%); with handlers inline on both servers 875,811 vs 742,508 (+18%) (`benchmarks/results/2026-12-11-windows-sharded.md`).

### Changed — runtime layout of the Rust listener

- `LITEAPI_RUST_RUNTIME=shared|sharded`. `shared` is the one multi-thread tokio runtime as before; `sharded` runs one single-thread runtime (with its own I/O driver) per I/O thread, the listener on the first, connections dealt round-robin.
- Default: `sharded` on Windows, `shared` elsewhere. On Windows one shared driver capped every app at ~250k RPS (mio emulates readiness through AFD polls behind one completion port), ~3× below Kestrel; sharded lifted it to 750–785k (Minimal API 752,025 vs 258,279; LiteAPI 784,380 vs 251,765), with cores/2 I/O threads the best of 5 / 10 / 20 (`benchmarks/results/2026-12-11-windows-*.md`). On Linux `sharded` made ~35% more requests per second at saturation (Minimal API on the listener 1,032,035 vs 751,115 RPS; Kestrel 691,470) with a lower p50 (0.13 vs 0.29 ms) but a higher p99 (1.87 vs 1.22 ms), so it stays opt-in there (`benchmarks/results/2026-12-11-linux-runtime-*.md`).

### Changed — native ABI v4

- Streamed responses: `liteapi_begin` / `liteapi_write` / `liteapi_end`, with flow control (`WRITE_WAIT` past 256 KiB unsent, then `on_drain`) and chunk framing in Rust.
- `on_request` returns a context; with one, the connection watches the client while the request is out and reports a disconnect through `on_abort(ctx, request_id)`. `liteapi_complete` / `liteapi_end` take `COMPLETE_FLAG_ABORT` to drop the connection.
- `RequestView` carries the remote port, local address and port, a connection id and a request id.
- LiteAPI.Core moves to ABI v4 with no change in behaviour (it takes no callbacks).

## [2.4.0] — 2026-12-09

Throughput and tail latency of the Rust listener, measured against ASP.NET Core Minimal API with `http-framework-benchmark` (see *Performance* below).

### Changed — Rust listener rewritten (native ABI v3)

- **Async I/O instead of a thread per connection.** The listener is a tokio multi-thread runtime (I/O threads: half the logical cores, `LITEAPI_RUST_WORKER_THREADS` to change) with `httparse` parsing. Before, every connection had its own OS thread that blocked in `.GetAwaiter().GetResult()` for the whole handler.
- **Completion ABI.** `on_request(handle, view)` hands .NET a view into the connection's buffers (method, target, header array, body — no strings built in Rust, no header text re-parsed in C#); .NET answers with `liteapi_complete(handle, head, body, flags)` whenever the handler is done, from any thread. An `await`ing handler holds no thread on either side.
- **Handlers run on the .NET thread pool** by default. `LiteServerOptions.RunHandlersInline = true` runs them on the I/O thread instead (faster for short handlers; a blocking handler then delays that thread's other connections).
- **One copy per response.** The head is written into a pooled buffer, the body is passed in place (or serialized into a pooled buffer, below), and Rust copies both once into the connection's output buffer. Before: `ArrayBufferWriter` → `ToArray` → `AllocHGlobal` → Rust `to_vec` — four copies of every body.
- **Pipelining:** responses to pipelined requests are batched into one write.
- **HTTP/1.1 correctness:** chunked request bodies (with trailers), `Expect: 100-continue`, `Transfer-Encoding` + `Content-Length` conflicts (chunked wins, connection closes), duplicate `Content-Length` (400), `Connection: keep-alive` for HTTP/1.0, `Connection: close` when the server or the application closes. Malformed requests get 400, oversized headers 431, oversized bodies 413.
- **Graceful stop:** `RunWithRustAsync(options, token)`; `StopAsync()` and Ctrl+C now stop the Rust listener too: it stops accepting, lets in-flight requests finish (up to 10 s), closes idle keep-alive connections and frees the port. It can be started again in the same process.
- **Settings are passed in a struct, not environment variables.** `Environment.SetEnvironmentVariable` does not reach the native environment on Linux/macOS, so `MaxConcurrentRequests` and `MaxRequestBodyBytes` were silently ignored there while Windows enforced them — and on Windows the concurrency limit counted *connections* held for their whole keep-alive life: with the default of 256, the 257th connection stopped the accept loop, the backlog filled and Windows refused further connections (the 1.16 M refused dials in the Windows benchmark). The limit now counts requests in the handler, and a request over it waits instead of blocking accepts.
- The native library reports its ABI version; LiteAPI refuses to start against a mismatched `liteapi_rust` with a message saying so.

### Changed — defaults

- `LiteServerOptions.MaxConcurrentRequests` defaults to `0` = no limit (was 256), as in Kestrel. With 256, an async workload capped out at 256 requests in flight (≈24k rps for a 10 ms await). Set it to enforce a limit; it applies to both hosts.
- The package sets `ServerGarbageCollection=true` for executables that reference it (`build/` and `buildTransitive/` targets), as `Microsoft.NET.Sdk.Web` does for ASP.NET Core apps. A console app otherwise gets the workstation GC. An explicit value in the project wins.

### Performance — request pipeline (both hosts)

- `Response.OkJson` / `Json` / `Created` / `Accepted` keep the value and serialize it when the response is written, straight into a pooled buffer (`Utf8JsonWriter` reused per thread). Reading `Response.Body` still works — it serializes on first access, so middleware such as compression and caching is unaffected. Note the timing: the value is serialized after the handler returns (as ASP.NET Core results do).
- No middleware and a handler that completes synchronously → the whole pipeline completes without allocating a `Task` (`ValueTask` internally). The middleware chain is folded into one delegate once, not rebuilt per request.
- DataAnnotations validation eligibility (`[SkipValidation]`, any complex argument) is resolved at route registration; before, every request paid a reflection `GetCustomAttribute` call even for parameterless handlers.
- Parameterless handlers get `Array.Empty` arguments; request bodies already in memory are bound in place, and JSON bodies are deserialized from UTF-8 bytes without an intermediate string.
- `LiteRequest.Headers`, `Query`, `ContentType` and `RemoteIp` are built on first access. `LiteHttpContext.TraceId` and `ResponseHeaders` likewise; `X-Request-Id` is still on every response (written by the host when no middleware set it), and generated ids are a per-process random prefix plus a counter (32 hex digits, like before) instead of a `Guid` per request.
- Rust host: the `Date` header is now sent (pre-encoded once a second), status lines and common content types are pre-encoded, method strings are interned.

### Added — source-generated route invokers

The package now carries a source generator (`analyzers/dotnet/roslyn4.11/cs`). For every `app.Get/Post/Put/Delete/Patch/Options/Head(path, handler)` — on `LiteWebApplication`, `Router` or a route group — whose handler is a lambda or a method group, it emits a binder + invoker with the parameters' real types and registers the route with it through a C# interceptor:

- route/query values parsed straight into `int`, `Guid`, `DateTime`, … (no `object[]`, no boxing), JSON bodies deserialized into the parameter type, the handler called through its own delegate type;
- no `Expression.Compile` for those routes (the reflection invoker is now compiled lazily, on first use) — faster start-up and friendlier to NativeAOT/trimming;
- the generated code mirrors the reflection binder parameter kind by parameter kind and uses the same runtime helpers (`LiteAPI.Generated.GeneratedBinding`), so responses are identical — `GeneratedBindingTests` checks 40 requests through both paths.

Not generated (the reflection path keeps them): `[FromForm]`/multipart, `HttpListenerRequest` parameters, query-bound classes, lambdas with default values / `params` / `ref` parameters, types the generated file cannot name (private nested types…), handlers passed as a `Delegate` variable. Needs Roslyn 4.11+ (.NET SDK 8.0.400 / 9 or later); older compilers skip the generator. The package's targets enable the interceptor namespace; set `<LiteApiGeneratedRoutes>false</LiteApiGeneratedRoutes>` to turn it off.

Measured effect: none on throughput for these benchmark handlers (no or one parameter) — the gain is in start-up, AOT and parameter-heavy handlers.

### Performance — measured

`http-framework-benchmark` endpoints and connection counts, bombardier, 15 s per endpoint after warm-up, loopback, Linux (Intel Core Ultra 7 265KF, 20 cores), .NET 10. Successful responses per second, mean of two runs each for Minimal API and 2.4.0.

| Endpoint (connections) | Minimal API | LiteAPI 2.3.0 (Rust) | LiteAPI 2.4.0 (Rust) | 2.4.0 ÷ Minimal | p99 ms: Minimal → 2.4.0 |
|---|---:|---:|---:|---:|---:|
| `/ping` (500) | 853,049 | 1,010,050 | **1,064,078** | 1.25× | 1.81 → 1.70 |
| `/json-small` (500) | 798,299 | 993,721 | **1,065,159** | 1.33× | 1.91 → 1.69 |
| `/json-large` (200) | 98,399 | 42,941 | **109,919** | 1.12× | 6.60 → 5.86 |
| `/cpu` (32) | 87 | 92 | 86 | 0.98× | 565 → 503 |
| `/async-delay` (1000) | 92,765 | 85,597 | **94,881** | 1.02× | 12.95 → 11.76 |
| `/db` (64) | 206,411 | 200,190 | **223,128** | 1.08× | 0.89 → 0.80 |
| `/queries?queries=20` (64) | 23,610 | 19,443 | **25,096** | 1.06× | 4.77 → 4.46 |
| `/updates?queries=20` (64) | 5,272 | 4,898 | 5,167 | 0.98× | 16.16 → 18.13 |

With `RunHandlersInline = true`: `/ping` 1,304,157 (1.53×), `/json-small` 1,291,267 (1.62×), `/db` 227,179 — but `/cpu` drops to 78 (0.89×), because CPU-bound handlers then occupy the I/O threads. Single runs vary by up to ±10 %; `/cpu` and `/updates` are within that. A 512 MB gen0 budget (far fewer GCs) did not speed up `/ping` or `/json-small`, so the framework's remaining per-request allocations (~250 bytes: request, context, path) are not what limits them — request-context pooling was therefore not added. Windows was not measured.

### Tests

- `RustListenerTests`: keep-alive, pipelining, JSON and chunked bodies, `100-continue`, 413/400/404/500, `Connection: close`, HTTP/1.0, headers/query/route binding, concurrency, inline mode, stop/drain/restart — over a real socket with raw HTTP bytes. Skipped when the native library is not built.
- `ResponseWritingTests`: deferred JSON bodies, the response head writer, request ids.
- `GeneratedBindingTests`: generated and reflected routes answer 40 requests identically; uncovered signatures stay on reflection; typed parsing.
- Test count: **49 → 112**.

## [2.3.0] — 2026-05-18

### Added — HTTP/1.1 keep-alive in the Rust listener

The native listener now reuses a single TCP connection across requests instead of closing after each response. A connection is kept open between requests as long as:

- The request did not send `Connection: close`,
- The HTTP version is `HTTP/1.1` (or `HTTP/1.0 Connection: keep-alive`),
- The next request arrives before the idle timeout expires.

New env var:

- `LITEAPI_RUST_IDLE_TIMEOUT_SECS` (default `15`) — how long the server waits between requests on an idle keep-alive connection before reaping it. The existing `LITEAPI_RUST_READ_TIMEOUT_SECS` (default `30`) now applies only to the first request on a freshly accepted connection.

Other listener-level tweaks:

- Accepted sockets are set to `TCP_NODELAY` to keep small responses off Nagle's algorithm — this was the main source of pathological latency on the request-per-RTT keep-alive pattern.
- The serve loop reads through `BufReader<TcpStream>` and writes through a cloned `TcpStream` handle, so request parsing keeps its read-buffer state across requests on the same connection.
- Idle expiry (`WouldBlock` / `TimedOut` / `UnexpectedEof`) is treated as a normal end-of-connection event instead of being logged as a failure.

### Changed — Bridge no longer forces `Connection: close`

`RustBridge.WriteResponse` previously wrote `Connection: close` on every framework response, which defeated keep-alive even after the listener supported it. The bridge now leaves `Connection` unset (HTTP/1.1 default is keep-alive) and lets the Rust listener decide whether to close based on the request. `Content-Length` is still framework-owned.

### Fixed — Native asset paths for ProjectReference consumers

`LiteAPI.csproj` now sets `<Link>` on the `runtimes/<rid>/native/` content items to a *flat* filename (`liteapi_rust.dll`, `libliteapi_rust.so`, `libliteapi_rust.dylib`) so that ProjectReference consumers like `LiteAPI.Example` get the native dropped flat next to their executable — the first directory the .NET P/Invoke resolver searches. NuGet consumers continue to pick the native up from `runtimes/<rid>/native/` via the package's generated `deps.json`.

### Performance

Comparative bench (50,000 req x 64 concurrent, loopback, Release, Windows):

| Scenario          | LiteAPI managed         | LiteAPI Rust            | Minimal API             |
| ----------------- | ----------------------- | ----------------------- | ----------------------- |
| `GET /healthz`    | 33,715 rps, p99 14.64 ms | **60,241 rps, p99 3.77 ms** | 43,706 rps, p99 3.87 ms |
| `GET /todos`      | 46,816 rps, p99 14.05 ms | **73,855 rps, p99 3.32 ms** | 45,086 rps, p99 4.70 ms |
| `GET /todos/1`    | 50,968 rps, p99 15.79 ms | **114,679 rps, p99 2.20 ms** | 23,697 rps, p99 5.74 ms |
| `POST /echo`      | 29,568 rps, p99 14.78 ms | **56,948 rps, p99 5.18 ms** | 24,814 rps, p99 5.15 ms |

The Rust listener now leads on both throughput and tail latency across the four canonical scenarios, with sub-millisecond p50 on every endpoint.

## [2.1.0] — Unreleased

Adds the major roadmap features in a single release: streaming responses, a real multipart parser with file uploads, opt-in response caching, and DataAnnotations validation. All built on the 2.0 architecture; no breaking changes to the buffered request/response surface.

### Added — Streaming responses

`Response` now exposes a `StreamWriter` slot alongside the existing `Body`. When set, the host (`HttpListener` managed mode) flushes incremental writes through to the underlying network stream with `SendChunked = true`. New helpers:

- `Response.Stream(Func<Stream, CancellationToken, Task> writer, string contentType)` — bring-your-own writer.
- `Response.File(string path)` — streams a disk file with extension-inferred content type; returns 404 if missing.
- `Response.Sse(IAsyncEnumerable<string> events)` — Server-Sent Events helper, one `data:` frame per yielded string.

The Rust hosting path materialises streamed bodies into a single buffer before crossing the FFI (true chunked transfer over the Rust listener is a follow-up).

### Added — Real multipart parser

`LiteAPI.Http.MultipartReader` is a new RFC 7578-aligned parser:
- Byte-level boundary scanning; binary data (zero bytes, embedded CRLFs) passes through intact.
- Returns `IReadOnlyList<MultipartPart>` with name, filename, per-part content type, headers, and the raw body bytes.
- Tolerates quoted boundaries and trailing parameters on the `Content-Type` header.

`RequestBinder.BindMultipart` now backs onto the new reader. Properties typed as `MultipartPart`, `byte[]`, `List<MultipartPart>`, or `IReadOnlyList<MultipartPart>` receive the uploaded files; everything else still binds from text fields with full type conversion.

The previous text-only, line-oriented `ParseMultipartFormData` stays as a back-compat wrapper that drops file parts.

### Added — Response caching middleware

`app.UseResponseCaching(o => …)`:
- Caches successful (`200`) `GET` / `HEAD` responses by `method | path | query | vary-by headers`.
- Configurable `TtlSeconds`, `IncludeQueryString`, `VaryByHeaders`, `MaxCachedBodyBytes`.
- Honours `Cache-Control: no-store` on the request.
- Adds `X-Cache: HIT|MISS` on the response.
- Pluggable backing store via `IResponseCacheStore`; default `InMemoryResponseCacheStore` does lazy TTL eviction with no background timer.
- Streaming responses are never cached.

### Added — DataAnnotations validation

`builder.AddValidation(o => …)` plus the new `[SkipValidation]` attribute. After model binding completes, the router runs `Validator.TryValidateObject(…)` on every bound complex argument and, on failure, returns a `400` response with either RFC 7807 `application/problem+json` or a flat `{ errors: [...] }` shape (selectable via `ResponseShape`). Users can fully override the body with `ValidationOptions.CustomResponse`.

### Tests

- Test count: **27 → 49** (`StreamingResponseTests`, `MultipartReaderTests`, `ResponseCachingTests`, `ValidationTests`).

## [2.0.0] — Unreleased

Correctness, performance, and lifecycle improvements. Multi-targets `net8.0` and `net9.0`.

### Correctness

- **Sync/async router parity** — `Router.Route(HttpListenerRequest)` and `RouteAsync(...)` now share the same binding pipeline. The old `InvokeSync` path silently ignored `[FromBody]`, `[FromForm]`, `[FromQuery]`, and complex POST/PUT/PATCH bodies. Removed.
- **400 instead of 500 on bad input** — invalid route / query / form values (bad `int`, malformed `Guid`, unparseable `DateOnly`, etc.) were caught as `InvalidCastException` and surfaced as 500. They now return 400 with a descriptive message.
- **Full type coverage** — `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `bool`, `enum`, all primitives + nullable variants are first-class for route / query / form params (centralised in `TypeConversion.TryConvert`).
- **JSON parse failure → 400** — `[FromBody]` and POST/PUT/PATCH complex params catch `JsonException` and return 400 with the parser message instead of bubbling as 500.
- **`Router.HandleRawRequest`** now accepts an optional `headers` dictionary and `contentType`. It also infers `application/json` when the body starts with `{`/`[`, instead of forcing `text/plain`. (Without this, JSON bodies sent via the raw entry point were impossible to deserialise.)
- **`MapStaticFiles` no longer silently overrides** an existing `"/{*path}"` route. If the application registered one first, the static-file fallback is skipped (logged).
- **`MapStaticFiles` path-traversal hardening** — the canonicalised candidate path must live strictly under the root directory (or be the root itself), not merely start with the root prefix.

### Performance

- **Compiled handler delegates** — each `RouteDefinition` caches a `Func<object?[], object?>` compiled from the delegate via `System.Linq.Expressions`. Per-request `Delegate.DynamicInvoke` is gone.
- **Cached `ParameterInfo[]`** — each `RouteDefinition` materialises its handler's parameter array once at registration time instead of reflecting on every request.
- **Cached `JsonSerializerOptions`** in `Response` and `Router` — was being allocated on every JSON response / body deserialise.
- **`Response.OkJson` / `Response.Json`** use `JsonSerializer.SerializeToUtf8Bytes` directly instead of `Serialize` → `Encoding.UTF8.GetBytes`.
- **`MapStaticFiles`** streams files through `FileStream(useAsync: true)` — was previously `File.ReadAllBytes` for the entire response, even for multi-MB assets.
- **Response writes are async** — the `HttpListener` host writes the response with `WriteAsync`. Slow clients no longer hold a thread-pool thread.

### Lifecycle

- **Graceful shutdown** — `LiteWebApplication.RunAsync(options, cancellationToken)` is the new primary entry point. It honours both the supplied `CancellationToken` and a built-in `Ctrl+C` handler. Stops accepting new requests, drains in-flight requests for up to 10 seconds, then closes the listener cleanly. `Run(...)` keeps its old sync signature and is implemented in terms of `RunAsync`.
- **`StopAsync()`** — public method that signals shutdown from anywhere (e.g. a `/admin/shutdown` route or a hosted service).

### Lower-priority fixes

- **`LiteHttpContext.SetResponseHeader`** no longer double-writes (it used to push to `ResponseHeaders` and `RawResponse.Headers`, then the host copied `ResponseHeaders` to `RawResponse.Headers` again). Now strictly populates the dictionary; the host flushes once, skipping `Content-Type`/`Content-Length` which need direct property assignment.
- **`RequestBinder.Bind<T>`** now handles `enum` and nullable value types — the non-generic `Bind(string, Type)` already did, the generic overload didn't.
- **`RequestBinder.ParseMultipartFormData`** is slightly more tolerant — boundary parsing trims whitespace / quotes; multi-line values still collapse but no longer crash on missing `Content-Disposition` name.
- `Response` helpers all emit `; charset=utf-8` so `application/json` / `text/html` responses don't show mojibake in browsers that pick a non-UTF default.

### Tooling

- **Multi-target** `net8.0;net9.0` for both `LiteAPI` and `LiteAPI.Tests`.
- `Directory.Build.props` carries the shared `Version`, `Authors`, repo / license metadata, and deterministic / CI-build flags so each csproj stays focused.
- **Test coverage tripled** — 27 tests (up from 3) across `TypeConversion`, `DelegateInvoker`, and the `Router` binding pipeline.

Version bumped from `1.1.3` → **`2.0.0`**.
