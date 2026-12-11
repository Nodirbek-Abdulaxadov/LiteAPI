# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 5df5589); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 1, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=sharded LITEAPI_RUST_WORKER_THREADS=20`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1.0 | **411,956** | **419,271** | **377,863** | **410,960** | **403,592** | **603,470** |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 0.00 / **2.51** | 0.00 / **2.51** | 0.50 / **2.51** | 0.00 / **2.52** | 0.50 / **2.64** | 0.00 / **2.50** |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 411,956 | 0.00 | 1.74 | 2.51 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 419,271 | 0.00 | 1.74 | 2.51 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 377,863 | 0.50 | 1.74 | 2.51 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 410,960 | 0.00 | 1.74 | 2.52 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 403,592 | 0.50 | 1.74 | 2.64 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 603,470 | 0.00 | 1.52 | 2.50 |
