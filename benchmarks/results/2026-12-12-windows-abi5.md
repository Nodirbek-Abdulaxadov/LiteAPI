# LiteAPI vs ASP.NET Core — 2026-12-12

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.5.0 (repo source, ef271fe); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 1.2 | 812,560 | **811,210** | **667,694** | **754,559** | **793,915** | **781,068** |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 1.8 | **816,811** | 809,525 | 660,710 | 752,124 | 782,932 | 775,365 |
| 3 | LiteAPI (Rust listener) | 3.5 | 731,107 | 738,571 | 599,250 | 747,766 | 730,981 | 709,573 |
| 4 | ASP.NET Core Web API (controllers) | 3.7 | 790,623 | 770,142 | 623,782 | 703,535 | 725,667 | 681,130 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 5.0 | 705,254 | 708,213 | 577,184 | 702,319 | 708,370 | 702,797 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 5.8 | 707,800 | 700,276 | 523,601 | 632,092 | 608,696 | 559,785 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 0.00 / **1.50** | 0.00 / 2.00 | 0.00 / 2.00 | 0.00 / 2.30 | 0.00 / 2.50 | 0.00 / **1.50** |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 0.00 / 1.74 | 0.00 / 2.00 | 0.00 / **1.85** | 0.00 / 2.47 | 0.00 / 2.42 | 0.00 / 2.00 |
| 3 | LiteAPI (Rust listener) | 0.00 / 2.50 | 0.00 / 2.74 | 0.00 / 2.00 | 0.00 / 2.98 | 0.00 / 2.95 | 0.00 / 1.98 |
| 4 | ASP.NET Core Web API (controllers) | 0.00 / 2.00 | 0.00 / 2.01 | 0.00 / 1.92 | 0.00 / 2.51 | 0.00 / 1.87 | 0.00 / 1.75 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 0.00 / 1.89 | 0.34 / **1.74** | 0.00 / 2.65 | 0.44 / **1.50** | 0.42 / **1.15** | 0.20 / 1.75 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 0.00 / 1.75 | 0.00 / 1.75 | 0.00 / 2.08 | 0.00 / 2.01 | 0.48 / 1.74 | 0.44 / 2.01 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 816,811 | 0.00 | 1.00 | 1.74 |
| 2 | ASP.NET Core Minimal API | 812,560 | 0.00 | 1.00 | 1.50 |
| 3 | ASP.NET Core Web API (controllers) | 790,623 | 0.00 | 1.50 | 2.00 |
| 4 | LiteAPI (Rust listener) | 731,107 | 0.00 | 1.02 | 2.50 |
| 5 | ASP.NET Core Web API (controllers) on the Rust listener | 707,800 | 0.00 | 1.00 | 1.75 |
| 6 | ASP.NET Core Minimal API on the Rust listener | 705,254 | 0.00 | 1.01 | 1.89 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 811,210 | 0.00 | 1.74 | 2.00 |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 809,525 | 0.00 | 1.00 | 2.00 |
| 3 | ASP.NET Core Web API (controllers) | 770,142 | 0.00 | 1.53 | 2.01 |
| 4 | LiteAPI (Rust listener) | 738,571 | 0.00 | 1.74 | 2.74 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 708,213 | 0.34 | 0.79 | 1.74 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 700,276 | 0.00 | 1.00 | 1.75 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 667,694 | 0.00 | 1.50 | 2.00 |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 660,710 | 0.00 | 1.00 | 1.85 |
| 3 | ASP.NET Core Web API (controllers) | 623,782 | 0.00 | 1.13 | 1.92 |
| 4 | LiteAPI (Rust listener) | 599,250 | 0.00 | 1.00 | 2.00 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 577,184 | 0.00 | 1.74 | 2.65 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 523,601 | 0.00 | 1.74 | 2.08 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 754,559 | 0.00 | 1.00 | 2.30 |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 752,124 | 0.00 | 1.00 | 2.47 |
| 3 | LiteAPI (Rust listener) | 747,766 | 0.00 | 1.19 | 2.98 |
| 4 | ASP.NET Core Web API (controllers) | 703,535 | 0.00 | 1.06 | 2.51 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 702,319 | 0.44 | 0.83 | 1.50 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 632,092 | 0.00 | 1.36 | 2.01 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 793,915 | 0.00 | 1.54 | 2.50 |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 782,932 | 0.00 | 1.02 | 2.42 |
| 3 | LiteAPI (Rust listener) | 730,981 | 0.00 | 1.00 | 2.95 |
| 4 | ASP.NET Core Web API (controllers) | 725,667 | 0.00 | 1.01 | 1.87 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 708,370 | 0.42 | 0.84 | 1.15 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 608,696 | 0.48 | 1.00 | 1.74 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API | 781,068 | 0.00 | 1.00 | 1.50 |
| 2 | ASP.NET Core Minimal API, thread-pool spin limit 20 | 775,365 | 0.00 | 1.00 | 2.00 |
| 3 | LiteAPI (Rust listener) | 709,573 | 0.00 | 1.02 | 1.98 |
| 4 | ASP.NET Core Minimal API on the Rust listener | 702,797 | 0.20 | 1.00 | 1.75 |
| 5 | ASP.NET Core Web API (controllers) | 681,130 | 0.00 | 1.00 | 1.75 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 559,785 | 0.44 | 1.18 | 2.01 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| ASP.NET Core Minimal API | 810,393 – 814,416 | 793,293 – 812,856 | 651,944 – 669,167 | 748,589 – 757,695 | 790,314 – 797,996 | 773,167 – 788,183 |
| ASP.NET Core Minimal API, thread-pool spin limit 20 | 809,169 – 817,437 | 797,615 – 811,748 | 646,421 – 661,042 | 738,277 – 758,682 | 779,136 – 787,672 | 768,786 – 778,040 |
| LiteAPI (Rust listener) | 719,992 – 739,350 | 734,097 – 749,541 | 595,447 – 616,876 | 743,643 – 755,651 | 710,707 – 733,754 | 687,355 – 710,667 |
| ASP.NET Core Web API (controllers) | 763,011 – 801,103 | 768,782 – 791,449 | 595,339 – 637,004 | 683,954 – 713,876 | 699,548 – 736,402 | 654,172 – 683,885 |
| ASP.NET Core Minimal API on the Rust listener | 701,939 – 712,739 | 686,409 – 719,323 | 561,377 – 582,302 | 680,616 – 703,805 | 690,956 – 709,831 | 695,935 – 708,110 |
| ASP.NET Core Web API (controllers) on the Rust listener | 680,072 – 715,948 | 685,620 – 712,615 | 497,031 – 526,419 | 629,727 – 674,636 | 592,540 – 646,218 | 555,348 – 605,136 |

## Problems

- ASP.NET Core Web API (controllers) `json`: 0 non-2xx, 210 client errors; 210 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Web API (controllers) `route`: 0 non-2xx, 105 client errors; 105 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Web API (controllers) `query`: 0 non-2xx, 64 client errors; 64 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
