# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Ubuntu 26.04.1 LTS, kernel 7.0.0-48-generic
- **Runtime:** ASP.NET Core 10.0.13 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 983ea1c, modified); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=shared`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1.5 | 861,694 | 807,452 | 516,531 | **822,432** | **868,861** | **868,128** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1.5 | **893,914** | **855,292** | **539,172** | 745,761 | 779,470 | 693,082 |
| 3 | ASP.NET Core Minimal API | 3.0 | 806,539 | 779,953 | 512,684 | 711,934 | 665,855 | 648,611 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 0.24 / 1.09 | 0.26 / 1.16 | 0.43 / 1.48 | 0.25 / **1.10** | 0.24 / **1.01** | 0.24 / **1.01** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 0.23 / **0.99** | 0.24 / **1.04** | 0.42 / **1.43** | 0.28 / 1.22 | 0.27 / 1.18 | 0.29 / 1.44 |
| 3 | ASP.NET Core Minimal API | 0.29 / 1.00 | 0.29 / 1.06 | 0.44 / 1.52 | 0.31 / 1.25 | 0.34 / 1.26 | 0.34 / 1.41 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 893,914 | 0.23 | 0.50 | 0.99 |
| 2 | LiteAPI (Rust listener) | 861,694 | 0.24 | 0.51 | 1.09 |
| 3 | ASP.NET Core Minimal API | 806,539 | 0.29 | 0.52 | 1.00 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 855,292 | 0.24 | 0.52 | 1.04 |
| 2 | LiteAPI (Rust listener) | 807,452 | 0.26 | 0.56 | 1.16 |
| 3 | ASP.NET Core Minimal API | 779,953 | 0.29 | 0.55 | 1.06 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 539,172 | 0.42 | 0.77 | 1.43 |
| 2 | LiteAPI (Rust listener) | 516,531 | 0.43 | 0.81 | 1.48 |
| 3 | ASP.NET Core Minimal API | 512,684 | 0.44 | 0.83 | 1.52 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 822,432 | 0.25 | 0.55 | 1.10 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 745,761 | 0.28 | 0.61 | 1.22 |
| 3 | ASP.NET Core Minimal API | 711,934 | 0.31 | 0.61 | 1.25 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 868,861 | 0.24 | 0.52 | 1.01 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 779,470 | 0.27 | 0.57 | 1.18 |
| 3 | ASP.NET Core Minimal API | 665,855 | 0.34 | 0.64 | 1.26 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 868,128 | 0.24 | 0.52 | 1.01 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 693,082 | 0.29 | 0.63 | 1.44 |
| 3 | ASP.NET Core Minimal API | 648,611 | 0.34 | 0.66 | 1.41 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| LiteAPI (Rust listener) | 849,617 – 898,646 | 711,412 – 844,770 | 439,750 – 598,580 | 777,982 – 917,178 | 782,682 – 905,338 | 847,465 – 874,675 |
| ASP.NET Core Minimal API on the Rust listener | 864,945 – 922,323 | 537,494 – 874,827 | 456,927 – 552,012 | 473,465 – 881,469 | 467,639 – 819,623 | 677,142 – 798,467 |
| ASP.NET Core Minimal API | 805,417 – 831,595 | 736,616 – 803,763 | 504,482 – 519,913 | 701,377 – 767,307 | 642,564 – 742,903 | 634,453 – 684,370 |
