# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Ubuntu 26.04.1 LTS, kernel 7.0.0-48-generic
- **Runtime:** ASP.NET Core 10.0.13 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, d8f8d9e); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1.2 | **1,242,044** | **1,214,846** | 754,921 | **1,217,169** | **1,204,809** | **1,126,127** |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 1.8 | 1,175,423 | 1,119,392 | **769,838** | 1,017,813 | 1,069,162 | 997,170 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 3.0 | 984,899 | 976,437 | 677,503 | 981,831 | 946,962 | 911,614 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 4.3 | 959,068 | 932,091 | 627,430 | 873,124 | 820,653 | 749,479 |
| 5 | ASP.NET Core Minimal API | 4.7 | 902,265 | 873,823 | 599,148 | 817,837 | 854,596 | 781,733 |
| 6 | ASP.NET Core Web API (controllers) | 6.0 | 779,915 | 755,878 | 541,689 | 664,114 | 679,539 | 604,775 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 0.18 / **0.67** | 0.18 / **0.68** | 0.30 / **0.91** | 0.18 / **0.69** | 0.18 / **0.72** | 0.19 / **0.71** |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 0.10 / 2.30 | 0.10 / 2.42 | 0.19 / 3.18 | 0.11 / 2.62 | 0.11 / 2.50 | 0.13 / 2.77 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 0.21 / 0.89 | 0.21 / 0.90 | 0.33 / 1.06 | 0.21 / 0.87 | 0.22 / 0.91 | 0.23 / 0.93 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 0.22 / 0.85 | 0.23 / 0.89 | 0.36 / 1.15 | 0.24 / 0.92 | 0.26 / 0.98 | 0.29 / 1.05 |
| 5 | ASP.NET Core Minimal API | 0.25 / 1.01 | 0.26 / 1.00 | 0.38 / 1.41 | 0.27 / 1.18 | 0.26 / 1.04 | 0.29 / 1.11 |
| 6 | ASP.NET Core Web API (controllers) | 0.29 / 1.12 | 0.29 / 1.19 | 0.42 / 1.55 | 0.33 / 1.43 | 0.33 / 1.26 | 0.37 / 1.50 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1,242,044 | 0.18 | 0.34 | 0.67 |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 1,175,423 | 0.10 | 0.43 | 2.30 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 984,899 | 0.21 | 0.45 | 0.89 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 959,068 | 0.22 | 0.47 | 0.85 |
| 5 | ASP.NET Core Minimal API | 902,265 | 0.25 | 0.47 | 1.01 |
| 6 | ASP.NET Core Web API (controllers) | 779,915 | 0.29 | 0.56 | 1.12 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1,214,846 | 0.18 | 0.35 | 0.68 |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 1,119,392 | 0.10 | 0.45 | 2.42 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 976,437 | 0.21 | 0.46 | 0.90 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 932,091 | 0.23 | 0.48 | 0.89 |
| 5 | ASP.NET Core Minimal API | 873,823 | 0.26 | 0.49 | 1.00 |
| 6 | ASP.NET Core Web API (controllers) | 755,878 | 0.29 | 0.58 | 1.19 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API, Kestrel inline | 769,838 | 0.19 | 0.58 | 3.18 |
| 2 | ASP.NET Core Minimal API on the Rust listener, inline | 754,921 | 0.30 | 0.56 | 0.91 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 677,503 | 0.33 | 0.62 | 1.06 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 627,430 | 0.36 | 0.67 | 1.15 |
| 5 | ASP.NET Core Minimal API | 599,148 | 0.38 | 0.69 | 1.41 |
| 6 | ASP.NET Core Web API (controllers) | 541,689 | 0.42 | 0.77 | 1.55 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1,217,169 | 0.18 | 0.34 | 0.69 |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 1,017,813 | 0.11 | 0.54 | 2.62 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 981,831 | 0.21 | 0.46 | 0.87 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 873,124 | 0.24 | 0.52 | 0.92 |
| 5 | ASP.NET Core Minimal API | 817,837 | 0.27 | 0.54 | 1.18 |
| 6 | ASP.NET Core Web API (controllers) | 664,114 | 0.33 | 0.67 | 1.43 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1,204,809 | 0.18 | 0.34 | 0.72 |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 1,069,162 | 0.11 | 0.49 | 2.50 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 946,962 | 0.22 | 0.48 | 0.91 |
| 4 | ASP.NET Core Minimal API | 854,596 | 0.26 | 0.51 | 1.04 |
| 5 | ASP.NET Core Web API (controllers) on the Rust listener | 820,653 | 0.26 | 0.55 | 0.98 |
| 6 | ASP.NET Core Web API (controllers) | 679,539 | 0.33 | 0.64 | 1.26 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1,126,127 | 0.19 | 0.37 | 0.71 |
| 2 | ASP.NET Core Minimal API, Kestrel inline | 997,170 | 0.13 | 0.48 | 2.77 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 911,614 | 0.23 | 0.49 | 0.93 |
| 4 | ASP.NET Core Minimal API | 781,733 | 0.29 | 0.56 | 1.11 |
| 5 | ASP.NET Core Web API (controllers) on the Rust listener | 749,479 | 0.29 | 0.59 | 1.05 |
| 6 | ASP.NET Core Web API (controllers) | 604,775 | 0.37 | 0.71 | 1.50 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| ASP.NET Core Minimal API on the Rust listener, inline | 1,213,365 – 1,267,342 | 1,179,245 – 1,319,796 | 754,120 – 761,139 | 1,187,473 – 1,253,911 | 1,188,609 – 1,268,125 | 1,119,729 – 1,189,558 |
| ASP.NET Core Minimal API, Kestrel inline | 1,141,689 – 1,222,562 | 1,082,344 – 1,176,201 | 734,190 – 805,924 | 970,491 – 1,060,057 | 1,053,742 – 1,118,363 | 990,708 – 1,036,706 |
| ASP.NET Core Minimal API on the Rust listener | 931,036 – 1,022,573 | 915,291 – 1,036,905 | 608,773 – 692,128 | 889,549 – 1,009,249 | 874,136 – 983,447 | 880,986 – 944,432 |
| ASP.NET Core Web API (controllers) on the Rust listener | 828,153 – 966,304 | 887,150 – 947,783 | 603,758 – 635,111 | 838,055 – 882,187 | 783,366 – 830,884 | 708,497 – 753,532 |
| ASP.NET Core Minimal API | 844,466 – 903,230 | 784,115 – 875,344 | 519,646 – 602,135 | 698,462 – 822,238 | 692,896 – 865,462 | 652,134 – 788,837 |
| ASP.NET Core Web API (controllers) | 741,760 – 786,650 | 729,050 – 770,359 | 513,432 – 548,296 | 643,454 – 683,796 | 630,031 – 680,619 | 573,067 – 606,469 |
