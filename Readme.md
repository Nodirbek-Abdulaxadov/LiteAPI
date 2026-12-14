# LiteAPI

A small, dependency-free C# web framework for REST APIs. Handlers and middleware are plain .NET;
requests are served either by `HttpListener` or by an embedded Rust (tokio) HTTP/1.1 listener.

```bash
dotnet add package LiteAPI.Core   # .NET 8 or 9
```

## Quick start

```csharp
var app = LiteWebApplication.CreateBuilder(args).Build();

app.Get("/", () => Response.Ok("Hello from LiteAPI"));
app.Get("/users/{id}", (int id) => Response.OkJson(new { id }));
app.Post("/users", (CreateUser body) => Response.OkJson(body));

app.RunWithRust();   // Rust listener on 127.0.0.1:6080 (app.Run() = HttpListener on localhost:6070)

record CreateUser(string Name, int Age);
```

## Benchmark

LiteAPI 2.4.0 vs ASP.NET Core 10 on the same six endpoints (text, JSON, 100-item JSON, route
parameter, query parameters, POST JSON body). Linux, 20 cores, 256 connections; average over the
six endpoints:

| # | Framework | RPS | p50 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|
| 1 | **LiteAPI (Rust listener)** | **975,075** | **0.23** | **0.86** |
| 2 | ASP.NET Core Minimal API | 817,342 | 0.28 | 1.13 |
| 3 | FastEndpoints | 764,441 | 0.30 | 1.19 |
| 4 | ASP.NET Core Web API (controllers) | 693,279 | 0.33 | 1.28 |
| 5 | LiteAPI (HttpListener host) | 368,229 | 0.54 | 3.83 |

Per-endpoint results and how to run it: [`benchmarks/`](benchmarks/).

## Existing ASP.NET Core apps

The same Rust listener also runs an unchanged ASP.NET Core app (Minimal API, controllers,
middleware, DI) in place of Kestrel — on Linux ~15% (Minimal API) to ~21% (controllers) more RPS
than on Kestrel:

```csharp
// dotnet add package LiteAPI.AspNetCore
builder.WebHost.UseLiteRust();
```

TLS (`https://` addresses), HTTP/2 (ALPN and h2c, with trailers), WebSockets and streamed request
bodies work. See [`LiteAPI.AspNetCore`](LiteAPI.AspNetCore/README.md).

**Windows** (same machine, Windows 11): about on par with Kestrel — Minimal API 752k vs 798k RPS
(−6%), controllers 704k vs 735k (−4%); with handlers run inline on both servers 876k vs 743k (+18%)
([`benchmarks/results/2026-12-11-windows-sharded.md`](benchmarks/results/2026-12-11-windows-sharded.md)).

## Features

- Routing with `{param}` and `{*path}`; binding from route, query, JSON body and forms
  (`[FromRoute]`, `[FromQuery]`, `[FromBody]`, `[FromForm]`)
- Typed binders generated at compile time (source generator + C# interceptors)
- Middleware: logging, request id, CORS, API key / Bearer auth, roles and policies, rate limiting,
  compression, response caching, metrics, health check
- DataAnnotations validation, file uploads, SSE / file / stream responses, static files, OpenAPI
- Body size limit (413), optional concurrency limit, graceful shutdown

```csharp
var builder = LiteWebApplication.CreateBuilder(args);
builder.AddAuthentication(a =>
{
    a.DefaultScheme = AuthScheme.Bearer;
    a.ValidateBearerToken = token => token == "secret-token";
});
builder.AddValidation();

var app = builder.Build();
app.UseLogging();
app.UseRateLimiting(maxRequests: 20, perSeconds: 10, perIp: true);
app.UseAuthentication();
app.UseAuthorization();
app.UseOpenApi();                                   // /swagger

app.Get("/admin", () => Response.Ok("hi")).RequireRoles("Admin");
app.Get("/files/{name}", (string name) => Response.File($"./uploads/{name}"));
app.MapStaticFiles();                               // wwwroot

app.RunWithRust(new LiteServerOptions { MaxRequestBodyBytes = 64 * 1024 });
```

## Hosting

`app.Run()` serves with `HttpListener`; `app.RunWithRust()` with the Rust listener (native
binaries for win/linux/osx × x64/arm64 ship in the package). Both run the same middleware and
handlers. Use `LiteRequest` in handlers, not `HttpListenerRequest` (managed host only).

| Rust listener setting | Default |
|---|---|
| `LITEAPI_RUST_ADDR` (several: comma-separated) | `127.0.0.1:6080` |
| `LITEAPI_RUST_WORKER_THREADS` | half the logical cores |
| `LiteServerOptions.MaxConcurrentRequests` | `0` (no limit) |
| `LiteServerOptions.MaxRequestBodyBytes` | 10 MiB |

Also: `LITEAPI_RUST_MAX_HEADER_BYTES` (64 KiB), `LITEAPI_RUST_READ_TIMEOUT_SECS` /
`LITEAPI_RUST_IDLE_TIMEOUT_SECS` (30 s / 15 s), `LITEAPI_RUST_DIRECT_WRITE` (`1`: responses written by
the thread that completes them, the default except on Windows; `0`: by the listener's I/O threads),
`LiteServerOptions.RunHandlersInline`.
The packages turn on Server GC, the route generator and, except on Windows, a thread-pool spin limit
of 20 (the listener feeds the pool from its own threads; idle workers spinning at the default limit
waste CPU); opt out with `<ServerGarbageCollection>`, `<LiteApiGeneratedRoutes>false</LiteApiGeneratedRoutes>` or
`<LiteApiThreadPoolSpinLimit>false</LiteApiThreadPoolSpinLimit>`.

## Building from source

```bash
dotnet build LiteAPI.sln -c Release
(cd LiteAPI/liteapi_rust && cargo build --release)   # Rust listener → LiteAPI/runtimes/<rid>/native/
dotnet test LiteAPI.sln -c Release
```

## License

MIT
