# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 5df5589); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=shared`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 1.0 | **854,865** | **842,424** | **680,626** | **780,792** | **821,413** | **807,975** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 2.3 | 254,094 | 257,658 | 273,506 | 255,384 | 253,531 | 255,500 |
| 3 | LiteAPI (Rust listener) | 2.7 | 240,355 | 258,734 | 249,363 | 252,901 | 258,233 | 251,005 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 0.00 / **2.00** | 0.00 / **2.02** | 0.00 / 2.11 | 0.00 / 2.41 | 0.00 / 2.50 | 0.00 / 2.40 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1.05 / 2.21 | 1.05 / 2.19 | 1.03 / **1.98** | 1.04 / 2.18 | 1.06 / 2.23 | 1.05 / 2.20 |
| 3 | LiteAPI (Rust listener) | 1.07 / 2.24 | 1.05 / 2.13 | 1.06 / 2.12 | 1.06 / **2.15** | 1.05 / **2.13** | 1.06 / **2.17** |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 854,865 | 0.00 | 1.74 | 2.00 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 254,094 | 1.05 | 1.63 | 2.21 |
| 3 | LiteAPI (Rust listener) | 240,355 | 1.07 | 1.65 | 2.24 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 842,424 | 0.00 | 1.74 | 2.02 |
| 2 | LiteAPI (Rust listener) | 258,734 | 1.05 | 1.59 | 2.13 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 257,658 | 1.05 | 1.61 | 2.19 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 680,626 | 0.00 | 1.50 | 2.11 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 273,506 | 1.03 | 1.54 | 1.98 |
| 3 | LiteAPI (Rust listener) | 249,363 | 1.06 | 1.60 | 2.12 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 780,792 | 0.00 | 0.96 | 2.41 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 255,384 | 1.04 | 1.59 | 2.18 |
| 3 | LiteAPI (Rust listener) | 252,901 | 1.06 | 1.61 | 2.15 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 821,413 | 0.00 | 1.50 | 2.50 |
| 2 | LiteAPI (Rust listener) | 258,233 | 1.05 | 1.59 | 2.13 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 253,531 | 1.06 | 1.63 | 2.23 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 807,975 | 0.00 | 1.51 | 2.40 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 255,500 | 1.05 | 1.62 | 2.20 |
| 3 | LiteAPI (Rust listener) | 251,005 | 1.06 | 1.61 | 2.17 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| ASP.NET Core Minimal API | 828,667 – 856,363 | 829,746 – 844,979 | 627,170 – 683,815 | 761,498 – 782,364 | 819,071 – 823,513 | 804,193 – 810,475 |
| ASP.NET Core Minimal API on the Rust listener | 241,775 – 260,793 | 256,642 – 261,445 | 243,839 – 273,891 | 253,763 – 259,983 | 243,792 – 257,199 | 247,645 – 266,297 |
| LiteAPI (Rust listener) | 236,998 – 256,109 | 258,627 – 265,892 | 238,899 – 261,419 | 251,018 – 259,029 | 255,975 – 260,432 | 250,739 – 252,620 |

## Problems

- ASP.NET Core Minimal API `items`: 0 non-2xx, 176 client errors; 176 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API on the Rust listener `route`: 0 non-2xx, 22 client errors; 22 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- LiteAPI (Rust listener) `route`: 0 non-2xx, 52 client errors; 52 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
