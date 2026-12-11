# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Ubuntu 26.04.1 LTS, kernel 7.0.0-48-generic
- **Runtime:** ASP.NET Core 10.0.13 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 983ea1c, modified); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=sharded`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1.0 | **1,146,893** | **1,142,508** | **766,719** | **1,132,561** | **1,101,360** | **1,052,331** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 2.0 | 1,102,429 | 1,120,926 | 765,408 | 1,100,832 | 1,082,415 | 1,020,203 |
| 3 | ASP.NET Core Minimal API | 3.0 | 766,741 | 770,106 | 515,217 | 699,606 | 769,082 | 628,070 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 0.11 / 1.71 | 0.11 / 1.67 | 0.26 / **1.34** | 0.11 / 1.68 | 0.11 / 1.79 | 0.12 / 1.90 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 0.11 / 1.91 | 0.11 / 1.96 | 0.23 / 1.55 | 0.11 / 1.94 | 0.12 / 1.89 | 0.12 / 1.98 |
| 3 | ASP.NET Core Minimal API | 0.30 / **1.06** | 0.30 / **1.07** | 0.44 / 1.57 | 0.32 / **1.27** | 0.29 / **1.11** | 0.36 / **1.37** |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1,146,893 | 0.11 | 0.51 | 1.71 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,102,429 | 0.11 | 0.51 | 1.91 |
| 3 | ASP.NET Core Minimal API | 766,741 | 0.30 | 0.54 | 1.06 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1,142,508 | 0.11 | 0.51 | 1.67 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,120,926 | 0.11 | 0.49 | 1.96 |
| 3 | ASP.NET Core Minimal API | 770,106 | 0.30 | 0.55 | 1.07 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 766,719 | 0.26 | 0.66 | 1.34 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 765,408 | 0.23 | 0.70 | 1.55 |
| 3 | ASP.NET Core Minimal API | 515,217 | 0.44 | 0.83 | 1.57 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1,132,561 | 0.11 | 0.53 | 1.68 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,100,832 | 0.11 | 0.51 | 1.94 |
| 3 | ASP.NET Core Minimal API | 699,606 | 0.32 | 0.61 | 1.27 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1,101,360 | 0.11 | 0.53 | 1.79 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,082,415 | 0.12 | 0.52 | 1.89 |
| 3 | ASP.NET Core Minimal API | 769,082 | 0.29 | 0.56 | 1.11 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1,052,331 | 0.12 | 0.56 | 1.90 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,020,203 | 0.12 | 0.56 | 1.98 |
| 3 | ASP.NET Core Minimal API | 628,070 | 0.36 | 0.70 | 1.37 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| LiteAPI (Rust listener) | 1,103,304 – 1,187,922 | 1,112,047 – 1,162,277 | 754,973 – 793,248 | 1,085,883 – 1,143,503 | 1,045,863 – 1,111,431 | 1,020,918 – 1,085,338 |
| ASP.NET Core Minimal API on the Rust listener | 1,098,380 – 1,107,157 | 1,094,984 – 1,150,489 | 759,258 – 782,870 | 1,080,629 – 1,101,772 | 1,054,877 – 1,119,672 | 1,001,913 – 1,075,063 |
| ASP.NET Core Minimal API | 758,499 – 826,585 | 698,778 – 822,259 | 447,845 – 552,145 | 637,368 – 751,268 | 657,067 – 774,083 | 603,160 – 719,363 |
