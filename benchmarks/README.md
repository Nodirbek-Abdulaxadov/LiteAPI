# Benchmarks: LiteAPI vs ASP.NET Core

HTTP throughput and latency of LiteAPI (both hosts) next to the usual ASP.NET Core
ways of writing an API, on the same six endpoints:

| Name | App | What it is |
|---|---|---|
| `aspnet-controllers` | `AspNetControllers/` | ASP.NET Core Web API, `[ApiController]` controllers |
| `aspnet-minimal` | `AspNetMinimal/` | ASP.NET Core Minimal API |
| `fastendpoints` | `AspNetFastEndpoints/` | [FastEndpoints](https://fast-endpoints.com) on ASP.NET Core |
| `liteapi` | `LiteApiApp/` (`managed`) | LiteAPI on its `HttpListener` host (`app.Run()`) |
| `liteapi-rust` | `LiteApiApp/` (`rust`) | LiteAPI on the Rust listener (`app.RunWithRust()`) |
| `aspnet-minimal-rust` | `AspNetMinimal/` (`rust`) | the Minimal API app on the Rust listener (`LiteAPI.AspNetCore`, `UseLiteRust()`) |
| `aspnet-controllers-rust` | `AspNetControllers/` (`rust`) | the controllers app on the Rust listener |
| `aspnet-minimal-spin20` | `AspNetMinimal/` | Minimal API on Kestrel with the thread-pool spin limit LiteAPI.Native sets (20) |
| `aspnet-minimal-inline` | `AspNetMinimal/` | Minimal API, Kestrel running handlers inline (`UnsafePreferInlineScheduling`, as TechEmpower) |
| `aspnet-minimal-rust-inline` | `AspNetMinimal/` (`rust`) | Minimal API on the Rust listener, handlers inline (`RunHandlersInline`) |
| `aspnet-minimal-rust-nodirect`, `aspnet-controllers-rust-nodirect`, `liteapi-rust-nodirect` | | the Rust variants with the listener's direct writes off (`LITEAPI_RUST_DIRECT_WRITE=0`) |
| `aspnet-minimal-rust-direct`, `aspnet-controllers-rust-direct`, `liteapi-rust-direct` | | ... and on (`LITEAPI_RUST_DIRECT_WRITE=1`; the default except on Windows) |
| `aspnet-minimal-rust-spin20` | `AspNetMinimal/` (`rust`) | Minimal API on the Rust listener with spin limit 20 on every OS (the package leaves Windows at the default) |

The last six rows are experiments: they run only when named in `--frameworks`.

| Endpoint | Request | Exercises |
|---|---|---|
| `plaintext` | `GET /plaintext` | routing + a 13-byte text response |
| `json` | `GET /json` | serializing a small object |
| `items` | `GET /items` | serializing a 100-item array (3.9 KB) |
| `route` | `GET /users/42` | route parameter → `int` |
| `query` | `GET /search?q=bench&page=2` | two query parameters (`string`, `int`) |
| `body` | `POST /users` + JSON | reading and deserializing a JSON body, serializing the answer |

## Running

```bash
# once: the Rust listener and bombardier
(cd LiteAPI/liteapi_rust && cargo build --release)
go install github.com/codesenberg/bombardier@latest

python3 benchmarks/bench.py                         # all apps, all endpoints, 3 rounds × 10 s
python3 benchmarks/bench.py --rounds 1 --duration 5 # quick look
python3 benchmarks/bench.py --frameworks liteapi-rust,aspnet-minimal --endpoints json,body
```

Options: `--connections` (256), `--duration` (10 s per endpoint), `--warmup` (3 s per endpoint),
`--rounds` (3), `--port` (5080), `--no-build` (reuse `*/bin/publish`), `--out` (result file stem),
`--server-cpus` / `--client-cpus` (e.g. `0-7` / `8-19`: bind the server and bombardier to separate
CPUs, Linux and Windows).

With one machine for both sides, an unpinned run lets the server borrow the client's cores and
the other way round, which flatters whichever server leaves more CPU idle. Pinned runs come
closer to a server on its own box; the per-endpoint tables also give the server's CPU time per
request, which shows efficiency even when the RPS numbers are noisy.

The script publishes every app in Release, then per round starts one server at a time,
checks that every endpoint returns exactly the expected status and body, warms each
endpoint up, measures it with bombardier and stops the server. Rounds are interleaved
and rotate the start order; each reported cell is the median round by 2xx/s.
Results go to `results/<date>-<os>.md` (tables) and `.json` (every round).

## Keeping it fair

- Every app serves the same types from `Shared/Models.cs` and must produce identical
  responses before it is measured (the script aborts that app otherwise).
- Each framework runs with its defaults. The one change: the ASP.NET Core apps clear the
  logging providers (`builder.Logging.ClearProviders()`), since without an
  `appsettings.json` they would log every request; LiteAPI has no per-request logging.
- Server GC everywhere: the default of the Web SDK, and for LiteAPI the default set by its
  package's `build/LiteAPI.Core.targets`, which `LiteApiApp.csproj` imports.
- LiteAPI is built from this repo's sources, wired up like the NuGet package (route source
  generator on, its default). Minimal API's Request Delegate Generator stays off, its
  default outside Native AOT. FastEndpoints endpoints are `AllowAnonymous()` (it is secure
  by default and these apps have no authentication).
- HTTP/1.1 keep-alive over loopback; bombardier runs on the same machine and takes CPU
  from the server, so absolute numbers depend on the machine; compare frameworks within one run.
  Nothing here covers HTTPS, HTTP/2 or HTTP/3, which only Kestrel offers.

## Latest results

[`results/2026-12-10-linux.md`](results/2026-12-10-linux.md) (also p90 and the spread of rounds):
Intel Core Ultra 7 265KF (20 cores), Ubuntu 26.04.1, ASP.NET Core 10.0.13, LiteAPI 2.4.0,
FastEndpoints 9.0.0; 256 connections, 3 rounds × 10 s, median round. RPS = 2xx responses per second.

**Rating (RPS)**

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | **1,048,923** | **1,060,214** | **713,353** | **1,042,234** | **1,008,811** | **976,915** |
| 2 | ASP.NET Core Minimal API | 908,094 | 887,613 | 612,017 | 836,420 | 855,158 | 804,750 |
| 3 | FastEndpoints | 850,894 | 828,872 | 585,194 | 786,102 | 799,017 | 736,566 |
| 4 | ASP.NET Core Web API (controllers) | 806,097 | 788,890 | 557,280 | 696,671 | 688,769 | 621,970 |
| 5 | LiteAPI (HttpListener host) | 438,553 | 429,232 | 411,144 | 405,204 | 381,618 | 143,625 |

**Latency (p50 / p99, ms)**

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 0.20 / **0.83** | 0.20 / **0.81** | 0.32 / **1.08** | 0.20 / **0.81** | 0.21 / **0.79** | 0.22 / **0.82** |
| 2 | ASP.NET Core Minimal API | 0.25 / 1.02 | 0.26 / 1.05 | 0.38 / 1.40 | 0.26 / 1.16 | 0.26 / 1.05 | 0.28 / 1.11 |
| 3 | FastEndpoints | 0.27 / 1.06 | 0.27 / 1.07 | 0.39 / 1.46 | 0.28 / 1.25 | 0.28 / 1.13 | 0.31 / 1.17 |
| 4 | ASP.NET Core Web API (controllers) | 0.28 / 1.11 | 0.28 / 1.14 | 0.42 / 1.45 | 0.32 / 1.31 | 0.33 / 1.27 | 0.36 / 1.41 |
| 5 | LiteAPI (HttpListener host) | 0.49 / 2.55 | 0.49 / 2.85 | 0.51 / 3.40 | 0.50 / 3.76 | 0.51 / 4.37 | 0.72 / 6.07 |

**ASP.NET Core on the Rust listener** — [`results/2026-12-11-linux-aspnetcore.md`](results/2026-12-11-linux-aspnetcore.md):
the same Minimal API and controllers apps, Kestrel vs `UseLiteRust()` (`LiteAPI.AspNetCore`), average of the
six endpoints, 3 rounds × 10 s.

| App | Server | RPS | p50 (ms) | p99 (ms) |
|---|---|---:|---:|---:|
| Minimal API | Rust listener | **832,648** | **0.26** | **1.05** |
| Minimal API | Kestrel | 724,488 | 0.32 | 1.17 |
| Controllers | Rust listener | **721,063** | **0.30** | **1.15** |
| Controllers | Kestrel | 595,548 | 0.38 | 1.44 |

With handlers run on the I/O threads on both servers (Kestrel `UnsafePreferInlineScheduling`, Rust
`RunHandlersInline`), Minimal API made 1,126,653 vs 1,024,800 RPS with p99 0.73 vs 2.63 ms
([`results/2026-12-11-linux-iserver.md`](results/2026-12-11-linux-iserver.md), first prototype).

**Windows** — the same machine under Windows 11, average RPS of the six endpoints
([`sharded`](results/2026-12-11-windows-sharded.md) and [`shared`](results/2026-12-11-windows-shared.md)
in one session; the first run, shared only: [`2026-12-11-windows.md`](results/2026-12-11-windows.md)):

| App | Kestrel | Rust, sharded (Windows default) | Rust, shared |
|---|---:|---:|---:|
| Minimal API | **797,747** | 752,025 (−6%) | 258,279 |
| Controllers | **735,192** | 703,977 (−4%) | 269,917 ¹ |
| LiteAPI | — | 784,380 | 251,765 |
| Minimal API, handlers inline | 742,508 | **875,811** (+18%) | 265,134 ¹ |

¹ From the first run. With the shared runtime every app stopped at ~250k RPS whatever the threads or
connections: one I/O driver does all the work. Sharded I/O threads (1 round): 5 → 585k, 10 (cores/2,
the default) → 755k, 20 → 438k. Inline has a higher tail on `/items` (p99 7.8 ms): a shard has no
work stealing, so a slow handler holds up its other connections. Latency figures from Windows are
not usable: bombardier's clock there moves in ~1 ms steps (Kestrel shows p50 = 0.00 ms).

**Runtime layout (Linux)** — `LITEAPI_RUST_RUNTIME`, 10 I/O threads, average of the six endpoints
([`shared`](results/2026-12-11-linux-runtime-shared.md), [`sharded`](results/2026-12-11-linux-runtime-sharded.md)):

| Variant | shared RPS | sharded RPS | shared p50 / p99 (ms) | sharded p50 / p99 (ms) |
|---|---:|---:|---:|---:|
| Minimal API on the Rust listener | 751,115 | **1,032,035** | 0.29 / **1.22** | **0.13** / 1.87 |
| LiteAPI (Rust listener) | 790,850 | **1,057,062** | 0.28 / **1.14** | **0.14** / 1.68 |
| Kestrel Minimal API (same runs) | 687,596 | 691,470 | | |

Sharded is the default on Windows only; on Linux it trades p99 for throughput (opt in with
`LITEAPI_RUST_RUNTIME=sharded`).

**ABI v5, 2.6 development build** — [`results/2026-12-12-linux-abi5.md`](results/2026-12-12-linux-abi5.md):
Linux, same apps, average of the six endpoints, 3 rounds × 10 s. The Rust variants run with the
thread-pool spin limit of 20 that the LiteAPI.Native package sets; Kestrel is shown with and without it.

| App | Server | RPS | p50 (ms) | p99 (ms) |
|---|---|---:|---:|---:|
| Minimal API | Rust listener | **923,322** | **0.24** | **0.91** |
| Minimal API | Kestrel | 739,035 | 0.31 | 1.20 |
| Minimal API | Kestrel, spin limit 20 | 741,323 | 0.31 | 1.19 |
| Controllers | Rust listener | **765,132** | **0.29** | **1.05** |
| Controllers | Kestrel | 634,342 | 0.36 | 1.42 |
| LiteAPI | Rust listener | 981,963 | 0.23 | 0.85 |


**TLS and HTTP/2** (2026-12-12, Linux, `/json`, 256 connections, 8 s, two runs each; not in
`bench.py` yet). Both servers run the Minimal API app with the same throwaway self-signed
certificate (`BENCH_TLS=1`, `ASPNETCORE_URLS="http://127.0.0.1:5085;https://127.0.0.1:5086"`,
add `rust` for the listener); bombardier with `-k` (and `--http2`).

| | Kestrel | Rust listener |
|---|---:|---:|
| HTTP/1.1 | 762,599 / 782,808 (p99 1.13 / 1.16 ms) | **1,034,734 / 1,068,331** (0.82 / 0.80 ms) |
| TLS + HTTP/1.1 | 563,196 / 634,355 (p99 1.62 / 1.51 ms) | **941,364 / 964,006** (0.88 / 0.86 ms) |
| TLS + HTTP/2 | 168,146 / 171,322 (p99 3.85 / 3.73 ms; 5.4k / 5.9k client errors) | **186,250 / 191,626** (3.10 / 2.91 ms; none) |

HTTP/2 numbers are bound by bombardier's Go `net/http` client on both sides.

**Direct writes, pinned** — [`results/2026-12-14-linux-direct-pinned.md`](results/2026-12-14-linux-direct-pinned.md):
Linux, server on the 8 P-cores (`--server-cpus 0-7`), bombardier on the 12 E-cores, average of
the six endpoints, 2 rounds × 8 s. CPU = the server's CPU time per request.

| App | Server | RPS | p50 (ms) | p99 (ms) | CPU (µs/req) |
|---|---|---:|---:|---:|---:|
| Minimal API | Rust listener | **1,061,253** | **0.22** | **0.72** | **6.82** |
| Minimal API | Rust listener, no direct writes | 802,330 | 0.31 | 0.73 | 8.12 |
| Minimal API | Kestrel | 989,716 | 0.24 | 0.88 | 7.14 |
| Controllers | Rust listener | **819,004** | **0.28** | **0.90** | **8.59** |
| Controllers | Kestrel | 594,981 | 0.34 | 4.24 | 9.87 |
| FastEndpoints | Kestrel | 830,658 | 0.28 | 1.02 | 7.98 |
| LiteAPI | Rust listener | 1,044,246 | 0.23 | 0.71 | 6.26 |

Kestrel still wins `plaintext` and `json` for Minimal API (1.26M / 1.19M vs 1.15M); the listener
wins the other four endpoints. Controllers on Kestrel were slow on `query` and `body` in both rounds.
