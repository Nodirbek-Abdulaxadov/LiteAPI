# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Ubuntu 26.04.1 LTS, kernel 7.0.0-48-generic
- **Runtime:** ASP.NET Core 10.0.13 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, d8f8d9e, modified); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 1.0 | **988,408** | **982,061** | **647,870** | **954,878** | **924,610** | **903,050** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 2.0 | 923,640 | 910,883 | 620,208 | 879,421 | 855,949 | 805,786 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 3.3 | 853,431 | 817,160 | 553,863 | 751,312 | 704,400 | 646,208 |
| 4 | ASP.NET Core Minimal API | 3.7 | 840,420 | 809,421 | 521,251 | 722,602 | 755,668 | 697,564 |
| 5 | ASP.NET Core Web API (controllers) | 5.0 | 699,638 | 688,597 | 484,624 | 601,552 | 582,004 | 516,875 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 0.21 / **0.87** | 0.22 / **0.88** | 0.35 / **1.12** | 0.22 / **0.90** | 0.23 / **0.91** | 0.23 / **0.92** |
| 2 | ASP.NET Core Minimal API on the Rust listener | 0.23 / 0.99 | 0.23 / 0.98 | 0.36 / 1.20 | 0.24 / 1.01 | 0.24 / 1.06 | 0.26 / 1.08 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 0.25 / 0.99 | 0.26 / 1.06 | 0.41 / 1.32 | 0.28 / 1.10 | 0.30 / 1.19 | 0.33 / 1.27 |
| 4 | ASP.NET Core Minimal API | 0.28 / 0.99 | 0.28 / 1.02 | 0.44 / 1.50 | 0.31 / 1.25 | 0.30 / 1.09 | 0.33 / 1.16 |
| 5 | ASP.NET Core Web API (controllers) | 0.32 / 1.22 | 0.33 / 1.21 | 0.47 / 1.55 | 0.37 / 1.41 | 0.38 / 1.47 | 0.42 / 1.77 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 988,408 | 0.21 | 0.45 | 0.87 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 923,640 | 0.23 | 0.48 | 0.99 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 853,431 | 0.25 | 0.53 | 0.99 |
| 4 | ASP.NET Core Minimal API | 840,420 | 0.28 | 0.50 | 0.99 |
| 5 | ASP.NET Core Web API (controllers) | 699,638 | 0.32 | 0.62 | 1.22 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 982,061 | 0.22 | 0.45 | 0.88 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 910,883 | 0.23 | 0.49 | 0.98 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 817,160 | 0.26 | 0.55 | 1.06 |
| 4 | ASP.NET Core Minimal API | 809,421 | 0.28 | 0.52 | 1.02 |
| 5 | ASP.NET Core Web API (controllers) | 688,597 | 0.33 | 0.64 | 1.21 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 647,870 | 0.35 | 0.63 | 1.12 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 620,208 | 0.36 | 0.68 | 1.20 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 553,863 | 0.41 | 0.76 | 1.32 |
| 4 | ASP.NET Core Minimal API | 521,251 | 0.44 | 0.81 | 1.50 |
| 5 | ASP.NET Core Web API (controllers) | 484,624 | 0.47 | 0.87 | 1.55 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 954,878 | 0.22 | 0.47 | 0.90 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 879,421 | 0.24 | 0.51 | 1.01 |
| 3 | ASP.NET Core Web API (controllers) on the Rust listener | 751,312 | 0.28 | 0.59 | 1.10 |
| 4 | ASP.NET Core Minimal API | 722,602 | 0.31 | 0.60 | 1.25 |
| 5 | ASP.NET Core Web API (controllers) | 601,552 | 0.37 | 0.74 | 1.41 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 924,610 | 0.23 | 0.49 | 0.91 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 855,949 | 0.24 | 0.52 | 1.06 |
| 3 | ASP.NET Core Minimal API | 755,668 | 0.30 | 0.57 | 1.09 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 704,400 | 0.30 | 0.64 | 1.19 |
| 5 | ASP.NET Core Web API (controllers) | 582,004 | 0.38 | 0.78 | 1.47 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | LiteAPI (Rust listener) | 903,050 | 0.23 | 0.50 | 0.92 |
| 2 | ASP.NET Core Minimal API on the Rust listener | 805,786 | 0.26 | 0.56 | 1.08 |
| 3 | ASP.NET Core Minimal API | 697,564 | 0.33 | 0.62 | 1.16 |
| 4 | ASP.NET Core Web API (controllers) on the Rust listener | 646,208 | 0.33 | 0.69 | 1.27 |
| 5 | ASP.NET Core Web API (controllers) | 516,875 | 0.42 | 0.83 | 1.77 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| LiteAPI (Rust listener) | 953,258 – 996,058 | 947,837 – 988,990 | 636,042 – 662,435 | 938,847 – 955,727 | 915,159 – 933,927 | 876,857 – 909,206 |
| ASP.NET Core Minimal API on the Rust listener | 903,794 – 925,224 | 904,174 – 914,646 | 604,651 – 649,615 | 853,478 – 911,241 | 830,249 – 892,894 | 787,011 – 896,153 |
| ASP.NET Core Web API (controllers) on the Rust listener | 705,330 – 864,073 | 706,345 – 844,827 | 546,022 – 573,830 | 750,908 – 760,849 | 648,088 – 712,377 | 632,896 – 675,586 |
| ASP.NET Core Minimal API | 805,507 – 877,511 | 772,232 – 833,160 | 507,195 – 572,220 | 721,016 – 750,959 | 736,869 – 788,024 | 671,983 – 722,931 |
| ASP.NET Core Web API (controllers) | 634,944 – 722,024 | 626,527 – 698,024 | 432,542 – 496,530 | 535,082 – 621,825 | 543,561 – 607,082 | 488,957 – 553,172 |
