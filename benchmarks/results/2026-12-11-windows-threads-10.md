# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** ? (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 46ad8a2); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 1, interleaved; each cell is the median round by RPS
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1.0 | **235,897** | **233,264** | **243,327** | **247,947** | **252,961** | **262,966** |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1.08 / **2.47** | 1.09 / **2.39** | 1.07 / **2.28** | 1.06 / **2.25** | 1.06 / **2.22** | 1.04 / **2.15** |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 235,897 | 1.08 | 1.70 | 2.47 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 233,264 | 1.09 | 1.69 | 2.39 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 243,327 | 1.07 | 1.65 | 2.28 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 247,947 | 1.06 | 1.65 | 2.25 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 252,961 | 1.06 | 1.63 | 2.22 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 262,966 | 1.04 | 1.59 | 2.15 |
