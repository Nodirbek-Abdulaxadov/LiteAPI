# Windows: thread-pool spin limit and TLS / HTTP/2 — 2026-12-12

- **Machine:** Intel(R) Core(TM) Ultra 7 265KF (20 logical cores), Windows 11 Pro 10.0.28000, power mode Best performance
- **Build:** ef271fe, liteapi_rust 0.4.0 (ABI v5), ASP.NET Core 10.0.12, bombardier v1.2.6; app: `benchmarks/AspNetMinimal` (published by bench.py)
- **Rust listener:** sharded (Windows default; threads `liteapi-io-0`…`liteapi-io-9` seen in the running server)
- Each cell: one 8 s bombardier run after a 2 s warm-up of the same kind; server restarted per run (spin) or per server (TLS). Latency on Windows is coarse (~1 ms steps).

## Spin limit (`DOTNET_ThreadPool_UnfairSemaphoreSpinLimit`), Rust listener, `GET /json`

| Connections | Spin | Run 1 RPS | Run 2 RPS | Average RPS | p99 (ms) | 20 vs 70 |
|---:|---:|---:|---:|---:|---|---:|
| 8 | 70 | 273,840 | 274,799 | 274,320 | 0.52 / 0.52 | — |
| 8 | 20 | 216,896 | 216,058 | 216,477 | 0.53 / 0.53 | -21.1% |
| 256 | 70 | 726,479 | 752,036 | 739,258 | 2 / 1.74 | — |
| 256 | 20 | 699,476 | 723,168 | 711,322 | 1.75 / 1.74 | -3.8% |

Runs alternated 70, 20, 70, 20 (each with c = 8 then 256). No errors.

## TLS and HTTP/2, 256 connections, `GET /json`

Kestrel could not serve TLS with the app's own certificate on Windows (see below), so it ran with the same kind of
certificate (ECDSA P-256, CN=localhost, self-signed) loaded from a PFX file through configuration
(`Kestrel__Endpoints__Https__Certificate__Path`). The Rust listener used the app's certificate (`BENCH_TLS=1`) and
spin limit 20. Runs alternated Kestrel, Rust, Kestrel, Rust.

| Protocol | Kestrel RPS (run 1 / 2) | Rust RPS (run 1 / 2) | Rust vs Kestrel | Kestrel p99 | Rust p99 | Kestrel errors | Rust errors |
|---|---:|---:|---:|---|---|---|---|
| HTTP/1.1 cleartext | 786,861 / 787,853 | 702,215 / 721,428 | -9.6% | 1.84 / 1.98 | 1.75 / 1.31 | 0 | 0 |
| HTTPS, HTTP/1.1 | 717,618 / 710,775 | 699,875 / 704,405 | -1.7% | 2 / 2 | 1.77 / 1.22 | 0 | 0 |
| HTTPS, HTTP/2 (`--http2`) | 152,894 / 142,360 | 179,915 / 182,137 | +22.6% | 5.62 / 5.17 | 9.74 / 6.82 | 9,760: 6,141 × stream error: stream ID N; ENHANCE_YOUR_CALM; received from peer; 1,893 × net/http: cannot rewind body after connection loss; 978 × http2: client connection force closed via ClientConn.Close | 0 |

## Kestrel with the app's own certificate (`BENCH_TLS=1`)

Every HTTPS request failed (0 RPS over HTTP/1.1 and HTTP/2; e.g. run 1: https-h1 571,003 errors, https-h2 486,650 errors).
`benchmarks/AspNetMinimal/Program.cs` makes the certificate with `CertificateRequest.CreateSelfSigned`, whose key lives only
in memory; SChannel refuses it: `AuthenticationException: Authentication failed because the platform does not support
ephemeral keys` (`Win32Exception 0x8009030E`, SEC_E_NO_CREDENTIALS) in a standalone SslStream repro. Re-imported with
`X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable)` it works for
SslStream (TLS 1.3) and stays exportable for the Rust listener's `TlsPem.Export` (a plain re-import is not exportable).
