# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 5df5589); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 1, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=sharded LITEAPI_RUST_WORKER_THREADS=10`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1.0 | **804,193** | **805,887** | **591,740** | **793,981** | **781,977** | **750,581** |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 0.00 / **2.00** | 0.00 / **2.03** | 0.00 / **2.61** | 0.00 / **2.50** | 0.00 / **2.00** | 0.00 / **2.01** |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 804,193 | 0.00 | 1.32 | 2.00 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 805,887 | 0.00 | 1.32 | 2.03 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 591,740 | 0.00 | 1.74 | 2.61 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 793,981 | 0.00 | 1.00 | 2.50 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 781,977 | 0.00 | 1.09 | 2.00 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 750,581 | 0.00 | 1.17 | 2.01 |

## Problems

- ASP.NET Core Minimal API on the Rust listener `query`: 0 non-2xx, 23 client errors; 23 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
