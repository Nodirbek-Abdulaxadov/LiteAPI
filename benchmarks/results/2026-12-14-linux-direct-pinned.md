# LiteAPI vs ASP.NET Core — 2026-12-14

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Ubuntu 26.04.1 LTS, kernel 7.0.0-48-generic
- **Runtime:** ASP.NET Core 10.0.13 (all apps target net10.0)
- **LiteAPI:** 2.5.0 (repo source, 16a6cb2); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 8 s per endpoint after a 2 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine; server on CPUs 0-7, bombardier on CPUs 8-19)
- **Rounds:** 2, interleaved; each cell is the median round by RPS
- **RPS** = 2xx responses per second; **CPU** = the server's CPU time (user + kernel) per request

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1.5 | 1,153,853 | 1,146,007 | **716,677** | **1,138,084** | **1,132,478** | **1,080,421** |
| 2 | LiteAPI (Rust listener) | 2.2 | 1,148,236 | 1,149,508 | 679,593 | 1,110,417 | 1,114,600 | 1,063,120 |
| 3 | ASP.NET Core Minimal API | 2.3 | **1,263,068** | **1,193,486** | 626,856 | 956,498 | 1,033,537 | 864,850 |
| 4 | FastEndpoints | 4.8 | 985,004 | 952,053 | 516,328 | 832,689 | 869,596 | 828,278 |
| 5 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 5.0 | 884,055 | 856,960 | 550,573 | 841,558 | 851,982 | 828,850 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 5.2 | 1,036,129 | 944,255 | 496,943 | 841,887 | 804,059 | 790,751 |
| 7 | ASP.NET Core Web API (controllers) | 7.0 | 830,152 | 814,367 | 450,613 | 690,020 | 461,857 | 322,877 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 0.20 / 0.56 | 0.20 / 0.66 | 0.32 / **0.91** | 0.20 / 0.74 | 0.20 / 0.75 | 0.21 / 0.70 |
| 2 | LiteAPI (Rust listener) | 0.20 / 0.58 | 0.20 / **0.62** | 0.34 / 0.99 | 0.20 / **0.64** | 0.20 / 0.74 | 0.21 / **0.68** |
| 3 | ASP.NET Core Minimal API | 0.17 / 0.72 | 0.18 / 0.74 | 0.38 / 1.00 | 0.22 / 1.11 | 0.21 / 0.80 | 0.26 / 0.91 |
| 4 | FastEndpoints | 0.22 / 0.87 | 0.23 / 0.88 | 0.45 / 1.36 | 0.25 / 1.15 | 0.26 / 0.91 | 0.27 / 0.95 |
| 5 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 0.28 / **0.53** | 0.29 / 0.64 | 0.41 / 1.10 | 0.28 / 0.77 | 0.28 / **0.68** | 0.29 / 0.68 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 0.22 / 0.69 | 0.23 / 0.75 | 0.43 / 1.35 | 0.26 / 0.83 | 0.28 / 0.85 | 0.28 / 0.92 |
| 7 | ASP.NET Core Web API (controllers) | 0.24 / 1.25 | 0.25 / 1.26 | 0.50 / 1.73 | 0.31 / 1.36 | 0.32 / 6.69 | 0.39 / 13.14 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 1,263,068 | 0.17 | 0.32 | 0.72 | 5.77 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 1,153,853 | 0.20 | 0.30 | 0.56 | 5.77 |
| 3 | LiteAPI (Rust listener) | 1,148,236 | 0.20 | 0.32 | 0.58 | 5.38 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 1,036,129 | 0.22 | 0.35 | 0.69 | 6.75 |
| 5 | FastEndpoints | 985,004 | 0.22 | 0.34 | 0.87 | 6.31 |
| 6 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 884,055 | 0.28 | 0.37 | 0.53 | 8.15 |
| 7 | ASP.NET Core Web API (controllers) | 830,152 | 0.24 | 0.51 | 1.25 | 7.34 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 1,193,486 | 0.18 | 0.29 | 0.74 | 5.94 |
| 2 | LiteAPI (Rust listener) | 1,149,508 | 0.20 | 0.32 | 0.62 | 5.37 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 1,146,007 | 0.20 | 0.32 | 0.66 | 6.20 |
| 4 | FastEndpoints | 952,053 | 0.23 | 0.36 | 0.88 | 6.51 |
| 5 | ASP.NET Core Web API (controllers) on the Rust listener | 944,255 | 0.23 | 0.39 | 0.75 | 6.94 |
| 6 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 856,960 | 0.29 | 0.38 | 0.64 | 7.38 |
| 7 | ASP.NET Core Web API (controllers) | 814,367 | 0.25 | 0.49 | 1.26 | 7.59 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 716,677 | 0.32 | 0.50 | 0.91 | 10.20 |
| 2 | LiteAPI (Rust listener) | 679,593 | 0.34 | 0.52 | 0.99 | 9.83 |
| 3 | ASP.NET Core Minimal API | 626,856 | 0.38 | 0.52 | 1.00 | 11.80 |
| 4 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 550,573 | 0.41 | 0.65 | 1.10 | 11.09 |
| 5 | FastEndpoints | 516,328 | 0.45 | 0.64 | 1.36 | 12.62 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 496,943 | 0.43 | 0.72 | 1.35 | 12.40 |
| 7 | ASP.NET Core Web API (controllers) | 450,613 | 0.50 | 0.76 | 1.73 | 14.06 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1,138,084 | 0.20 | 0.32 | 0.74 | 6.10 |
| 2 | LiteAPI (Rust listener) | 1,110,417 | 0.20 | 0.35 | 0.64 | 5.45 |
| 3 | ASP.NET Core Minimal API | 956,498 | 0.22 | 0.39 | 1.11 | 6.10 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 841,887 | 0.26 | 0.46 | 0.83 | 7.85 |
| 5 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 841,558 | 0.28 | 0.38 | 0.77 | 7.27 |
| 6 | FastEndpoints | 832,689 | 0.25 | 0.46 | 1.15 | 7.07 |
| 7 | ASP.NET Core Web API (controllers) | 690,020 | 0.31 | 0.59 | 1.36 | 8.49 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1,132,478 | 0.20 | 0.32 | 0.75 | 6.11 |
| 2 | LiteAPI (Rust listener) | 1,114,600 | 0.20 | 0.36 | 0.74 | 5.76 |
| 3 | ASP.NET Core Minimal API | 1,033,537 | 0.21 | 0.32 | 0.80 | 6.14 |
| 4 | FastEndpoints | 869,596 | 0.26 | 0.39 | 0.91 | 7.15 |
| 5 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 851,982 | 0.28 | 0.38 | 0.68 | 7.23 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 804,059 | 0.28 | 0.48 | 0.85 | 8.29 |
| 7 | ASP.NET Core Web API (controllers) | 461,857 | 0.32 | 0.62 | 6.69 | 9.90 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |
|---:|---|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener | 1,080,421 | 0.21 | 0.35 | 0.70 | 6.53 |
| 2 | LiteAPI (Rust listener) | 1,063,120 | 0.21 | 0.35 | 0.68 | 5.79 |
| 3 | ASP.NET Core Minimal API | 864,850 | 0.26 | 0.39 | 0.91 | 7.10 |
| 4 | ASP.NET Core Minimal API on the Rust listener, no direct writes | 828,850 | 0.29 | 0.41 | 0.68 | 7.63 |
| 5 | FastEndpoints | 828,278 | 0.27 | 0.41 | 0.95 | 8.23 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 790,751 | 0.28 | 0.46 | 0.92 | 9.34 |
| 7 | ASP.NET Core Web API (controllers) | 322,877 | 0.39 | 0.94 | 13.14 | 11.83 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| ASP.NET Core Minimal API on the Rust listener | 1,153,853 – 1,160,810 | 1,146,007 – 1,147,133 | 716,677 – 747,403 | 1,138,084 – 1,178,615 | 1,132,478 – 1,139,291 | 1,080,421 – 1,082,390 |
| LiteAPI (Rust listener) | 1,148,236 – 1,157,991 | 1,149,508 – 1,156,149 | 679,593 – 693,501 | 1,110,417 – 1,134,400 | 1,114,600 – 1,124,937 | 1,063,120 – 1,116,447 |
| ASP.NET Core Minimal API | 1,263,068 – 1,266,338 | 1,193,486 – 1,198,568 | 626,856 – 636,227 | 956,498 – 1,031,839 | 1,033,537 – 1,070,696 | 864,850 – 886,614 |
| FastEndpoints | 985,004 – 1,101,603 | 952,053 – 958,824 | 516,328 – 517,572 | 832,689 – 888,194 | 869,596 – 968,830 | 828,278 – 837,966 |
| ASP.NET Core Minimal API on the Rust listener, no direct writes | 884,055 – 888,991 | 856,960 – 857,194 | 550,573 – 553,027 | 841,558 – 843,084 | 851,982 – 854,137 | 828,850 – 833,257 |
| ASP.NET Core Web API (controllers) on the Rust listener | 1,036,129 – 1,092,797 | 944,255 – 1,070,455 | 496,943 – 603,701 | 841,887 – 928,682 | 804,059 – 880,329 | 790,751 – 797,585 |
| ASP.NET Core Web API (controllers) | 830,152 – 893,135 | 814,367 – 858,873 | 450,613 – 498,700 | 690,020 – 715,471 | 461,857 – 558,708 | 322,877 – 330,528 |
