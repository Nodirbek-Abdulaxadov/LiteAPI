# LiteAPI vs ASP.NET Core — 2026-12-11

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows-11-10.0.28000-SP0
- **Runtime:** ASP.NET Core 10.0.12 (all apps target net10.0)
- **LiteAPI:** 2.4.0 (repo source, 5df5589); **FastEndpoints:** 9.0.0
- **Load:** bombardier, 256 connections, 10 s per endpoint after a 3 s warm-up, HTTP/1.1 keep-alive over loopback (client and server on the same machine)
- **Rounds:** 3, interleaved; each cell is the median round by RPS
- **Rust listener environment:** `LITEAPI_RUST_RUNTIME=sharded`
- **RPS** = 2xx responses per second

## Rating (RPS)

| # | Framework | Avg place | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 1.0 | **909,792** | **912,679** | **707,673** | **912,365** | **906,833** | **905,521** |
| 2 | ASP.NET Core Minimal API | 2.5 | 855,611 | 842,999 | 680,206 | 781,654 | 820,572 | 805,442 |
| 3 | LiteAPI (Rust listener) | 3.0 | 842,225 | 844,056 | 615,411 | 821,807 | 803,197 | 779,584 |
| 4 | ASP.NET Core Minimal API on the Rust listener | 4.8 | 803,609 | 803,258 | 585,037 | 787,149 | 783,937 | 749,160 |
| 5 | ASP.NET Core Minimal API, Kestrel inline | 5.0 | 830,075 | 796,839 | 655,485 | 757,699 | 773,744 | 641,207 |
| 6 | ASP.NET Core Web API (controllers) | 5.2 | 814,492 | 803,431 | 636,634 | 717,930 | 742,844 | 695,825 |
| 7 | ASP.NET Core Web API (controllers) on the Rust listener | 6.5 | 772,777 | 764,860 | 592,842 | 729,338 | 705,720 | 658,327 |

## Latency (p50 / p99, ms)

| # | Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 0.00 / 2.50 | 0.00 / 2.50 | 0.00 / 7.85 | 0.00 / 2.67 | 0.00 / 3.33 | 0.00 / 3.08 |
| 2 | ASP.NET Core Minimal API | 0.00 / 2.00 | 0.00 / 2.07 | 0.00 / **2.00** | 0.00 / 2.51 | 0.00 / 2.51 | 0.00 / 2.01 |
| 3 | LiteAPI (Rust listener) | 0.00 / 2.01 | 0.00 / 2.08 | 0.00 / 2.79 | 0.00 / 2.50 | 0.00 / 2.50 | 0.00 / 2.50 |
| 4 | ASP.NET Core Minimal API on the Rust listener | 0.00 / 2.00 | 0.00 / 2.05 | 0.00 / 2.20 | 0.00 / 2.50 | 0.00 / 2.58 | 0.00 / **2.01** |
| 5 | ASP.NET Core Minimal API, Kestrel inline | 0.00 / **1.79** | 0.00 / **2.00** | 0.00 / 2.00 | 0.00 / 3.34 | 0.00 / **2.00** | 0.00 / 2.50 |
| 6 | ASP.NET Core Web API (controllers) | 0.00 / 2.01 | 0.00 / 2.25 | 0.00 / 2.01 | 0.00 / 2.51 | 0.00 / 2.08 | 0.00 / 2.07 |
| 7 | ASP.NET Core Web API (controllers) on the Rust listener | 0.00 / 2.00 | 0.00 / 2.21 | 0.00 / 2.50 | 0.00 / **2.25** | 0.00 / 2.33 | 0.00 / 2.25 |

## Per endpoint

### `GET /plaintext` — 13-byte text

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 909,792 | 0.00 | 1.74 | 2.50 |
| 2 | ASP.NET Core Minimal API | 855,611 | 0.00 | 1.74 | 2.00 |
| 3 | LiteAPI (Rust listener) | 842,225 | 0.00 | 1.22 | 2.01 |
| 4 | ASP.NET Core Minimal API, Kestrel inline | 830,075 | 0.00 | 1.74 | 1.79 |
| 5 | ASP.NET Core Web API (controllers) | 814,492 | 0.00 | 1.74 | 2.01 |
| 6 | ASP.NET Core Minimal API on the Rust listener | 803,609 | 0.00 | 1.08 | 2.00 |
| 7 | ASP.NET Core Web API (controllers) on the Rust listener | 772,777 | 0.00 | 1.74 | 2.00 |

### `GET /json` — small JSON object

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 912,679 | 0.00 | 1.74 | 2.50 |
| 2 | LiteAPI (Rust listener) | 844,056 | 0.00 | 1.17 | 2.08 |
| 3 | ASP.NET Core Minimal API | 842,999 | 0.00 | 1.74 | 2.07 |
| 4 | ASP.NET Core Web API (controllers) | 803,431 | 0.00 | 1.50 | 2.25 |
| 5 | ASP.NET Core Minimal API on the Rust listener | 803,258 | 0.00 | 1.51 | 2.05 |
| 6 | ASP.NET Core Minimal API, Kestrel inline | 796,839 | 0.00 | 1.74 | 2.00 |
| 7 | ASP.NET Core Web API (controllers) on the Rust listener | 764,860 | 0.00 | 1.74 | 2.21 |

### `GET /items` — 100-item JSON array (3.9 KB)

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 707,673 | 0.00 | 0.57 | 7.85 |
| 2 | ASP.NET Core Minimal API | 680,206 | 0.00 | 1.49 | 2.00 |
| 3 | ASP.NET Core Minimal API, Kestrel inline | 655,485 | 0.00 | 1.56 | 2.00 |
| 4 | ASP.NET Core Web API (controllers) | 636,634 | 0.00 | 1.51 | 2.01 |
| 5 | LiteAPI (Rust listener) | 615,411 | 0.00 | 1.74 | 2.79 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 592,842 | 0.00 | 1.74 | 2.50 |
| 7 | ASP.NET Core Minimal API on the Rust listener | 585,037 | 0.00 | 1.53 | 2.20 |

### `GET /users/{id}` — route parameter → int

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 912,365 | 0.00 | 1.74 | 2.67 |
| 2 | LiteAPI (Rust listener) | 821,807 | 0.00 | 1.60 | 2.50 |
| 3 | ASP.NET Core Minimal API on the Rust listener | 787,149 | 0.00 | 1.09 | 2.50 |
| 4 | ASP.NET Core Minimal API | 781,654 | 0.00 | 1.00 | 2.51 |
| 5 | ASP.NET Core Minimal API, Kestrel inline | 757,699 | 0.00 | 1.01 | 3.34 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 729,338 | 0.00 | 1.74 | 2.25 |
| 7 | ASP.NET Core Web API (controllers) | 717,930 | 0.00 | 1.15 | 2.51 |

### `GET /search?q=&page=` — two query parameters

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 906,833 | 0.00 | 1.34 | 3.33 |
| 2 | ASP.NET Core Minimal API | 820,572 | 0.00 | 1.50 | 2.51 |
| 3 | LiteAPI (Rust listener) | 803,197 | 0.00 | 1.50 | 2.50 |
| 4 | ASP.NET Core Minimal API on the Rust listener | 783,937 | 0.00 | 1.50 | 2.58 |
| 5 | ASP.NET Core Minimal API, Kestrel inline | 773,744 | 0.00 | 1.74 | 2.00 |
| 6 | ASP.NET Core Web API (controllers) | 742,844 | 0.00 | 1.41 | 2.08 |
| 7 | ASP.NET Core Web API (controllers) on the Rust listener | 705,720 | 0.00 | 1.74 | 2.33 |

### `POST /users` — JSON body → object → JSON

| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) |
|---:|---|---:|---:|---:|---:|
| 1 | ASP.NET Core Minimal API on the Rust listener, inline | 905,521 | 0.00 | 1.11 | 3.08 |
| 2 | ASP.NET Core Minimal API | 805,442 | 0.00 | 1.50 | 2.01 |
| 3 | LiteAPI (Rust listener) | 779,584 | 0.00 | 1.51 | 2.50 |
| 4 | ASP.NET Core Minimal API on the Rust listener | 749,160 | 0.00 | 1.72 | 2.01 |
| 5 | ASP.NET Core Web API (controllers) | 695,825 | 0.00 | 1.49 | 2.07 |
| 6 | ASP.NET Core Web API (controllers) on the Rust listener | 658,327 | 0.00 | 1.74 | 2.25 |
| 7 | ASP.NET Core Minimal API, Kestrel inline | 641,207 | 0.00 | 1.19 | 2.50 |

## Spread across rounds (RPS min – max)

| Framework | `plaintext` | `json` | `items` | `route` | `query` | `body` |
|---|---:|---:|---:|---:|---:|---:|
| ASP.NET Core Minimal API on the Rust listener, inline | 901,289 – 911,848 | 911,859 – 913,489 | 706,433 – 711,318 | 907,458 – 914,897 | 893,153 – 911,541 | 883,720 – 905,603 |
| ASP.NET Core Minimal API | 854,227 – 856,956 | 842,050 – 843,098 | 678,424 – 682,765 | 777,494 – 781,841 | 799,337 – 821,042 | 805,380 – 811,943 |
| LiteAPI (Rust listener) | 836,328 – 847,893 | 814,885 – 853,744 | 599,479 – 632,496 | 807,114 – 832,545 | 797,016 – 813,099 | 778,886 – 785,124 |
| ASP.NET Core Minimal API on the Rust listener | 758,572 – 823,788 | 774,344 – 809,999 | 576,880 – 585,822 | 745,600 – 788,123 | 737,005 – 790,384 | 749,137 – 752,749 |
| ASP.NET Core Minimal API, Kestrel inline | 711,848 – 835,238 | 776,196 – 813,974 | 653,300 – 656,397 | 753,824 – 758,269 | 695,814 – 800,544 | 636,267 – 738,297 |
| ASP.NET Core Web API (controllers) | 813,049 – 816,429 | 802,599 – 806,403 | 634,467 – 640,965 | 714,873 – 721,128 | 732,811 – 744,448 | 692,219 – 696,564 |
| ASP.NET Core Web API (controllers) on the Rust listener | 771,081 – 777,101 | 761,968 – 772,003 | 590,165 – 595,826 | 722,775 – 730,512 | 704,162 – 706,885 | 658,022 – 667,765 |

## Problems

- ASP.NET Core Minimal API `json`: 0 non-2xx, 53 client errors; 53 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API `query`: 0 non-2xx, 73 client errors; 73 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API `body`: 0 non-2xx, 15 client errors; 15 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API `body`: 0 non-2xx, 82 client errors; 82 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Web API (controllers) on the Rust listener `body`: 0 non-2xx, 36 client errors; 36 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API, Kestrel inline `json`: 0 non-2xx, 116 client errors; 116 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API, Kestrel inline `items`: 0 non-2xx, 1027 client errors; 1027 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
- ASP.NET Core Minimal API, Kestrel inline `query`: 0 non-2xx, 19 client errors; 19 × dial tcp 127.0.0.1:5080: connectex: No connection could be made because the target machine actively refused it.
