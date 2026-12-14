//! LiteAPI native HTTP/1.1 listener — ABI v5.
//!
//! Rust owns the sockets: tokio runtimes (I/O threads: half the logical cores
//! by default; see "Runtime layout" below) accept connections, parses HTTP/1.1 with `httparse` and
//! hands each request to the managed host as a zero-copy [`RequestView`] that
//! points straight into the connection's buffers. The managed side answers
//! **asynchronously** with [`liteapi_complete`]: no thread waits for a handler,
//! and an `await`ing handler costs nothing on the Rust side.
//!
//! ## ABI (version 5)
//! - `liteapi_abi_version() -> u32`
//! - `liteapi_start(cfg, out_server) -> i32` — binds every address in `cfg.addr`
//!   (comma-separated; port 0 picks a free port; `https://` ones speak TLS with
//!   `cfg.tls_cert_pem` / `cfg.tls_key_pem`) and starts serving, then returns a
//!   server handle. Any number of servers may run in one process.
//! - `liteapi_server_addresses(server, buf, cap) -> isize` — the bound addresses.
//! - `liteapi_complete(handle, head, head_len, body, body_len, flags) -> i32`
//! - `liteapi_begin(handle, head, head_len, flags) -> i32`, `liteapi_write(handle, data, len) -> i32`,
//!   `liteapi_end(handle, flags) -> i32` / `liteapi_end_trailers(handle, trailers, len, flags) -> i32`
//!   — a streamed (or upgraded) response; trailers go out on HTTP/2 and in a
//!   chunked HTTP/1.1 body
//! - `liteapi_consume(handle, bytes) -> i32` — credit for inbound data (`on_data`)
//! - `liteapi_stop(server, drain_timeout_ms) -> i32`
//!
//! Every `on_request(context, handle, view)` is answered either by exactly one
//! `liteapi_complete(handle, ...)`, or by `liteapi_begin`, any number of
//! `liteapi_write` and one `liteapi_end`. The view, its headers and its body
//! stay valid until `liteapi_complete` / `liteapi_begin` (the connection does
//! not touch its buffers while a request is out); after it, none of them may
//! be read. Calls for one handle must not overlap.
//!
//! The managed side writes the status line and headers (`head`, ending in an
//! empty line) and the body; Rust copies both once into the connection's
//! output buffer, adds `Connection: close` / `keep-alive` when the connection
//! state calls for it, and batches pipelined responses into one write.
//!
//! A streamed response is written to the socket as it comes (`BEGIN_FLAG_CHUNKED`:
//! Rust frames each write as one chunk and `liteapi_end` sends the last
//! chunk). `liteapi_write` returns `WRITE_WAIT` once more than
//! `STREAM_HIGH_WATER` bytes wait for the socket; the managed side then waits
//! for `on_drain(ctx)` (exactly one per `WRITE_WAIT`) before writing again.
//! `ERR_CLOSED` means the client is gone; the response must still be ended.
//!
//! `on_request` returns a context value (0: none). With a non-zero context
//! and `on_abort` set, the connection watches the client while the request
//! is out and calls `on_abort(ctx, request_id)` when it disconnects (or a
//! streamed write fails). Callbacks run on I/O threads and must not block.
//!
//! ## HTTP/2
//! Over TLS when ALPN picks `h2`, and in cleartext when a connection opens
//! with the HTTP/2 preface (prior knowledge, h2c); `CONFIG_FLAG_HTTP1_ONLY`
//! turns both off. Each stream is one request (`REQ_FLAG_HTTP2`) on the same
//! ABI: the managed side still writes an HTTP/1.1 head, which is turned into
//! HTTP/2 headers (hop-by-hop fields dropped); streamed writes go out as DATA
//! frames under HTTP/2 flow control. Upgrades do not exist on HTTP/2.
//!
//! ## Inbound streams (`on_data`, only when the config sets it)
//! - A request body larger than `body_stream_threshold`, or chunked, is not
//!   buffered: the request goes out at once with `REQ_FLAG_BODY_STREAM`, and
//!   its body follows through `on_data(ctx, request_id, data, len, flags)`,
//!   ending with `DATA_FLAG_END` (or `DATA_FLAG_ERROR`). Such a view is valid
//!   only during `on_request`.
//! - A request with `REQ_FLAG_UPGRADE` may be answered with
//!   `liteapi_begin(.., BEGIN_FLAG_UPGRADE)` (a `101` head, sent as it is).
//!   The connection then carries raw bytes both ways: in through `on_data`,
//!   out through `liteapi_write`; `liteapi_end` closes it.
//! - Flow control: at most `STREAM_WINDOW` bytes go out unacknowledged; the
//!   managed side gives credit back with `liteapi_consume(handle, n)` as it
//!   takes data in, until it completes or ends the response.
//!
//! ## Limits
//! `max_concurrent` caps requests that are *inside the managed handler* — not
//! connections. A connection that waits for a permit just waits; the accept
//! loop never stops, so the listen backlog never fills because of it.
//!
//! ## Environment variables (used when the config leaves a value at 0 / empty)
//! | Name                             | Default          | Purpose                                         |
//! | ---                              | ---              | ---                                             |
//! | `LITEAPI_RUST_ADDR`              | `127.0.0.1:6080` | Bind address                                    |
//! | `LITEAPI_RUST_WORKER_THREADS`    | cores / 2        | I/O worker threads                              |
//! | `LITEAPI_RUST_MAX_CONCURRENT`    | `0` (unlimited)  | In-flight request cap                           |
//! | `LITEAPI_RUST_MAX_BODY_BYTES`    | `0` (unlimited)  | Larger bodies get 413                           |
//! | `LITEAPI_RUST_MAX_HEADER_BYTES`  | `65536`          | Larger request line + headers get 431           |
//! | `LITEAPI_RUST_READ_TIMEOUT_SECS` | `30`             | Time to receive one request once it has started |
//! | `LITEAPI_RUST_IDLE_TIMEOUT_SECS` | `15`             | Keep-alive idle time between requests           |
//! | `LITEAPI_RUST_RUNTIME`           | Windows: `sharded`, else `shared` | Runtime layout, see below      |
//! | `LITEAPI_RUST_DIRECT_WRITE`      | Windows: `0`, else `1` | Direct writes, see below                  |
//!
//! ## Direct writes
//! A keep-alive HTTP/1.1 request on a plain socket, with nothing after it in
//! the input, goes out "direct": `liteapi_complete` writes the response to
//! the socket itself, on the calling thread, and wakes the connection only
//! when it has to (the socket did not take it all, the connection closes, or
//! the client already sent more). Otherwise the connection sleeps until the
//! client's next request, so its I/O thread wakes once per request, not
//! twice. Pipelined input, TLS, HTTP/2 and streams take the channel path.
//!
//! ## Runtime layout
//! - `shared`: one multi-thread runtime. One I/O driver serves every
//!   connection; tasks are stolen between its threads.
//! - `sharded`: one single-thread runtime per I/O thread, each with its own
//!   I/O driver. The listener runs on the first; accepted connections are
//!   dealt out round-robin and stay on their thread. On Windows, where mio
//!   emulates readiness with AFD polls behind one completion port, a single
//!   driver caps a shared runtime at a few hundred thousand requests per
//!   second; separate drivers lift that cap.

use std::ffi::c_void;
use std::io;
use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicU8, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpSocket, TcpStream};
use tokio::runtime::{Handle, Runtime};
use tokio::sync::{mpsc, oneshot, watch, Notify, OwnedSemaphorePermit, Semaphore};
use tokio::io::{AsyncRead, AsyncWrite};
use tokio_rustls::rustls;
use tokio_rustls::TlsAcceptor;

/// Bumped whenever a struct layout or a signature below changes. The managed
/// host refuses to start against a native library with a different number.
pub const ABI_VERSION: u32 = 5;

const DEFAULT_ADDR: &str = "127.0.0.1:6080";
const DEFAULT_READ_TIMEOUT: Duration = Duration::from_secs(30);
const DEFAULT_IDLE_TIMEOUT: Duration = Duration::from_secs(15);
const DEFAULT_MAX_HEADER_BYTES: usize = 64 * 1024;
const DEFAULT_BACKLOG: u32 = 4096;
const MAX_HEADERS: usize = 128;
const READ_CHUNK: usize = 16 * 1024;
/// Pipelined responses are batched; past this much pending output it is flushed.
const FLUSH_THRESHOLD: usize = 64 * 1024;
/// Buffers that grew past this (a big body / response) are shrunk back afterwards.
const RETAIN_LIMIT: usize = 1024 * 1024;
const MAX_CHUNK_LINE: usize = 4 * 1024;
/// Read-ahead room while a direct-write request is out (a next request usually fits).
const SPILL_CHUNK: usize = 4 * 1024;
/// A streamed response past this much unsent output makes `liteapi_write` return `WRITE_WAIT`.
const STREAM_HIGH_WATER: usize = 256 * 1024;
/// ... and `on_drain` comes once it is back under this.
const STREAM_LOW_WATER: usize = 64 * 1024;
/// Inbound bytes (`on_data`) handed over before credit must come back.
const STREAM_WINDOW: usize = 256 * 1024;
/// Request bodies larger than this stream when `on_data` is set.
const DEFAULT_BODY_STREAM_THRESHOLD: u64 = 256 * 1024;

/// `RequestView::flags`
pub const REQ_FLAG_KEEP_ALIVE: u32 = 1;
pub const REQ_FLAG_HTTP10: u32 = 2;
/// `Connection: upgrade` with an `Upgrade` header.
pub const REQ_FLAG_UPGRADE: u32 = 4;
/// The body is not in the view: it comes through `on_data`. The view is valid only during `on_request`.
pub const REQ_FLAG_BODY_STREAM: u32 = 8;
/// The connection is TLS (an `https://` address).
pub const REQ_FLAG_TLS: u32 = 16;
/// The request is an HTTP/2 stream.
pub const REQ_FLAG_HTTP2: u32 = 32;
/// `liteapi_complete` / `liteapi_begin` / `liteapi_end` flags: close the connection afterwards.
pub const COMPLETE_FLAG_CLOSE: u32 = 1;
/// `liteapi_complete` / `liteapi_end`: drop the connection without sending (the rest of) this response.
pub const COMPLETE_FLAG_ABORT: u32 = 2;
/// `liteapi_begin`: frame each write as an HTTP/1.1 chunk (the head says `Transfer-Encoding: chunked`).
pub const BEGIN_FLAG_CHUNKED: u32 = 4;
/// `liteapi_begin`: the head is a `101 Switching Protocols`; afterwards the connection is a raw byte stream.
pub const BEGIN_FLAG_UPGRADE: u32 = 8;

/// `on_data` flags: the stream ended (`len` may be 0) / broke (client gone, malformed or too large).
pub const DATA_FLAG_END: u32 = 1;
pub const DATA_FLAG_ERROR: u32 = 2;

/// `ListenerConfig::flags`: print nothing on start.
pub const CONFIG_FLAG_QUIET: u32 = 1;
/// `ListenerConfig::flags`: no HTTP/2 (neither ALPN `h2` nor h2c).
pub const CONFIG_FLAG_HTTP1_ONLY: u32 = 2;

/// `liteapi_write`: accepted, but wait for `on_drain` before writing again.
pub const WRITE_WAIT: i32 = 1;

pub const OK: i32 = 0;
pub const ERR_ARGS: i32 = -1;
pub const ERR_ABI: i32 = -2;
pub const ERR_RUNNING: i32 = -3;
pub const ERR_RUNTIME: i32 = -4;
pub const ERR_BIND: i32 = -5;
pub const ERR_NOT_RUNNING: i32 = -6;
/// The client is gone (a streamed write failed or the connection closed).
pub const ERR_CLOSED: i32 = -7;
/// Out of order: `liteapi_write`/`liteapi_end` before `liteapi_begin`, or `liteapi_begin` twice.
pub const ERR_STATE: i32 = -8;
/// An `https://` address without a usable certificate and key.
pub const ERR_TLS: i32 = -9;

// ── FFI types ───────────────────────────────────────────────────────────────

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Slice {
    pub ptr: *const u8,
    pub len: usize,
}

impl Slice {
    const EMPTY: Slice = Slice { ptr: std::ptr::null(), len: 0 };

    fn of(bytes: &[u8]) -> Slice {
        Slice { ptr: bytes.as_ptr(), len: bytes.len() }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct HeaderView {
    pub name: Slice,
    pub value: Slice,
}

/// One request, as the managed side sees it. Everything points into memory
/// the connection owns and keeps still until `liteapi_complete`.
#[repr(C)]
pub struct RequestView {
    pub method: Slice,
    /// The request target as sent: path plus `?query`, not decoded.
    pub target: Slice,
    pub headers: *const HeaderView,
    pub header_count: usize,
    pub body: Slice,
    pub remote_ip: Slice,
    pub flags: u32,
    pub remote_port: u32,
    pub local_ip: Slice,
    pub local_port: u32,
    /// Unique per connection in this process.
    pub connection_id: u64,
    /// Unique per request in this process; passed back in `on_abort`.
    pub request_id: u64,
}

/// Listener settings. `size` must be at least `size_of::<ListenerConfig>()`;
/// zero or empty fields fall back to the environment, then to the defaults.
#[repr(C)]
pub struct ListenerConfig {
    pub size: u32,
    pub abi_version: u32,
    /// One address or several, comma-separated (`127.0.0.1:5000,[::1]:5000`).
    pub addr: Slice,
    pub worker_threads: u32,
    pub max_concurrent: u32,
    pub max_body_bytes: u64,
    pub max_header_bytes: u32,
    pub read_timeout_ms: u32,
    pub idle_timeout_ms: u32,
    pub backlog: u32,
    /// `CONFIG_FLAG_*`.
    pub flags: u32,
    /// Bodies larger than this (and chunked ones) stream through `on_data`, when set. 0: 256 KiB.
    pub body_stream_threshold: u64,
    /// Passed back as the first argument of every `on_request`.
    pub context: usize,
    pub on_request: Option<OnRequest>,
    /// Optional: the client of a request with a non-zero context went away.
    pub on_abort: Option<OnAbort>,
    /// Optional: a streamed response that got `WRITE_WAIT` may write again.
    pub on_drain: Option<OnDrain>,
    /// Optional: inbound bytes of a streamed body or an upgraded connection.
    pub on_data: Option<OnData>,
    /// PEM certificate chain (leaf first) and private key for `https://` addresses.
    pub tls_cert_pem: Slice,
    pub tls_key_pem: Slice,
}

/// Returns a context value for `on_abort` / `on_drain` / `on_data` (0: none).
pub type OnRequest = unsafe extern "C" fn(context: usize, handle: *mut c_void, view: *const RequestView) -> usize;
pub type OnAbort = unsafe extern "C" fn(ctx: usize, request_id: u64);
pub type OnDrain = unsafe extern "C" fn(ctx: usize);
pub type OnData = unsafe extern "C" fn(ctx: usize, request_id: u64, data: *const u8, len: usize, flags: u32);

// ── Settings ────────────────────────────────────────────────────────────────

/// How the I/O threads are organised; see "Runtime layout".
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum RuntimeMode {
    Shared,
    Sharded,
}

impl RuntimeMode {
    fn resolve() -> RuntimeMode {
        match std::env::var("LITEAPI_RUST_RUNTIME").ok().as_deref().map(str::trim) {
            Some(v) if v.eq_ignore_ascii_case("shared") => RuntimeMode::Shared,
            Some(v) if v.eq_ignore_ascii_case("sharded") => RuntimeMode::Sharded,
            _ => DEFAULT_RUNTIME_MODE,
        }
    }

    fn name(self) -> &'static str {
        match self {
            RuntimeMode::Shared => "shared",
            RuntimeMode::Sharded => "sharded",
        }
    }
}

/// Windows: separate drivers (one shared driver caps throughput there). Elsewhere one
/// shared runtime: on Linux, sharded measured ~35% more requests per second at
/// saturation but a ~50% higher p99 (no work stealing), so it is opt-in.
#[cfg(windows)]
const DEFAULT_RUNTIME_MODE: RuntimeMode = RuntimeMode::Sharded;
#[cfg(not(windows))]
const DEFAULT_RUNTIME_MODE: RuntimeMode = RuntimeMode::Shared;

/// Direct writes: on Linux they cut CPU per request by a quarter; on Windows
/// (mio's AFD readiness emulation) a 4-vCPU runner measured them 13–20%
/// slower for ASP.NET Core on the listener, so they are opt-in there.
const DEFAULT_DIRECT_WRITE: bool = cfg!(not(windows));

#[derive(Clone)]
struct Settings {
    addr: String,
    worker_threads: usize,
    mode: RuntimeMode,
    body_stream_threshold: u64,
    quiet: bool,
    http2: bool,
    /// `liteapi_complete` writes a keep-alive response to the socket itself
    /// (see "Direct writes"); `LITEAPI_RUST_DIRECT_WRITE` overrides the default.
    direct_write: bool,
    max_concurrent: usize,
    max_body_bytes: u64,
    max_header_bytes: usize,
    read_timeout: Duration,
    idle_timeout: Duration,
    backlog: u32,
}

fn env_u64(name: &str) -> Option<u64> {
    std::env::var(name).ok().and_then(|v| v.trim().parse().ok())
}

fn pick(from_cfg: u64, env: &str, default: u64) -> u64 {
    if from_cfg != 0 {
        from_cfg
    } else {
        env_u64(env).unwrap_or(default)
    }
}

fn pick_duration(from_cfg_ms: u64, env_secs: &str, default: Duration) -> Duration {
    if from_cfg_ms != 0 {
        Duration::from_millis(from_cfg_ms)
    } else {
        env_u64(env_secs).map(Duration::from_secs).unwrap_or(default)
    }
}

impl Settings {
    unsafe fn resolve(cfg: *const ListenerConfig) -> Result<Settings, i32> {
        let cfg = if cfg.is_null() { None } else { Some(&*cfg) };
        if let Some(c) = cfg {
            if (c.size as usize) < std::mem::size_of::<ListenerConfig>() || c.abi_version != ABI_VERSION {
                eprintln!(
                    "liteapi_start: config ABI mismatch (native v{ABI_VERSION}, {} bytes; managed v{}, {} bytes)",
                    std::mem::size_of::<ListenerConfig>(),
                    c.abi_version,
                    c.size
                );
                return Err(ERR_ABI);
            }
        }

        let addr = match cfg {
            Some(c) if !c.addr.ptr.is_null() && c.addr.len > 0 => {
                String::from_utf8_lossy(std::slice::from_raw_parts(c.addr.ptr, c.addr.len)).into_owned()
            }
            _ => std::env::var("LITEAPI_RUST_ADDR").unwrap_or_else(|_| DEFAULT_ADDR.to_string()),
        };
        // Half the cores: handlers run on .NET thread-pool threads (one per
        // core), so a full set of I/O threads as well only oversubscribes the
        // CPU. Measured on 20 cores: half beat both all and a quarter.
        let io_threads = (std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4) as u64 / 2).max(1);

        Ok(Settings {
            addr,
            worker_threads: pick(cfg.map_or(0, |c| c.worker_threads as u64), "LITEAPI_RUST_WORKER_THREADS", io_threads).max(1)
                as usize,
            mode: RuntimeMode::resolve(),
            body_stream_threshold: match cfg.map_or(0, |c| c.body_stream_threshold) {
                0 => DEFAULT_BODY_STREAM_THRESHOLD,
                t => t,
            },
            quiet: cfg.is_some_and(|c| (c.flags & CONFIG_FLAG_QUIET) != 0),
            http2: !cfg.is_some_and(|c| (c.flags & CONFIG_FLAG_HTTP1_ONLY) != 0),
            direct_write: match std::env::var("LITEAPI_RUST_DIRECT_WRITE").ok().as_deref().map(str::trim) {
                Some("0") | Some("false") | Some("off") => false,
                Some("1") | Some("true") | Some("on") => true,
                _ => DEFAULT_DIRECT_WRITE,
            },
            max_concurrent: pick(cfg.map_or(0, |c| c.max_concurrent as u64), "LITEAPI_RUST_MAX_CONCURRENT", 0) as usize,
            max_body_bytes: pick(cfg.map_or(0, |c| c.max_body_bytes), "LITEAPI_RUST_MAX_BODY_BYTES", 0),
            max_header_bytes: pick(
                cfg.map_or(0, |c| c.max_header_bytes as u64),
                "LITEAPI_RUST_MAX_HEADER_BYTES",
                DEFAULT_MAX_HEADER_BYTES as u64,
            ) as usize,
            read_timeout: pick_duration(
                cfg.map_or(0, |c| c.read_timeout_ms as u64),
                "LITEAPI_RUST_READ_TIMEOUT_SECS",
                DEFAULT_READ_TIMEOUT,
            ),
            idle_timeout: pick_duration(
                cfg.map_or(0, |c| c.idle_timeout_ms as u64),
                "LITEAPI_RUST_IDLE_TIMEOUT_SECS",
                DEFAULT_IDLE_TIMEOUT,
            ),
            backlog: match cfg.map_or(0, |c| c.backlog) {
                0 => DEFAULT_BACKLOG,
                b => b,
            },
        })
    }
}

// ── Server state ────────────────────────────────────────────────────────────

struct Shared {
    context: usize,
    on_request: OnRequest,
    on_abort: Option<OnAbort>,
    on_drain: Option<OnDrain>,
    on_data: Option<OnData>,
    next_connection_id: AtomicU64,
    s: Settings,
    limiter: Option<Arc<Semaphore>>,
    shutdown: watch::Receiver<bool>,
    stopping: AtomicBool,
    /// Open connections.
    connections: AtomicUsize,
    /// Requests handed to the managed side and not completed yet. While this
    /// is non-zero the runtime (and the buffers the views point into) must
    /// stay alive.
    pending: AtomicUsize,
}

/// What `liteapi_start` hands out as the server handle.
struct Server {
    io: Io,
    shutdown_tx: watch::Sender<bool>,
    shared: Arc<Shared>,
    /// The bound addresses, comma-separated.
    addresses: String,
}

/// The runtimes that drive the connections.
enum Io {
    Shared(Runtime),
    Sharded(Vec<Shard>),
}

/// A single-thread runtime driven by its own OS thread until `stop` fires.
struct Shard {
    handle: Handle,
    stop: Option<oneshot::Sender<()>>,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl Io {
    fn start(mode: RuntimeMode, threads: usize) -> io::Result<Io> {
        match mode {
            RuntimeMode::Shared => tokio::runtime::Builder::new_multi_thread()
                .worker_threads(threads)
                .thread_name("liteapi-io")
                .enable_io()
                .enable_time()
                .build()
                .map(Io::Shared),
            RuntimeMode::Sharded => {
                let mut shards = Vec::with_capacity(threads);
                for i in 0..threads {
                    // On failure the shards started so far stop when their
                    // `stop` senders drop with the vector.
                    shards.push(Shard::start(i)?);
                }
                Ok(Io::Sharded(shards))
            }
        }
    }

    /// Where the listener lives.
    fn first(&self) -> Handle {
        match self {
            Io::Shared(rt) => rt.handle().clone(),
            Io::Sharded(shards) => shards[0].handle.clone(),
        }
    }

    /// The runtimes accepted connections are dealt to (none: spawn where accepted).
    fn dealer(&self) -> Option<Vec<Handle>> {
        match self {
            Io::Shared(_) => None,
            Io::Sharded(shards) if shards.len() > 1 => Some(shards.iter().map(|s| s.handle.clone()).collect()),
            Io::Sharded(_) => None,
        }
    }

    fn shutdown(self) {
        match self {
            Io::Shared(rt) => rt.shutdown_timeout(Duration::from_millis(250)),
            Io::Sharded(mut shards) => {
                for shard in &mut shards {
                    if let Some(stop) = shard.stop.take() {
                        let _ = stop.send(());
                    }
                }
                for shard in &mut shards {
                    if let Some(thread) = shard.thread.take() {
                        let _ = thread.join();
                    }
                }
            }
        }
    }
}

impl Shard {
    fn start(index: usize) -> io::Result<Shard> {
        let (ready_tx, ready_rx) = std::sync::mpsc::channel::<io::Result<Handle>>();
        let (stop_tx, stop_rx) = oneshot::channel::<()>();
        let thread = std::thread::Builder::new().name(format!("liteapi-io-{index}")).spawn(move || {
            let rt = match tokio::runtime::Builder::new_current_thread().enable_io().enable_time().build() {
                Ok(rt) => rt,
                Err(err) => {
                    let _ = ready_tx.send(Err(err));
                    return;
                }
            };
            let _ = ready_tx.send(Ok(rt.handle().clone()));
            // Drives this runtime's tasks and I/O until told to stop (or the
            // sender is dropped).
            rt.block_on(async {
                let _ = stop_rx.await;
            });
            rt.shutdown_timeout(Duration::from_millis(250));
        })?;
        let handle = ready_rx
            .recv()
            .map_err(|_| io::Error::new(io::ErrorKind::Other, "I/O thread exited before starting"))??;
        Ok(Shard { handle, stop: Some(stop_tx), thread: Some(thread) })
    }
}

struct ConnGuard(Arc<Shared>);

impl Drop for ConnGuard {
    fn drop(&mut self) {
        self.0.connections.fetch_sub(1, Ordering::AcqRel);
    }
}

/// What travels to the managed side as the request handle, and back.
struct Pending {
    tx: mpsc::UnboundedSender<Frame>,
    /// The connection's output buffer, lent for the response to be appended.
    out: Vec<u8>,
    keep_alive: bool,
    http10: bool,
    shared: Arc<Shared>,
    ctl: Arc<StreamCtl>,
    /// Set by `liteapi_begin`.
    stream: Option<Streaming>,
    /// An HTTP/2 stream: no `Connection` headers, no chunk framing.
    h2: bool,
    /// Direct write (see "Direct writes"): the socket `liteapi_complete` writes to.
    direct: Option<RawSock>,
    _permit: Option<OwnedSemaphorePermit>,
}

struct Streaming {
    chunked: bool,
    close: bool,
}

/// From the managed side to the connection, in order.
enum Frame {
    /// Streamed bytes, written to the socket as they arrive.
    Data(Vec<u8>),
    /// A `101` head: written, then the connection carries raw bytes both ways.
    Upgrade(Vec<u8>),
    /// The response is complete: append `out` and go on (or close).
    /// `trailers`: `name: value\r\n` lines (HTTP/2, or a chunked HTTP/1.1 body).
    Done { out: Vec<u8>, close: bool, trailers: Vec<u8>, abort: bool },
}

/// Per connection, shared with the managed side while a response streams.
struct StreamCtl {
    /// Streamed bytes not written to the socket yet.
    queued: AtomicUsize,
    /// `liteapi_write` returned `WRITE_WAIT`; the connection owes an `on_drain`.
    waiting: AtomicBool,
    /// A write to the client failed: further writes are refused.
    closed: AtomicBool,
    /// Inbound bytes the managed side may still take (`on_data`).
    credit: AtomicUsize,
    /// `liteapi_consume` gave credit back.
    credit_notify: Notify,
    /// Direct write handshake: `D_*`.
    direct: AtomicU8,
    /// A direct-write response's `Frame::Done` (what the socket did not take), at `D_DONE`.
    done: Mutex<Option<Frame>>,
    /// The connection is wanted: the response is done (and needs it) or went streaming.
    done_notify: Notify,
}

impl StreamCtl {
    fn new() -> StreamCtl {
        StreamCtl {
            queued: AtomicUsize::new(0),
            waiting: AtomicBool::new(false),
            closed: AtomicBool::new(false),
            credit: AtomicUsize::new(0),
            credit_notify: Notify::new(),
            direct: AtomicU8::new(D_OFF),
            done: Mutex::new(None),
            done_notify: Notify::new(),
        }
    }
}

// Direct writes. A keep-alive HTTP/1.1 request on a plain socket with nothing
// after it in the input goes out "direct": `liteapi_complete` writes the
// response to the socket on the calling thread, and the connection does not
// wait for it. It waits for the client's next bytes instead, which come only
// after the response anyway, so the I/O thread is woken once per request
// instead of twice. The connection reads ahead into `spill` meanwhile (never
// into the buffer the view points into).
/// The response comes through the channel (not direct, or it went streaming).
const D_OFF: u8 = 0;
/// The connection is not waiting for the response: `liteapi_complete` leaves it asleep.
const D_ARMED: u8 = 1;
/// The connection waits for the response: `liteapi_complete` wakes it.
const D_LISTENING: u8 = 2;
/// Completed: the frame is in `StreamCtl::done`.
const D_DONE: u8 = 3;

#[cfg(unix)]
type RawSock = std::os::fd::RawFd;
#[cfg(windows)]
type RawSock = std::os::windows::io::RawSocket;

fn raw_sock(stream: &TcpStream) -> RawSock {
    #[cfg(unix)]
    {
        use std::os::fd::AsRawFd;
        stream.as_raw_fd()
    }
    #[cfg(windows)]
    {
        use std::os::windows::io::AsRawSocket;
        stream.as_raw_socket()
    }
}

/// Writes as much of `buf` as the (non-blocking) socket takes now and returns
/// how much that was. The connection owns the socket and keeps it open until
/// it has seen the response done.
fn send_now(sock: RawSock, buf: &[u8]) -> io::Result<usize> {
    use std::io::Write;
    // Borrowed, never closed here. std's send passes MSG_NOSIGNAL where it exists.
    #[cfg(unix)]
    let s = std::mem::ManuallyDrop::new(unsafe { <std::net::TcpStream as std::os::fd::FromRawFd>::from_raw_fd(sock) });
    #[cfg(windows)]
    let s = std::mem::ManuallyDrop::new(unsafe {
        <std::net::TcpStream as std::os::windows::io::FromRawSocket>::from_raw_socket(sock)
    });
    let mut written = 0;
    while written < buf.len() {
        match (&*s).write(&buf[written..]) {
            Ok(0) => return Err(io::ErrorKind::WriteZero.into()),
            Ok(n) => written += n,
            Err(e) if e.kind() == io::ErrorKind::WouldBlock => break,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            Err(e) => return Err(e),
        }
    }
    Ok(written)
}

/// Per-connection memory the view points into. Boxed so its address never
/// moves while a request is out; raw pointers make it `!Send`, but only the
/// task that owns the connection ever touches it.
struct Scratch {
    view: RequestView,
    headers: Vec<HeaderView>,
}

unsafe impl Send for Scratch {}

// ── Exports ─────────────────────────────────────────────────────────────────

#[no_mangle]
pub extern "C" fn liteapi_abi_version() -> u32 {
    ABI_VERSION
}

/// Binds every address in `cfg.addr` and starts serving on new runtimes,
/// then stores the server handle in `*out_server`.
///
/// # Safety
/// `cfg` points to a valid `ListenerConfig` whose callbacks stay callable
/// until `liteapi_stop` returns; `out_server` is writable.
#[no_mangle]
pub unsafe extern "C" fn liteapi_start(cfg: *const ListenerConfig, out_server: *mut *mut c_void) -> i32 {
    if cfg.is_null() || out_server.is_null() {
        return ERR_ARGS;
    }
    let settings = match Settings::resolve(cfg) {
        Ok(s) => s,
        Err(code) => return code,
    };
    let c = &*cfg;
    let Some(on_request) = c.on_request else {
        eprintln!("liteapi_start: on_request callback is null");
        return ERR_ARGS;
    };

    let io = match Io::start(settings.mode, settings.worker_threads) {
        Ok(io) => io,
        Err(err) => {
            eprintln!("liteapi_start: failed to build the I/O runtime: {err}");
            return ERR_RUNTIME;
        }
    };

    let addrs: Vec<(&str, bool)> = settings
        .addr
        .split(',')
        .map(str::trim)
        .filter(|a| !a.is_empty())
        .map(|a| match a.strip_prefix("https://") {
            Some(rest) => (rest, true),
            None => (a, false),
        })
        .collect();
    let acceptor = if addrs.iter().any(|(_, tls)| *tls) {
        match tls_config(bytes(c.tls_cert_pem.ptr, c.tls_cert_pem.len), bytes(c.tls_key_pem.ptr, c.tls_key_pem.len), settings.http2) {
            Ok(cfg) => Some(TlsAcceptor::from(cfg)),
            Err(err) => {
                eprintln!("liteapi_start: TLS: {err}");
                io.shutdown();
                return ERR_TLS;
            }
        }
    } else {
        None
    };

    // Bound inside the first runtime: the listeners register with its driver.
    let first = io.first();
    let mut listeners = Vec::new();
    let mut bound = Vec::new();
    for (raw, tls) in addrs {
        match first.block_on(bind(raw, settings.backlog)) {
            Ok(listener) => {
                let local = listener.local_addr().map(|a| a.to_string()).unwrap_or_else(|_| raw.to_string());
                bound.push(if tls { format!("https://{local}") } else { local });
                listeners.push((listener, if tls { acceptor.clone() } else { None }));
            }
            Err(err) => {
                eprintln!("liteapi_start: failed to bind {raw}: {err}");
                drop(listeners);
                io.shutdown();
                return ERR_BIND;
            }
        }
    }
    if listeners.is_empty() {
        eprintln!("liteapi_start: no address to bind");
        io.shutdown();
        return ERR_ARGS;
    }

    let (shutdown_tx, shutdown_rx) = watch::channel(false);
    let limiter = (settings.max_concurrent > 0).then(|| Arc::new(Semaphore::new(settings.max_concurrent)));
    let workers = settings.worker_threads;
    let mode = settings.mode;
    let quiet = settings.quiet;
    let shared = Arc::new(Shared {
        context: c.context,
        on_request,
        on_abort: c.on_abort,
        on_drain: c.on_drain,
        on_data: c.on_data,
        next_connection_id: AtomicU64::new(0),
        s: settings,
        limiter,
        shutdown: shutdown_rx,
        stopping: AtomicBool::new(false),
        connections: AtomicUsize::new(0),
        pending: AtomicUsize::new(0),
    });

    let dealer = io.dealer();
    for (listener, tls) in listeners {
        first.spawn(accept_loop(listener, shared.clone(), dealer.clone(), tls));
    }
    let addresses = bound.join(",");
    if !quiet {
        println!("LiteAPI.rs(v5) running on: {addresses} ({workers} I/O threads, {})", mode.name());
    }

    *out_server = Box::into_raw(Box::new(Server { io, shutdown_tx, shared, addresses })) as *mut c_void;
    OK
}

/// Writes the bound addresses (`ip:port`, `https://ip:port` for TLS ones,
/// comma-separated) into `buf` (up
/// to `cap` bytes) and returns their full length.
///
/// # Safety
/// `server` comes from `liteapi_start` and is not stopped; `buf` has `cap` writable bytes.
#[no_mangle]
pub unsafe extern "C" fn liteapi_server_addresses(server: *mut c_void, buf: *mut u8, cap: usize) -> isize {
    if server.is_null() {
        return ERR_ARGS as isize;
    }
    let text = (*(server as *const Server)).addresses.as_bytes();
    if !buf.is_null() {
        std::ptr::copy_nonoverlapping(text.as_ptr(), buf, text.len().min(cap));
    }
    text.len() as isize
}

/// Answers a request handed out by `on_request`. `head` is the status line
/// and headers ending in an empty line; `body` follows it. Both are copied
/// before this returns. On a streamed response (after `liteapi_begin`) this
/// is `liteapi_end`.
///
/// # Safety
/// `handle` comes from `on_request` and is completed exactly once;
/// `head`/`body` point to `head_len`/`body_len` readable bytes (or are null
/// with length 0).
#[no_mangle]
pub unsafe extern "C" fn liteapi_complete(
    handle: *mut c_void,
    head: *const u8,
    head_len: usize,
    body: *const u8,
    body_len: usize,
    flags: u32,
) -> i32 {
    if handle.is_null() {
        return ERR_ARGS;
    }
    if (*(handle as *const Pending)).stream.is_some() {
        return liteapi_end(handle, flags);
    }
    let p = *Box::from_raw(handle as *mut Pending);
    let abort = (flags & COMPLETE_FLAG_ABORT) != 0;
    let mut close = abort || !p.keep_alive || (flags & COMPLETE_FLAG_CLOSE) != 0 || p.shared.stopping.load(Ordering::Acquire);

    let mut out = p.out;
    if !abort {
        let head = bytes(head, head_len);
        let body = bytes(body, body_len);
        out.reserve(head.len() + body.len() + 32);
        if p.h2 {
            out.extend_from_slice(head);
        } else {
            push_head(&mut out, head, close, p.http10);
        }
        out.extend_from_slice(body);
    }

    let Some(sock) = p.direct else {
        // Count down before waking the connection: once this is visible the
        // managed side has stopped reading the view.
        p.shared.pending.fetch_sub(1, Ordering::AcqRel);
        let _ = p.tx.send(Frame::Done { out, close, trailers: Vec::new(), abort });
        return OK;
    };

    // Direct: write it here. What the socket does not take now (and a
    // closing connection) is left to the connection, which is woken for it.
    if !abort && !out.is_empty() {
        match send_now(sock, &out) {
            Ok(n) if n == out.len() => out.clear(),
            Ok(n) => {
                out.drain(..n);
            }
            Err(_) => {
                out.clear();
                close = true;
            }
        }
    }
    let quiet = !close && out.is_empty();
    // After the write: the socket stays open while this is non-zero.
    p.shared.pending.fetch_sub(1, Ordering::AcqRel);
    *p.ctl.done.lock().unwrap_or_else(|e| e.into_inner()) = Some(Frame::Done { out, close, trailers: Vec::new(), abort });
    if p.ctl.direct.swap(D_DONE, Ordering::AcqRel) != D_ARMED || !quiet {
        p.ctl.done_notify.notify_one();
    }
    OK
}

/// Starts a streamed response: `head` goes out now (behind any pipelined
/// responses before it). With `BEGIN_FLAG_CHUNKED` each `liteapi_write` is sent
/// as one chunk; otherwise as it is (the head carries `Content-Length`, or
/// `COMPLETE_FLAG_CLOSE` ends the body by closing). With `BEGIN_FLAG_UPGRADE`
/// the head (a `101`) is sent as it is and the connection becomes a raw byte
/// stream; `liteapi_end` closes it. The view is released.
///
/// # Safety
/// As `liteapi_complete`; the handle stays valid until `liteapi_end`.
#[no_mangle]
pub unsafe extern "C" fn liteapi_begin(handle: *mut c_void, head: *const u8, head_len: usize, flags: u32) -> i32 {
    if handle.is_null() {
        return ERR_ARGS;
    }
    let p = &mut *(handle as *mut Pending);
    if p.stream.is_some() {
        return ERR_STATE;
    }
    let upgrade = (flags & BEGIN_FLAG_UPGRADE) != 0;
    if upgrade && p.h2 {
        return ERR_STATE;
    }
    if p.direct.take().is_some() {
        // Streaming goes through the channel: have the connection listen to it.
        p.ctl.direct.store(D_OFF, Ordering::Release);
        p.ctl.done_notify.notify_one();
    }
    let close = upgrade || !p.keep_alive || (flags & COMPLETE_FLAG_CLOSE) != 0 || p.shared.stopping.load(Ordering::Acquire);
    p.stream = Some(Streaming { chunked: !upgrade && !p.h2 && (flags & BEGIN_FLAG_CHUNKED) != 0, close });
    let mut out = std::mem::take(&mut p.out);
    if upgrade || p.h2 {
        // Its own `Connection: Upgrade` stays as the managed side wrote it.
        out.extend_from_slice(bytes(head, head_len));
    } else {
        push_head(&mut out, bytes(head, head_len), close, p.http10);
    }
    queue(p, out, upgrade)
}

/// Gives back `bytes` of inbound credit: the managed side took that much
/// `on_data` input off its buffer. Valid until the response is completed
/// or ended.
///
/// # Safety
/// `handle` comes from `on_request` and is not completed or ended yet.
#[no_mangle]
pub unsafe extern "C" fn liteapi_consume(handle: *mut c_void, bytes: usize) -> i32 {
    if handle.is_null() {
        return ERR_ARGS;
    }
    let p = &*(handle as *const Pending);
    p.ctl.credit.fetch_add(bytes, Ordering::AcqRel);
    p.ctl.credit_notify.notify_one();
    OK
}

/// Sends part of a streamed response. Returns `OK`, `WRITE_WAIT` (wait for
/// `on_drain` before the next write) or `ERR_CLOSED` (the client is gone).
///
/// # Safety
/// `handle` is between `liteapi_begin` and `liteapi_end`; `data` points to
/// `len` readable bytes (or is null with length 0). Copied before returning.
#[no_mangle]
pub unsafe extern "C" fn liteapi_write(handle: *mut c_void, data: *const u8, len: usize) -> i32 {
    if handle.is_null() {
        return ERR_ARGS;
    }
    let p = &*(handle as *const Pending);
    let Some(st) = &p.stream else {
        return ERR_STATE;
    };
    let data = bytes(data, len);
    if data.is_empty() {
        return OK;
    }
    let frame = if st.chunked {
        let mut v = Vec::with_capacity(data.len() + 20);
        v.extend_from_slice(format!("{:X}\r\n", data.len()).as_bytes());
        v.extend_from_slice(data);
        v.extend_from_slice(b"\r\n");
        v
    } else {
        data.to_vec()
    };
    queue(p, frame, false)
}

/// Ends a streamed response (chunked: sends the last chunk) and releases the
/// handle. `COMPLETE_FLAG_ABORT` drops the connection instead.
///
/// # Safety
/// `handle` is after `liteapi_begin`; it is invalid once this returns.
#[no_mangle]
pub unsafe extern "C" fn liteapi_end(handle: *mut c_void, flags: u32) -> i32 {
    liteapi_end_trailers(handle, std::ptr::null(), 0, flags)
}

/// `liteapi_end` with trailer fields (`name: value\r\n` lines): sent as
/// HTTP/2 trailers, or in the last chunk of a chunked HTTP/1.1 body;
/// dropped otherwise.
///
/// # Safety
/// As `liteapi_end`; `trailers` points to `len` readable bytes (or is null with length 0).
#[no_mangle]
pub unsafe extern "C" fn liteapi_end_trailers(handle: *mut c_void, trailers: *const u8, len: usize, flags: u32) -> i32 {
    if handle.is_null() {
        return ERR_ARGS;
    }
    if (*(handle as *const Pending)).stream.is_none() {
        return ERR_STATE;
    }
    let p = *Box::from_raw(handle as *mut Pending);
    let st = p.stream.unwrap_or(Streaming { chunked: false, close: true });
    let abort = (flags & COMPLETE_FLAG_ABORT) != 0;
    let close = abort
        || st.close
        || (flags & COMPLETE_FLAG_CLOSE) != 0
        || p.ctl.closed.load(Ordering::Acquire)
        || p.shared.stopping.load(Ordering::Acquire);
    let trailers = bytes(trailers, len);
    let (tail, trailers) = if abort {
        (Vec::new(), Vec::new())
    } else if p.h2 {
        (Vec::new(), trailers.to_vec())
    } else if st.chunked {
        let mut tail = b"0\r\n".to_vec();
        tail.extend_from_slice(trailers);
        tail.extend_from_slice(b"\r\n");
        (tail, Vec::new())
    } else {
        (Vec::new(), Vec::new())
    };
    p.shared.pending.fetch_sub(1, Ordering::AcqRel);
    let _ = p.tx.send(Frame::Done { out: tail, close, trailers, abort });
    OK
}

/// Hands streamed bytes to the connection; see `liteapi_write` for the result.
fn queue(p: &Pending, data: Vec<u8>, upgrade: bool) -> i32 {
    let ctl = &p.ctl;
    if ctl.closed.load(Ordering::Acquire) {
        return ERR_CLOSED;
    }
    let n = data.len();
    let queued = ctl.queued.fetch_add(n, Ordering::SeqCst) + n;
    let frame = if upgrade { Frame::Upgrade(data) } else { Frame::Data(data) };
    if p.tx.send(frame).is_err() {
        ctl.closed.store(true, Ordering::Release);
        return ERR_CLOSED;
    }
    if queued <= STREAM_HIGH_WATER {
        return OK;
    }
    ctl.waiting.store(true, Ordering::SeqCst);
    // The connection may have drained (or failed) between the add and the
    // flag. Taking the flag back means no on_drain will come; if the
    // connection took it first, its on_drain is on the way.
    let drained = ctl.queued.load(Ordering::SeqCst) <= STREAM_LOW_WATER;
    let closed = ctl.closed.load(Ordering::SeqCst);
    if (drained || closed) && ctl.waiting.swap(false, Ordering::SeqCst) {
        return if closed { ERR_CLOSED } else { OK };
    }
    WRITE_WAIT
}

fn push_head(out: &mut Vec<u8>, head: &[u8], close: bool, http10: bool) {
    let connection_header: Option<&[u8]> = if close && !http10 {
        Some(b"Connection: close\r\n")
    } else if !close && http10 {
        Some(b"Connection: keep-alive\r\n")
    } else {
        None
    };

    match connection_header {
        Some(extra) if head.ends_with(b"\r\n\r\n") => {
            out.extend_from_slice(&head[..head.len() - 2]);
            out.extend_from_slice(extra);
            out.extend_from_slice(b"\r\n");
        }
        _ => out.extend_from_slice(head),
    }
}

/// Stops accepting, lets open requests finish for up to `drain_timeout_ms`,
/// then shuts the server's runtimes down. Blocks the calling thread while it
/// drains. The handle is invalid afterwards.
///
/// # Safety
/// `server` comes from `liteapi_start` and is stopped once.
#[no_mangle]
pub unsafe extern "C" fn liteapi_stop(server: *mut c_void, drain_timeout_ms: u32) -> i32 {
    if server.is_null() {
        return ERR_NOT_RUNNING;
    }
    let server = *Box::from_raw(server as *mut Server);

    server.shared.stopping.store(true, Ordering::Release);
    let _ = server.shutdown_tx.send(true);

    let drain = Duration::from_millis(drain_timeout_ms as u64);
    let finish = move || {
        let deadline = Instant::now() + drain;
        while (server.shared.connections.load(Ordering::Acquire) > 0
            || server.shared.pending.load(Ordering::Acquire) > 0)
            && Instant::now() < deadline
        {
            std::thread::sleep(Duration::from_millis(5));
        }

        let pending = server.shared.pending.load(Ordering::Acquire);
        if pending == 0 {
            server.io.shutdown();
        } else {
            // The managed side still reads views that point into connection
            // buffers; dropping the runtime would free them under it.
            eprintln!("liteapi_stop: {pending} request(s) still in the managed handler; leaving the I/O runtime alive");
            std::mem::forget(server.io);
        }
    };

    // Called from a handler running on an I/O thread: waiting here would wait
    // on ourselves, and a runtime cannot be dropped on its own thread.
    if tokio::runtime::Handle::try_current().is_ok() {
        std::thread::spawn(finish);
    } else {
        finish();
    }
    OK
}

unsafe fn bytes<'a>(ptr: *const u8, len: usize) -> &'a [u8] {
    if ptr.is_null() || len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(ptr, len)
    }
}

// ── Accept + connection loop ────────────────────────────────────────────────

/// A rustls server config from PEM (ring provider, TLS 1.2 and 1.3). ring is
/// deprecated in rustls for lacking post-quantum key exchange, but it is the
/// provider that cross-compiles to every RID without cmake/nasm.
#[allow(deprecated)]
fn tls_config(cert_pem: &[u8], key_pem: &[u8], http2: bool) -> Result<Arc<rustls::ServerConfig>, String> {
    use rustls_pki_types::pem::PemObject;
    use rustls_pki_types::{CertificateDer, PrivateKeyDer};

    let certs = CertificateDer::pem_slice_iter(cert_pem)
        .collect::<Result<Vec<_>, _>>()
        .map_err(|e| format!("certificate PEM: {e}"))?;
    if certs.is_empty() {
        return Err("no certificate given".into());
    }
    let key = PrivateKeyDer::from_pem_slice(key_pem).map_err(|e| format!("private key PEM: {e}"))?;
    let mut cfg = rustls::ServerConfig::builder_with_provider(Arc::new(rustls::crypto::ring::default_provider()))
        .with_safe_default_protocol_versions()
        .map_err(|e| e.to_string())?
        .with_no_client_auth()
        .with_single_cert(certs, key)
        .map_err(|e| format!("certificate and key: {e}"))?;
    cfg.alpn_protocols = if http2 { vec![b"h2".to_vec(), b"http/1.1".to_vec()] } else { vec![b"http/1.1".to_vec()] };
    Ok(Arc::new(cfg))
}

/// A connection the HTTP loop runs on: plain TCP or TLS over it.
trait Conn: AsyncRead + AsyncWrite + Unpin + Send {
    fn tcp(&self) -> &TcpStream;
    fn is_tls(&self) -> bool;
}

impl Conn for TcpStream {
    fn tcp(&self) -> &TcpStream {
        self
    }
    fn is_tls(&self) -> bool {
        false
    }
}

impl Conn for tokio_rustls::server::TlsStream<TcpStream> {
    fn tcp(&self) -> &TcpStream {
        self.get_ref().0
    }
    fn is_tls(&self) -> bool {
        true
    }
}

/// Runs one accepted connection: the TLS handshake first for an `https://`
/// listener, then HTTP/1.1, or HTTP/2 when ALPN chose `h2` / the connection
/// opens with the HTTP/2 preface.
async fn connection(stream: TcpStream, peer: SocketAddr, sh: Arc<Shared>, tls: Option<TlsAcceptor>) {
    let _ = stream.set_nodelay(true);
    let timeout = sh.s.read_timeout;
    match tls {
        None => {
            if sh.s.http2 {
                match h2_preface(&stream, timeout).await {
                    Some(true) => return serve_h2(stream, peer, sh).await,
                    Some(false) => {}
                    None => return,
                }
            }
            serve(stream, peer, sh).await
        }
        Some(acceptor) => {
            if let Ok(Ok(tls_stream)) = tokio::time::timeout(timeout, acceptor.accept(stream)).await {
                if tls_stream.get_ref().1.alpn_protocol() == Some(b"h2") {
                    serve_h2(tls_stream, peer, sh).await;
                } else {
                    serve(tls_stream, peer, sh).await;
                }
            }
        }
    }
}

fn resolve_addr(raw: &str) -> io::Result<SocketAddr> {
    let trimmed = raw
        .trim()
        .trim_start_matches("http://")
        .trim_start_matches("https://")
        .trim_end_matches('/');
    trimmed
        .to_socket_addrs()?
        .next()
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "address resolved to nothing"))
}

async fn bind(raw: &str, backlog: u32) -> io::Result<TcpListener> {
    let addr = resolve_addr(raw)?;
    let socket = if addr.is_ipv4() { TcpSocket::new_v4()? } else { TcpSocket::new_v6()? };
    // SO_REUSEADDR on Windows lets another process take the port; elsewhere
    // it only lets a restart bind past TIME_WAIT.
    #[cfg(not(windows))]
    socket.set_reuseaddr(true)?;
    socket.bind(addr)?;
    socket.listen(backlog)
}

async fn accept_loop(listener: TcpListener, sh: Arc<Shared>, dealer: Option<Vec<Handle>>, tls: Option<TlsAcceptor>) {
    let mut shutdown = sh.shutdown.clone();
    let mut next = 0usize;
    loop {
        tokio::select! {
            biased;
            _ = shutdown.changed() => break,
            accepted = listener.accept() => match accepted {
                Ok((stream, peer)) => {
                    sh.connections.fetch_add(1, Ordering::AcqRel);
                    let guard = ConnGuard(sh.clone());
                    let target = dealer.as_ref().map(|handles| {
                        next = next.wrapping_add(1);
                        &handles[next % handles.len()]
                    });
                    match target {
                        // Sharded: move the socket to the chosen runtime's
                        // driver (deregistered here, registered there).
                        Some(handle) => match stream.into_std() {
                            Ok(std_stream) => {
                                let conn_shared = sh.clone();
                                let tls = tls.clone();
                                handle.spawn(async move {
                                    let _guard = guard;
                                    if let Ok(stream) = TcpStream::from_std(std_stream) {
                                        connection(stream, peer, conn_shared, tls).await;
                                    }
                                });
                            }
                            Err(err) => {
                                drop(guard);
                                eprintln!("liteapi: could not hand a connection over: {err}");
                            }
                        },
                        None => {
                            let conn_shared = sh.clone();
                            let tls = tls.clone();
                            tokio::spawn(async move {
                                let _guard = guard;
                                connection(stream, peer, conn_shared, tls).await;
                            });
                        }
                    }
                }
                Err(err) => {
                    // Out of descriptors and the like: back off instead of spinning.
                    eprintln!("liteapi: accept failed: {err}");
                    tokio::time::sleep(Duration::from_millis(5)).await;
                }
            }
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
enum HeadError {
    Invalid,
    TooManyHeaders,
}

/// A parsed request head. Positions are relative to the start of the request
/// in the input buffer, so the buffer may grow (and move) while the body is
/// read; pointers are made only once the request is complete.
#[derive(Debug)]
struct Head {
    len: usize,
    method: (usize, usize),
    target: (usize, usize),
    http10: bool,
    content_length: Option<u64>,
    chunked: bool,
    keep_alive: bool,
    expect_continue: bool,
    /// `Connection: upgrade` and an `Upgrade` header.
    upgrade: bool,
}

fn trim(v: &[u8]) -> &[u8] {
    let start = v.iter().position(|b| !b.is_ascii_whitespace()).unwrap_or(v.len());
    let end = v.iter().rposition(|b| !b.is_ascii_whitespace()).map_or(start, |i| i + 1);
    &v[start..end]
}

fn parse_u64(v: &[u8]) -> Option<u64> {
    if v.is_empty() || v.len() > 19 {
        return None;
    }
    let mut n: u64 = 0;
    for &b in v {
        if !b.is_ascii_digit() {
            return None;
        }
        n = n * 10 + (b - b'0') as u64;
    }
    Some(n)
}

fn parse_head(buf: &[u8], offsets: &mut Vec<[u32; 4]>) -> Result<Option<Head>, HeadError> {
    let mut headers = [httparse::EMPTY_HEADER; MAX_HEADERS];
    let mut req = httparse::Request::new(&mut headers);
    let len = match req.parse(buf) {
        Ok(httparse::Status::Complete(n)) => n,
        Ok(httparse::Status::Partial) => return Ok(None),
        Err(httparse::Error::TooManyHeaders) => return Err(HeadError::TooManyHeaders),
        Err(_) => return Err(HeadError::Invalid),
    };

    let base = buf.as_ptr() as usize;
    let pos = |s: &[u8]| (s.as_ptr() as usize - base, s.len());

    let method = pos(req.method.ok_or(HeadError::Invalid)?.as_bytes());
    let target = pos(req.path.ok_or(HeadError::Invalid)?.as_bytes());
    let http10 = req.version == Some(0);

    offsets.clear();
    let mut content_length: Option<u64> = None;
    let mut te_seen = false;
    let mut chunked = false;
    let mut close_token = false;
    let mut keep_alive_token = false;
    let mut upgrade_token = false;
    let mut upgrade_header = false;
    let mut expect_continue = false;

    for h in req.headers.iter() {
        let (name_at, name_len) = pos(h.name.as_bytes());
        let (value_at, value_len) = pos(h.value);
        offsets.push([name_at as u32, name_len as u32, value_at as u32, value_len as u32]);

        let name = h.name;
        if name.eq_ignore_ascii_case("content-length") {
            let v = parse_u64(trim(h.value)).ok_or(HeadError::Invalid)?;
            if content_length.is_some_and(|prev| prev != v) {
                return Err(HeadError::Invalid);
            }
            content_length = Some(v);
        } else if name.eq_ignore_ascii_case("transfer-encoding") {
            te_seen = true;
            let last = h.value.rsplit(|&b| b == b',').next().map(trim).unwrap_or(&[]);
            chunked = last.eq_ignore_ascii_case(b"chunked");
        } else if name.eq_ignore_ascii_case("connection") {
            for token in h.value.split(|&b| b == b',') {
                let token = trim(token);
                if token.eq_ignore_ascii_case(b"close") {
                    close_token = true;
                } else if token.eq_ignore_ascii_case(b"keep-alive") {
                    keep_alive_token = true;
                } else if token.eq_ignore_ascii_case(b"upgrade") {
                    upgrade_token = true;
                }
            }
        } else if name.eq_ignore_ascii_case("expect") {
            expect_continue = trim(h.value).eq_ignore_ascii_case(b"100-continue");
        } else if name.eq_ignore_ascii_case("upgrade") {
            upgrade_header = !trim(h.value).is_empty();
        }
    }

    // RFC 9112 §6.3: a final coding other than chunked cannot be framed.
    if te_seen && !chunked {
        return Err(HeadError::Invalid);
    }
    // Both framings present: trust Transfer-Encoding, close afterwards.
    let ambiguous = te_seen && content_length.is_some();
    let keep_alive = !ambiguous && if http10 { keep_alive_token && !close_token } else { !close_token };

    Ok(Some(Head {
        len,
        method,
        target,
        http10,
        content_length: if chunked { None } else { content_length },
        chunked,
        keep_alive,
        expect_continue,
        upgrade: upgrade_token && upgrade_header,
    }))
}

enum Read {
    Data,
    Closed,
}

async fn read_more<S: Conn>(
    stream: &mut S,
    buf: &mut Vec<u8>,
    timeout: Duration,
    shutdown: Option<&mut watch::Receiver<bool>>,
) -> Read {
    if buf.capacity() - buf.len() < READ_CHUNK / 2 {
        buf.reserve(READ_CHUNK);
    }
    let read = tokio::time::timeout(timeout, stream.read_buf(buf));
    let result = match shutdown {
        Some(rx) => {
            tokio::select! {
                r = read => r,
                _ = rx.changed() => return Read::Closed,
            }
        }
        None => read.await,
    };
    match result {
        Ok(Ok(n)) if n > 0 => Read::Data,
        _ => Read::Closed, // EOF, error or timeout
    }
}

/// Writes all of `bytes` (and, for TLS, flushes the records out).
async fn send<S: Conn>(stream: &mut S, bytes: &[u8]) -> io::Result<()> {
    stream.write_all(bytes).await?;
    if stream.is_tls() {
        stream.flush().await?;
    }
    Ok(())
}

async fn write_out<S: Conn>(stream: &mut S, out: &mut Vec<u8>, timeout: Duration) -> bool {
    if out.is_empty() {
        return true;
    }
    let ok = matches!(tokio::time::timeout(timeout, send(stream, out)).await, Ok(Ok(())));
    out.clear();
    if out.capacity() > RETAIN_LIMIT {
        out.shrink_to(READ_CHUNK);
    }
    ok
}

async fn reject<S: Conn>(stream: &mut S, out: &mut Vec<u8>, status: &str, message: &str, timeout: Duration) {
    out.extend_from_slice(
        format!(
            "HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{message}",
            message.len()
        )
        .as_bytes(),
    );
    let _ = write_out(stream, out, timeout).await;
    let _ = stream.shutdown().await;
}

/// Resolves when the client side of `stream` has something to say: `true`
/// when it closed (EOF or error), `false` when data arrived (left unread).
async fn peer_closed(stream: &TcpStream) -> bool {
    let mut probe = [0u8; 1];
    matches!(stream.peek(&mut probe).await, Ok(0) | Err(_))
}

enum Wake {
    Frame(Option<Frame>),
    Sock(SockEvent),
    Credit,
}

/// What the connection does with its socket while a request is out.
#[derive(Clone, Copy, PartialEq, Eq)]
enum SockMode {
    Off,
    /// Watch for the client going away (`on_abort`), without reading.
    Peek,
    /// Read inbound data (a streamed body: with the read timeout; raw: without).
    Read { timed: bool },
}

enum SockEvent {
    PeerClosed(bool),
    Data,
    Eof,
    Failed,
}

async fn sock_event<S: Conn>(stream: &mut S, inbuf: &mut Vec<u8>, mode: SockMode, timeout: Duration) -> SockEvent {
    match mode {
        SockMode::Off => std::future::pending().await,
        // TLS too: the raw socket's EOF is the client's; data (a record) stops the watch.
        SockMode::Peek => SockEvent::PeerClosed(peer_closed(stream.tcp()).await),
        SockMode::Read { timed } => {
            if inbuf.capacity() - inbuf.len() < READ_CHUNK / 2 {
                inbuf.reserve(READ_CHUNK);
            }
            let result = if timed {
                match tokio::time::timeout(timeout, stream.read_buf(inbuf)).await {
                    Ok(r) => r,
                    Err(_) => return SockEvent::Failed,
                }
            } else {
                stream.read_buf(inbuf).await
            };
            match result {
                Ok(0) => SockEvent::Eof,
                Ok(_) => SockEvent::Data,
                Err(_) => SockEvent::Failed,
            }
        }
    }
}

/// Inbound bytes the managed side takes through `on_data`.
enum Inbound {
    None,
    Body(BodyLeft),
    Raw,
}

enum BodyLeft {
    Length(u64),
    Chunked { state: ChunkState, total: u64 },
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ChunkState {
    Size,
    Data(u64),
    DataEnd,
    Trailers,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Pump {
    /// Nothing more buffered: read the socket.
    NeedInput,
    /// Buffered, but no credit: wait for `liteapi_consume`.
    NeedCredit,
    /// The body ended (`DATA_FLAG_END` sent).
    End,
    /// Malformed or over the limit: the caller sends `DATA_FLAG_ERROR`.
    Error,
}

/// Hands buffered inbound bytes (`inbuf[*cursor..]`) to the managed side
/// within the credit, decoding chunked framing.
fn pump(inbound: &mut Inbound, inbuf: &[u8], cursor: &mut usize, credit: &AtomicUsize, max_body: u64, mut deliver: impl FnMut(&[u8], u32)) -> Pump {
    loop {
        let avail = &inbuf[*cursor..];
        let room = credit.load(Ordering::Acquire);
        let mut give = |bytes: &[u8]| {
            credit.fetch_sub(bytes.len(), Ordering::AcqRel);
            deliver(bytes, 0);
        };
        match inbound {
            Inbound::None => return Pump::End,
            Inbound::Raw => {
                if avail.is_empty() {
                    return Pump::NeedInput;
                }
                if room == 0 {
                    return Pump::NeedCredit;
                }
                let n = avail.len().min(room);
                give(&avail[..n]);
                *cursor += n;
            }
            Inbound::Body(BodyLeft::Length(left)) => {
                if *left == 0 {
                    deliver(&[], DATA_FLAG_END);
                    return Pump::End;
                }
                if avail.is_empty() {
                    return Pump::NeedInput;
                }
                if room == 0 {
                    return Pump::NeedCredit;
                }
                let n = (avail.len() as u64).min(*left).min(room as u64) as usize;
                give(&avail[..n]);
                *cursor += n;
                *left -= n as u64;
            }
            Inbound::Body(BodyLeft::Chunked { state, total }) => match *state {
                ChunkState::Size => match httparse::parse_chunk_size(avail) {
                    Ok(httparse::Status::Complete((line, size))) => {
                        if max_body > 0 && *total + size > max_body {
                            return Pump::Error;
                        }
                        *cursor += line;
                        *state = if size == 0 { ChunkState::Trailers } else { ChunkState::Data(size) };
                    }
                    Ok(httparse::Status::Partial) => {
                        return if avail.len() > MAX_CHUNK_LINE { Pump::Error } else { Pump::NeedInput };
                    }
                    Err(_) => return Pump::Error,
                },
                ChunkState::Data(left) => {
                    if avail.is_empty() {
                        return Pump::NeedInput;
                    }
                    if room == 0 {
                        return Pump::NeedCredit;
                    }
                    let n = (avail.len() as u64).min(left).min(room as u64) as usize;
                    give(&avail[..n]);
                    *cursor += n;
                    *total += n as u64;
                    let left = left - n as u64;
                    *state = if left == 0 { ChunkState::DataEnd } else { ChunkState::Data(left) };
                }
                ChunkState::DataEnd => {
                    if avail.len() < 2 {
                        return Pump::NeedInput;
                    }
                    if &avail[..2] != b"\r\n" {
                        return Pump::Error;
                    }
                    *cursor += 2;
                    *state = ChunkState::Size;
                }
                // Trailer fields up to an empty line; dropped.
                ChunkState::Trailers => match find_crlf(avail) {
                    Some(0) => {
                        *cursor += 2;
                        deliver(&[], DATA_FLAG_END);
                        return Pump::End;
                    }
                    Some(n) => *cursor += n + 2,
                    None => return if avail.len() > MAX_CHUNK_LINE { Pump::Error } else { Pump::NeedInput },
                },
            },
        }
    }
}

enum DirectEnd {
    /// The response is done: its `Frame::Done`.
    Done(Frame),
    /// `liteapi_begin`: the response streams through the channel.
    Channel,
}

/// Waits out a direct-write request (see "Direct writes"): asleep until the
/// client sends again (or goes away, or the idle time passes, or the server
/// stops), unless the response wants the connection first. Whatever the
/// client sends lands in `spill`. `client_gone` runs when the client closed
/// before the response was done. Returns the end and whether the client closed.
async fn wait_direct<S: Conn>(
    stream: &mut S,
    ctl: &StreamCtl,
    spill: &mut Vec<u8>,
    shutdown: &mut watch::Receiver<bool>,
    idle: Duration,
    mut client_gone: impl FnMut(),
) -> (DirectEnd, bool) {
    let mut listening = false;
    let mut eof = false;
    let mut stop_seen = false;
    loop {
        match ctl.direct.load(Ordering::Acquire) {
            D_DONE => {
                let frame = ctl.done.lock().unwrap_or_else(|e| e.into_inner()).take();
                return (DirectEnd::Done(frame.unwrap_or(Frame::Done { out: Vec::new(), close: true, trailers: Vec::new(), abort: true })), eof);
            }
            D_OFF => return (DirectEnd::Channel, eof),
            _ => {}
        }
        if spill.capacity() == spill.len() {
            spill.reserve(SPILL_CHUNK);
        }
        let woke_by_client = tokio::select! {
            biased;
            _ = ctl.done_notify.notified() => false,
            r = tokio::time::timeout(idle, stream.read_buf(spill)), if !listening => {
                if !matches!(r, Ok(Ok(n)) if n > 0) {
                    eof = matches!(r, Ok(_));
                }
                true
            }
            _ = shutdown.changed(), if !listening && !stop_seen => {
                stop_seen = true;
                true
            }
        };
        // From now on the response must wake the connection (unless it is done already).
        if woke_by_client && ctl.direct.compare_exchange(D_ARMED, D_LISTENING, Ordering::AcqRel, Ordering::Acquire).is_ok() {
            listening = true;
            if eof {
                client_gone();
            }
        }
    }
}

async fn serve<S: Conn>(mut stream: S, peer: SocketAddr, sh: Arc<Shared>) {
    let tls_flag = if stream.is_tls() { REQ_FLAG_TLS } else { 0 };
    let ip = peer.ip().to_string();
    let (local_ip, local_port) = match stream.tcp().local_addr() {
        Ok(a) => (a.ip().to_string(), a.port() as u32),
        Err(_) => (String::new(), 0),
    };
    let connection_id = sh.next_connection_id.fetch_add(1, Ordering::Relaxed) + 1;
    let mut request_seq: u64 = 0;
    let s = &sh.s;
    // One channel per connection; each request's handle carries a sender.
    let (tx, mut rx) = mpsc::unbounded_channel::<Frame>();
    let ctl = Arc::new(StreamCtl::new());

    let mut inbuf: Vec<u8> = Vec::with_capacity(READ_CHUNK);
    let mut start = 0usize; // first unconsumed byte of `inbuf`
    let mut out: Vec<u8> = Vec::with_capacity(READ_CHUNK);
    // Read ahead while a direct-write request is out (see "Direct writes").
    let mut spill: Vec<u8> = Vec::new();
    let raw = if stream.is_tls() || !sh.s.direct_write { None } else { Some(raw_sock(stream.tcp())) };
    let mut chunked_body: Vec<u8> = Vec::new();
    let mut offsets: Vec<[u32; 4]> = Vec::with_capacity(32);
    let mut scratch = Box::new(Scratch {
        view: RequestView {
            method: Slice::EMPTY,
            target: Slice::EMPTY,
            headers: std::ptr::null(),
            header_count: 0,
            body: Slice::EMPTY,
            remote_ip: Slice::EMPTY,
            flags: 0,
            remote_port: peer.port() as u32,
            local_ip: Slice::EMPTY,
            local_port,
            connection_id,
            request_id: 0,
        },
        headers: Vec::with_capacity(32),
    });
    let mut shutdown = sh.shutdown.clone();
    let mut first = true;

    loop {
        // ── 1. A complete request head ──────────────────────────────────
        let head = loop {
            if start < inbuf.len() {
                match parse_head(&inbuf[start..], &mut offsets) {
                    Ok(Some(head)) => break head,
                    Ok(None) => {
                        if inbuf.len() - start > s.max_header_bytes {
                            reject(&mut stream, &mut out, "431 Request Header Fields Too Large", "Header section exceeds configured limit.", s.read_timeout).await;
                            return;
                        }
                    }
                    Err(HeadError::TooManyHeaders) => {
                        reject(&mut stream, &mut out, "431 Request Header Fields Too Large", "Too many header fields.", s.read_timeout).await;
                        return;
                    }
                    Err(HeadError::Invalid) => {
                        reject(&mut stream, &mut out, "400 Bad Request", "Malformed request.", s.read_timeout).await;
                        return;
                    }
                }
            }

            // Out of input: send what pipelined requests produced, then wait.
            if !write_out(&mut stream, &mut out, s.read_timeout).await {
                return;
            }
            let idle = start == inbuf.len();
            if start > 0 {
                inbuf.copy_within(start.., 0);
                inbuf.truncate(inbuf.len() - start);
                start = 0;
            }
            if idle && sh.stopping.load(Ordering::Acquire) {
                return;
            }
            let timeout = if idle && !first { s.idle_timeout } else { s.read_timeout };
            let waiter = if idle { Some(&mut shutdown) } else { None };
            if let Read::Closed = read_more(&mut stream, &mut inbuf, timeout, waiter).await {
                return;
            }
        };

        // ── 2. The body ─────────────────────────────────────────────────
        let body_at = start + head.len;
        // Large and chunked bodies stream through on_data when the managed
        // side takes them; the rest is read in full before the request goes out.
        let stream_body = sh.on_data.is_some()
            && (head.chunked || head.content_length.is_some_and(|cl| cl > s.body_stream_threshold));
        let mut end = body_at; // first byte after this request (when not streamed)

        if let Some(cl) = head.content_length {
            if s.max_body_bytes > 0 && cl > s.max_body_bytes {
                let msg = format!("Request body exceeds limit ({} bytes).", s.max_body_bytes);
                reject(&mut stream, &mut out, "413 Payload Too Large", &msg, s.read_timeout).await;
                return;
            }
            let Ok(cl_usize) = usize::try_from(cl) else {
                reject(&mut stream, &mut out, "413 Payload Too Large", "Request body too large.", s.read_timeout).await;
                return;
            };
            if stream_body {
                if head.expect_continue && inbuf.len() < body_at + cl_usize {
                    out.extend_from_slice(b"HTTP/1.1 100 Continue\r\n\r\n");
                    if !write_out(&mut stream, &mut out, s.read_timeout).await {
                        return;
                    }
                }
            } else {
                end = body_at + cl_usize;
                if inbuf.len() < end {
                    if head.expect_continue {
                        out.extend_from_slice(b"HTTP/1.1 100 Continue\r\n\r\n");
                        if !write_out(&mut stream, &mut out, s.read_timeout).await {
                            return;
                        }
                    }
                    inbuf.reserve(end - inbuf.len());
                    while inbuf.len() < end {
                        if let Read::Closed = read_more(&mut stream, &mut inbuf, s.read_timeout, None).await {
                            return;
                        }
                    }
                }
            }
        } else if head.chunked {
            if head.expect_continue && inbuf.len() == body_at {
                out.extend_from_slice(b"HTTP/1.1 100 Continue\r\n\r\n");
                if !write_out(&mut stream, &mut out, s.read_timeout).await {
                    return;
                }
            }
            if !stream_body {
                chunked_body.clear();
                let mut at = body_at;
                loop {
                    match httparse::parse_chunk_size(&inbuf[at..]) {
                        Ok(httparse::Status::Complete((line, size))) => {
                            if size == 0 {
                                at += line;
                                // Trailer fields up to an empty line; dropped.
                                loop {
                                    match find_crlf(&inbuf[at..]) {
                                        Some(0) => {
                                            at += 2;
                                            break;
                                        }
                                        Some(n) => at += n + 2,
                                        None => {
                                            if inbuf.len() - at > s.max_header_bytes {
                                                reject(&mut stream, &mut out, "431 Request Header Fields Too Large", "Trailer section exceeds configured limit.", s.read_timeout).await;
                                                return;
                                            }
                                            if let Read::Closed = read_more(&mut stream, &mut inbuf, s.read_timeout, None).await {
                                                return;
                                            }
                                        }
                                    }
                                }
                                break;
                            }
                            let total = chunked_body.len() as u64 + size;
                            if s.max_body_bytes > 0 && total > s.max_body_bytes {
                                let msg = format!("Request body exceeds limit ({} bytes).", s.max_body_bytes);
                                reject(&mut stream, &mut out, "413 Payload Too Large", &msg, s.read_timeout).await;
                                return;
                            }
                            let Ok(size) = usize::try_from(size) else {
                                reject(&mut stream, &mut out, "413 Payload Too Large", "Request body too large.", s.read_timeout).await;
                                return;
                            };
                            let data_at = at + line;
                            let need = data_at + size + 2;
                            while inbuf.len() < need {
                                if let Read::Closed = read_more(&mut stream, &mut inbuf, s.read_timeout, None).await {
                                    return;
                                }
                            }
                            if &inbuf[data_at + size..need] != b"\r\n" {
                                reject(&mut stream, &mut out, "400 Bad Request", "Malformed chunked body.", s.read_timeout).await;
                                return;
                            }
                            chunked_body.extend_from_slice(&inbuf[data_at..data_at + size]);
                            at = need;
                        }
                        Ok(httparse::Status::Partial) => {
                            if inbuf.len() - at > MAX_CHUNK_LINE {
                                reject(&mut stream, &mut out, "400 Bad Request", "Malformed chunked body.", s.read_timeout).await;
                                return;
                            }
                            if let Read::Closed = read_more(&mut stream, &mut inbuf, s.read_timeout, None).await {
                                return;
                            }
                        }
                        Err(_) => {
                            reject(&mut stream, &mut out, "400 Bad Request", "Malformed chunked body.", s.read_timeout).await;
                            return;
                        }
                    }
                }
                end = at;
            }
        }

        // ── 3. Hand the request over ────────────────────────────────────
        // `inbuf` does not change again until the response comes back (or,
        // for a streamed body, until on_request returns), so the pointers
        // below stay valid for the managed side.
        let permit = match &sh.limiter {
            Some(limiter) => match limiter.clone().acquire_owned().await {
                Ok(p) => Some(p),
                Err(_) => return,
            },
            None => None,
        };

        request_seq += 1;
        // Unique per process without a shared counter: the connection id in
        // the high bits, this connection's request count in the low 24.
        let request_id = (connection_id << 24) | (request_seq & 0xFF_FFFF);
        // Direct write: keep-alive, nothing after this request in the input
        // (pipelined responses are batched instead), no inbound stream.
        let direct = raw.filter(|_| head.keep_alive && !head.upgrade && !stream_body && end == inbuf.len() && spill.is_empty());
        let ctx = {
            let base = unsafe { inbuf.as_ptr().add(start) };
            let at = |(offset, len): (usize, usize)| Slice { ptr: unsafe { base.add(offset) }, len };

            let sc = &mut *scratch;
            sc.headers.clear();
            for o in &offsets {
                sc.headers.push(HeaderView {
                    name: at((o[0] as usize, o[1] as usize)),
                    value: at((o[2] as usize, o[3] as usize)),
                });
            }
            sc.view = RequestView {
                method: at(head.method),
                target: at(head.target),
                headers: sc.headers.as_ptr(),
                header_count: sc.headers.len(),
                body: if stream_body {
                    Slice::EMPTY
                } else if head.chunked {
                    Slice::of(&chunked_body)
                } else {
                    at((head.len, end - body_at))
                },
                remote_ip: Slice::of(ip.as_bytes()),
                flags: (if head.keep_alive { REQ_FLAG_KEEP_ALIVE } else { 0 })
                    | (if head.http10 { REQ_FLAG_HTTP10 } else { 0 })
                    | (if head.upgrade { REQ_FLAG_UPGRADE } else { 0 })
                    | (if stream_body { REQ_FLAG_BODY_STREAM } else { 0 })
                    | tls_flag,
                remote_port: peer.port() as u32,
                local_ip: Slice::of(local_ip.as_bytes()),
                local_port,
                connection_id,
                request_id,
            };

            ctl.queued.store(0, Ordering::SeqCst);
            ctl.credit.store(if stream_body { STREAM_WINDOW } else { 0 }, Ordering::SeqCst);
            ctl.direct.store(if direct.is_some() { D_ARMED } else { D_OFF }, Ordering::Release);
            let pending = Box::new(Pending {
                tx: tx.clone(),
                out: std::mem::take(&mut out),
                keep_alive: head.keep_alive,
                http10: head.http10,
                shared: sh.clone(),
                ctl: ctl.clone(),
                stream: None,
                h2: false,
                direct,
                _permit: permit,
            });
            sh.pending.fetch_add(1, Ordering::AcqRel);
            let handle = Box::into_raw(pending) as *mut c_void;
            unsafe { (sh.on_request)(sh.context, handle, &sc.view as *const RequestView) }
        };

        // ── 4. Wait for the response; feed inbound data meanwhile ───────
        let on_data = if ctx != 0 { sh.on_data } else { None };
        let abort_cb = if ctx != 0 { sh.on_abort } else { None };
        let mut inbound = Inbound::None;
        let mut cursor = 0usize;
        // Where the next request starts; None: unknown, close after this one.
        let mut next_at: Option<usize> = if stream_body { None } else { Some(end) };
        if stream_body {
            if on_data.is_some() {
                inbound = Inbound::Body(match head.content_length {
                    Some(cl) => BodyLeft::Length(cl),
                    None => BodyLeft::Chunked { state: ChunkState::Size, total: 0 },
                });
            }
            // The view was valid only during on_request: drop the head.
            inbuf.drain(..body_at);
        }
        let mut watch_peer = abort_cb.is_some() && !stream_body;
        let mut abort_sent = false;
        let mut must_close = stream_body && on_data.is_none();
        let deliver = |bytes: &[u8], flags: u32| {
            if let Some(cb) = on_data {
                unsafe { cb(ctx, request_id, bytes.as_ptr(), bytes.len(), flags) };
            }
        };
        let mut preset: Option<Frame> = None;
        if direct.is_some() {
            let gone = || {
                if let (Some(cb), false) = (abort_cb, abort_sent) {
                    abort_sent = true;
                    unsafe { cb(ctx, request_id) };
                }
            };
            let (finish, eof) = wait_direct(&mut stream, &ctl, &mut spill, &mut shutdown, s.idle_timeout, gone).await;
            if eof {
                must_close = true;
            }
            // The client spoke (or closed): nothing left to watch for.
            if eof || !spill.is_empty() {
                watch_peer = false;
            }
            if let DirectEnd::Done(frame) = finish {
                preset = Some(frame);
            }
        }
        let done_close;
        loop {
            // Feed what is buffered, within the credit.
            let mut wait_credit = false;
            let mut sock = if watch_peer { SockMode::Peek } else { SockMode::Off };
            if !matches!(inbound, Inbound::None) {
                let raw = matches!(inbound, Inbound::Raw);
                match pump(&mut inbound, &inbuf, &mut cursor, &ctl.credit, s.max_body_bytes, deliver) {
                    Pump::NeedInput => sock = SockMode::Read { timed: !raw },
                    Pump::NeedCredit => wait_credit = true,
                    Pump::End => {
                        inbound = Inbound::None;
                        next_at = Some(cursor);
                    }
                    Pump::Error => {
                        deliver(&[], DATA_FLAG_ERROR);
                        inbound = Inbound::None;
                        must_close = true;
                    }
                }
                // While streaming, keep only what is not handed over yet.
                if !matches!(inbound, Inbound::None) && cursor > 0 {
                    inbuf.drain(..cursor);
                    cursor = 0;
                }
            }

            let wake = if let Some(frame) = preset.take() {
                Wake::Frame(Some(frame))
            } else {
                tokio::select! {
                biased;
                frame = rx.recv() => Wake::Frame(frame),
                ev = sock_event(&mut stream, &mut inbuf, sock, s.read_timeout), if sock != SockMode::Off => Wake::Sock(ev),
                _ = ctl.credit_notify.notified(), if wait_credit => Wake::Credit,
                }
            };
            match wake {
                Wake::Frame(Some(Frame::Done { out: tail, close, .. })) => {
                    if out.capacity() == 0 {
                        out = tail;
                    } else {
                        out.extend_from_slice(&tail);
                    }
                    // A body not read to its end, or an upgraded connection:
                    // there is no next request to find.
                    done_close = close || must_close || !matches!(inbound, Inbound::None) || next_at.is_none();
                    break;
                }
                Wake::Frame(Some(frame @ (Frame::Data(_) | Frame::Upgrade(_)))) => {
                    let (mut data, upgrade) = match frame {
                        Frame::Data(d) => (d, false),
                        Frame::Upgrade(d) => (d, true),
                        Frame::Done { .. } => unreachable!(),
                    };
                    let n = data.len();
                    if !ctl.closed.load(Ordering::Acquire) {
                        let ok = matches!(tokio::time::timeout(s.read_timeout, send(&mut stream, &data)).await, Ok(Ok(())));
                        if !ok {
                            ctl.closed.store(true, Ordering::SeqCst);
                            watch_peer = false;
                            if let (Some(cb), false) = (abort_cb, abort_sent) {
                                abort_sent = true;
                                unsafe { cb(ctx, request_id) };
                            }
                        } else if upgrade && on_data.is_some() {
                            // Raw from here: whatever followed the request is the
                            // start of the client's stream.
                            let from = next_at.unwrap_or(end);
                            inbuf.drain(..from.min(inbuf.len()));
                            cursor = 0;
                            next_at = None;
                            inbound = Inbound::Raw;
                            ctl.credit.store(STREAM_WINDOW, Ordering::SeqCst);
                            watch_peer = false;
                        }
                    }
                    if upgrade {
                        must_close = true;
                    }
                    let left = ctl.queued.fetch_sub(n, Ordering::SeqCst) - n;
                    if (left <= STREAM_LOW_WATER || ctl.closed.load(Ordering::SeqCst))
                        && ctl.waiting.swap(false, Ordering::SeqCst)
                    {
                        if let Some(cb) = sh.on_drain {
                            unsafe { cb(ctx) };
                        }
                    }
                    data.clear();
                    if out.capacity() == 0 {
                        out = data;
                    }
                }
                // This task holds a sender, so the channel never closes.
                Wake::Frame(None) => return,
                Wake::Credit => {}
                Wake::Sock(SockEvent::PeerClosed(closed)) => {
                    // Data (a pipelined request) cannot be told from a later
                    // close without reading it: stop watching either way.
                    watch_peer = false;
                    if closed && !abort_sent {
                        abort_sent = true;
                        if let Some(cb) = abort_cb {
                            unsafe { cb(ctx, request_id) };
                        }
                    }
                }
                Wake::Sock(SockEvent::Data) => {}
                Wake::Sock(SockEvent::Eof) if matches!(inbound, Inbound::Raw) => {
                    // The client closed its side of an upgraded connection.
                    deliver(&[], DATA_FLAG_END);
                    inbound = Inbound::None;
                }
                Wake::Sock(SockEvent::Eof) | Wake::Sock(SockEvent::Failed) => {
                    // The body broke off (or the raw stream failed).
                    deliver(&[], DATA_FLAG_ERROR);
                    inbound = Inbound::None;
                    must_close = true;
                    if let (Some(cb), false) = (abort_cb, abort_sent) {
                        abort_sent = true;
                        unsafe { cb(ctx, request_id) };
                    }
                }
            }
        }

        // ── 5. Next request ─────────────────────────────────────────────
        if done_close || ctl.closed.load(Ordering::Acquire) {
            let _ = write_out(&mut stream, &mut out, s.read_timeout).await;
            let _ = stream.shutdown().await;
            return;
        }
        start = next_at.unwrap_or(inbuf.len());
        if start == inbuf.len() {
            inbuf.clear();
            start = 0;
            if inbuf.capacity() > RETAIN_LIMIT {
                inbuf.shrink_to(READ_CHUNK);
            }
        }
        // What the client sent while a direct-write request was out.
        if !spill.is_empty() {
            inbuf.extend_from_slice(&spill);
            spill.clear();
        }
        if chunked_body.capacity() > RETAIN_LIMIT {
            chunked_body = Vec::new();
        }
        if out.len() >= FLUSH_THRESHOLD && !write_out(&mut stream, &mut out, s.read_timeout).await {
            return;
        }
        first = false;
    }
}


// ── HTTP/2 ──────────────────────────────────────────────────────────────────

const H2_MAX_STREAMS: u32 = 100;
const H2_STREAM_WINDOW: u32 = 256 * 1024;
const H2_CONN_WINDOW: u32 = 1024 * 1024;

/// Whether a cleartext connection opens with the HTTP/2 preface (`PRI * HTTP/2.0`).
/// No HTTP/1.1 method starts with "PRI ", so four bytes decide. None: it closed or timed out.
async fn h2_preface(stream: &TcpStream, timeout: Duration) -> Option<bool> {
    const PRI: &[u8] = b"PRI ";
    let deadline = Instant::now() + timeout;
    let mut buf = [0u8; 4];
    loop {
        let n = match tokio::time::timeout(timeout, stream.peek(&mut buf)).await {
            Ok(Ok(n)) if n > 0 => n,
            _ => return None,
        };
        if buf[..n] != PRI[..n] {
            return Some(false);
        }
        if n == PRI.len() {
            return Some(true);
        }
        // A prefix only ("P", "PR"): wait a moment for the rest.
        if Instant::now() > deadline {
            return None;
        }
        tokio::time::sleep(Duration::from_millis(1)).await;
    }
}

/// What the streams of one HTTP/2 connection share.
struct ConnInfo {
    ip: String,
    port: u32,
    local_ip: String,
    local_port: u32,
    connection_id: u64,
    tls: bool,
}

/// The view of one HTTP/2 request and the bytes it points into that are not
/// in the request's own parts; boxed and kept still while the request is out.
struct H2Scratch {
    view: RequestView,
    headers: Vec<HeaderView>,
}

unsafe impl Send for H2Scratch {}

async fn serve_h2<S: Conn + 'static>(io: S, peer: SocketAddr, sh: Arc<Shared>) {
    let s = &sh.s;
    let (local_ip, local_port) = match io.tcp().local_addr() {
        Ok(a) => (a.ip().to_string(), a.port() as u32),
        Err(_) => (String::new(), 0),
    };
    let info = Arc::new(ConnInfo {
        ip: peer.ip().to_string(),
        port: peer.port() as u32,
        local_ip,
        local_port,
        connection_id: sh.next_connection_id.fetch_add(1, Ordering::Relaxed) + 1,
        tls: io.is_tls(),
    });
    let mut builder = h2::server::Builder::new();
    builder
        .max_concurrent_streams(H2_MAX_STREAMS)
        .initial_window_size(H2_STREAM_WINDOW)
        .initial_connection_window_size(H2_CONN_WINDOW)
        .max_header_list_size(s.max_header_bytes as u32)
        .max_send_buffer_size(STREAM_HIGH_WATER);
    let mut conn = match tokio::time::timeout(s.read_timeout, builder.handshake::<_, bytes::Bytes>(io)).await {
        Ok(Ok(conn)) => conn,
        _ => return,
    };

    let mut shutdown = sh.shutdown.clone();
    let mut closing = false;
    let mut seq: u64 = 0;
    loop {
        // Accepting also drives the connection: every stream's frames move
        // only while this is polled.
        let next = if closing {
            conn.accept().await
        } else {
            tokio::select! {
                next = conn.accept() => next,
                _ = shutdown.changed() => {
                    conn.graceful_shutdown();
                    closing = true;
                    continue;
                }
            }
        };
        match next {
            Some(Ok((request, respond))) => {
                seq += 1;
                let request_id = (info.connection_id << 24) | (seq & 0xFF_FFFF);
                tokio::spawn(h2_stream(request, respond, sh.clone(), info.clone(), request_id));
            }
            _ => break,
        }
    }
}

enum H2Wake {
    Frame(Option<Frame>),
    Data(Option<Result<bytes::Bytes, h2::Error>>),
    Credit,
    /// Ok: the client reset the stream; Err: nothing more to watch.
    Reset(Result<h2::Reason, h2::Error>),
}

async fn h2_stream(
    request: http::Request<h2::RecvStream>,
    mut respond: h2::server::SendResponse<bytes::Bytes>,
    sh: Arc<Shared>,
    info: Arc<ConnInfo>,
    request_id: u64,
) {
    let s = &sh.s;
    let (parts, mut recv) = request.into_parts();

    let content_length = parts
        .headers
        .get(http::header::CONTENT_LENGTH)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.trim().parse::<u64>().ok());
    if let Some(cl) = content_length {
        if s.max_body_bytes > 0 && cl > s.max_body_bytes {
            h2_reject(&mut respond, 413);
            return;
        }
    }
    let has_body = !recv.is_end_stream();
    let stream_body = has_body && sh.on_data.is_some() && content_length.map_or(true, |cl| cl > s.body_stream_threshold);

    // A small body is read in full before the request goes out.
    let mut body = Vec::new();
    if has_body && !stream_body {
        loop {
            match tokio::time::timeout(s.read_timeout, recv.data()).await {
                Ok(Some(Ok(chunk))) => {
                    let n = chunk.len();
                    body.extend_from_slice(&chunk);
                    let _ = recv.flow_control().release_capacity(n);
                    if s.max_body_bytes > 0 && body.len() as u64 > s.max_body_bytes {
                        h2_reject(&mut respond, 413);
                        return;
                    }
                }
                Ok(None) => break,
                _ => return,
            }
        }
    }

    // Owned bytes the view needs beyond the request's parts.
    let target = parts.uri.path_and_query().map(|p| p.as_str()).unwrap_or("/").to_string();
    let authority = parts.uri.authority().map(|a| a.as_str().to_string());
    let cookies: Vec<&[u8]> = parts.headers.get_all(http::header::COOKIE).iter().map(|v| v.as_bytes()).collect();
    let joined_cookie = (cookies.len() > 1).then(|| cookies.join(&b"; "[..]));

    let permit = match &sh.limiter {
        Some(limiter) => match limiter.clone().acquire_owned().await {
            Ok(p) => Some(p),
            Err(_) => return,
        },
        None => None,
    };

    let (tx, mut rx) = mpsc::unbounded_channel::<Frame>();
    let ctl = Arc::new(StreamCtl::new());
    ctl.credit.store(if stream_body { STREAM_WINDOW } else { 0 }, Ordering::SeqCst);
    let mut scratch = Box::new(H2Scratch {
        view: RequestView {
            method: Slice::EMPTY,
            target: Slice::EMPTY,
            headers: std::ptr::null(),
            header_count: 0,
            body: Slice::EMPTY,
            remote_ip: Slice::EMPTY,
            flags: 0,
            remote_port: 0,
            local_ip: Slice::EMPTY,
            local_port: 0,
            connection_id: 0,
            request_id: 0,
        },
        headers: Vec::with_capacity(parts.headers.len() + 1),
    });
    let ctx = {
        let sc = &mut *scratch;
        let mut has_host = false;
        for (name, value) in parts.headers.iter() {
            if *name == http::header::COOKIE && joined_cookie.is_some() {
                continue;
            }
            has_host |= *name == http::header::HOST;
            sc.headers.push(HeaderView { name: Slice::of(name.as_str().as_bytes()), value: Slice::of(value.as_bytes()) });
        }
        if let Some(cookie) = &joined_cookie {
            sc.headers.push(HeaderView { name: Slice::of(b"cookie"), value: Slice::of(cookie) });
        }
        if !has_host {
            if let Some(authority) = &authority {
                sc.headers.push(HeaderView { name: Slice::of(b"host"), value: Slice::of(authority.as_bytes()) });
            }
        }
        sc.view = RequestView {
            method: Slice::of(parts.method.as_str().as_bytes()),
            target: Slice::of(target.as_bytes()),
            headers: sc.headers.as_ptr(),
            header_count: sc.headers.len(),
            body: if stream_body { Slice::EMPTY } else { Slice::of(&body) },
            remote_ip: Slice::of(info.ip.as_bytes()),
            flags: REQ_FLAG_KEEP_ALIVE
                | REQ_FLAG_HTTP2
                | (if info.tls { REQ_FLAG_TLS } else { 0 })
                | (if stream_body { REQ_FLAG_BODY_STREAM } else { 0 }),
            remote_port: info.port,
            local_ip: Slice::of(info.local_ip.as_bytes()),
            local_port: info.local_port,
            connection_id: info.connection_id,
            request_id,
        };
        let pending = Box::new(Pending {
            tx: tx.clone(),
            out: Vec::new(),
            keep_alive: true,
            http10: false,
            shared: sh.clone(),
            ctl: ctl.clone(),
            stream: None,
            h2: true,
            direct: None,
            _permit: permit,
        });
        sh.pending.fetch_add(1, Ordering::AcqRel);
        let handle = Box::into_raw(pending) as *mut c_void;
        unsafe { (sh.on_request)(sh.context, handle, &sc.view as *const RequestView) }
    };

    let on_data = if ctx != 0 { sh.on_data } else { None };
    let abort_cb = if ctx != 0 { sh.on_abort } else { None };
    let deliver = |bytes: &[u8], flags: u32| {
        if let Some(cb) = on_data {
            unsafe { cb(ctx, request_id, bytes.as_ptr(), bytes.len(), flags) };
        }
    };
    let mut body_open = stream_body && on_data.is_some();
    // Read from the stream, not handed over yet (no credit).
    let mut held: Option<bytes::Bytes> = None;
    let mut send: Option<h2::SendStream<bytes::Bytes>> = None;
    let mut abort_sent = false;
    let mut reset_watch = abort_cb.is_some();
    loop {
        if let Some(chunk) = held.as_mut() {
            let room = ctl.credit.load(Ordering::Acquire);
            if room > 0 {
                let piece = chunk.split_to(room.min(chunk.len()));
                ctl.credit.fetch_sub(piece.len(), Ordering::AcqRel);
                deliver(&piece, 0);
                let _ = recv.flow_control().release_capacity(piece.len());
                if chunk.is_empty() {
                    held = None;
                }
            }
        }
        let room = ctl.credit.load(Ordering::Acquire);
        let want_data = body_open && held.is_none() && room > 0;
        let wait_credit = body_open && (held.is_some() || room == 0);
        let watch_reset = reset_watch && !abort_sent;
        let wake = tokio::select! {
            biased;
            frame = rx.recv() => H2Wake::Frame(frame),
            data = recv.data(), if want_data => H2Wake::Data(data),
            _ = ctl.credit_notify.notified(), if wait_credit => H2Wake::Credit,
            // Before the response: the SendResponse; after: its SendStream.
            reset = std::future::poll_fn(|cx| match send.as_mut() {
                Some(st) => st.poll_reset(cx),
                None => respond.poll_reset(cx),
            }), if watch_reset => H2Wake::Reset(reset),
        };
        match wake {
            H2Wake::Credit => {}
            H2Wake::Data(Some(Ok(chunk))) => held = Some(chunk),
            H2Wake::Data(None) => {
                deliver(&[], DATA_FLAG_END);
                body_open = false;
            }
            H2Wake::Data(Some(Err(_))) => {
                deliver(&[], DATA_FLAG_ERROR);
                body_open = false;
            }
            H2Wake::Reset(Err(_)) => reset_watch = false,
            H2Wake::Reset(Ok(_)) => {
                // The client cancelled the stream.
                abort_sent = true;
                ctl.closed.store(true, Ordering::SeqCst);
                if body_open {
                    deliver(&[], DATA_FLAG_ERROR);
                    body_open = false;
                }
                if let Some(cb) = abort_cb {
                    unsafe { cb(ctx, request_id) };
                }
            }
            // This task holds a sender, so the channel never closes.
            H2Wake::Frame(None) => return,
            H2Wake::Frame(Some(frame @ (Frame::Data(_) | Frame::Upgrade(_)))) => {
                let data = match frame {
                    Frame::Data(d) | Frame::Upgrade(d) => d,
                    Frame::Done { .. } => unreachable!(),
                };
                let n = data.len();
                if !ctl.closed.load(Ordering::Acquire) {
                    let sent = match send.as_mut() {
                        Some(st) => h2_send(st, bytes::Bytes::from(data), false).await,
                        // The first write of a streamed response is its head.
                        None => match h2_head(&data) {
                            Some((head, head_len)) => match respond.send_response(head, false) {
                                Ok(mut st) => {
                                    let rest = bytes::Bytes::copy_from_slice(&data[head_len..]);
                                    let r = h2_send(&mut st, rest, false).await;
                                    send = Some(st);
                                    r
                                }
                                Err(e) => Err(e),
                            },
                            None => Err(h2::Error::from(h2::Reason::INTERNAL_ERROR)),
                        },
                    };
                    if sent.is_err() {
                        ctl.closed.store(true, Ordering::SeqCst);
                        if let (Some(cb), false) = (abort_cb, abort_sent) {
                            abort_sent = true;
                            unsafe { cb(ctx, request_id) };
                        }
                    }
                }
                let left = ctl.queued.fetch_sub(n, Ordering::SeqCst) - n;
                if (left <= STREAM_LOW_WATER || ctl.closed.load(Ordering::SeqCst))
                    && ctl.waiting.swap(false, Ordering::SeqCst)
                {
                    if let Some(cb) = sh.on_drain {
                        unsafe { cb(ctx) };
                    }
                }
            }
            H2Wake::Frame(Some(Frame::Done { out, trailers, abort, .. })) => {
                if abort {
                    match send.as_mut() {
                        Some(st) => st.send_reset(h2::Reason::CANCEL),
                        None => respond.send_reset(h2::Reason::CANCEL),
                    }
                } else if ctl.closed.load(Ordering::Acquire) {
                    // The client is gone; nothing to finish.
                } else if let Some(st) = send.as_mut() {
                    let _ = h2_finish(st, bytes::Bytes::from(out), &trailers).await;
                } else {
                    match h2_head(&out) {
                        Some((head, head_len)) => {
                            let body_bytes = &out[head_len..];
                            let end = body_bytes.is_empty() && trailers.is_empty();
                            if let Ok(mut st) = respond.send_response(head, end) {
                                if !end {
                                    let _ = h2_finish(&mut st, bytes::Bytes::copy_from_slice(body_bytes), &trailers).await;
                                }
                            }
                        }
                        None => respond.send_reset(h2::Reason::INTERNAL_ERROR),
                    }
                }
                break;
            }
        }
    }
    drop(scratch);
}

fn h2_reject(respond: &mut h2::server::SendResponse<bytes::Bytes>, status: u16) {
    if let Ok(head) = http::Response::builder().status(status).body(()) {
        let _ = respond.send_response(head, true);
    }
}

/// HTTP/2 response headers from the HTTP/1.1 head the managed side wrote
/// (status line and fields up to the empty line), without hop-by-hop fields.
fn h2_head(head: &[u8]) -> Option<(http::Response<()>, usize)> {
    let mut fields = [httparse::EMPTY_HEADER; MAX_HEADERS];
    let mut parsed = httparse::Response::new(&mut fields);
    let len = match parsed.parse(head) {
        Ok(httparse::Status::Complete(n)) => n,
        _ => return None,
    };
    let mut builder = http::Response::builder().status(parsed.code?);
    for h in parsed.headers.iter() {
        let n = h.name;
        if n.eq_ignore_ascii_case("connection")
            || n.eq_ignore_ascii_case("keep-alive")
            || n.eq_ignore_ascii_case("transfer-encoding")
            || n.eq_ignore_ascii_case("upgrade")
            || n.eq_ignore_ascii_case("proxy-connection")
        {
            continue;
        }
        builder = builder.header(n, h.value);
    }
    builder.body(()).ok().map(|r| (r, len))
}

/// Trailer fields from `name: value\r\n` lines.
fn h2_trailers(raw: &[u8]) -> http::HeaderMap {
    let mut map = http::HeaderMap::new();
    for line in raw.split(|&b| b == b'\n') {
        let line = trim(line);
        if let Some(colon) = line.iter().position(|&b| b == b':') {
            if let (Ok(name), Ok(value)) = (
                http::HeaderName::from_bytes(trim(&line[..colon])),
                http::HeaderValue::from_bytes(trim(&line[colon + 1..])),
            ) {
                map.append(name, value);
            }
        }
    }
    map
}

/// Sends `data` as DATA frames as HTTP/2 flow control allows.
async fn h2_send(st: &mut h2::SendStream<bytes::Bytes>, mut data: bytes::Bytes, end: bool) -> Result<(), h2::Error> {
    if data.is_empty() {
        if end {
            st.send_data(data, true)?;
        }
        return Ok(());
    }
    while !data.is_empty() {
        st.reserve_capacity(data.len());
        let capacity = match std::future::poll_fn(|cx| st.poll_capacity(cx)).await {
            Some(Ok(c)) => c,
            Some(Err(e)) => return Err(e),
            None => return Err(h2::Error::from(h2::Reason::CANCEL)),
        };
        if capacity == 0 {
            continue;
        }
        let piece = data.split_to(capacity.min(data.len()));
        st.send_data(piece, end && data.is_empty())?;
    }
    Ok(())
}

/// The rest of a response: `data`, then trailers or the end of the stream.
async fn h2_finish(st: &mut h2::SendStream<bytes::Bytes>, data: bytes::Bytes, trailers: &[u8]) -> Result<(), h2::Error> {
    if trailers.is_empty() {
        h2_send(st, data, true).await
    } else {
        h2_send(st, data, false).await?;
        st.send_trailers(h2_trailers(trailers))
    }
}

fn find_crlf(buf: &[u8]) -> Option<usize> {
    buf.windows(2).position(|w| w == b"\r\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn head(raw: &str) -> Result<Option<Head>, HeadError> {
        let mut offsets = Vec::new();
        parse_head(raw.as_bytes(), &mut offsets)
    }

    #[test]
    fn keep_alive_defaults() {
        assert!(head("GET / HTTP/1.1\r\nHost: x\r\n\r\n").unwrap().unwrap().keep_alive);
        assert!(!head("GET / HTTP/1.1\r\nConnection: close\r\n\r\n").unwrap().unwrap().keep_alive);
        assert!(!head("GET / HTTP/1.0\r\n\r\n").unwrap().unwrap().keep_alive);
        assert!(head("GET / HTTP/1.0\r\nConnection: Keep-Alive\r\n\r\n").unwrap().unwrap().keep_alive);
    }

    #[test]
    fn partial_and_offsets() {
        assert!(head("GET /a HTTP/1.1\r\nHost: x\r\n").unwrap().is_none());
        let raw = "POST /items?x=1 HTTP/1.1\r\nContent-Length: 5\r\nX-A: b\r\n\r\nhello";
        let mut offsets = Vec::new();
        let h = parse_head(raw.as_bytes(), &mut offsets).unwrap().unwrap();
        assert_eq!(&raw[h.method.0..h.method.0 + h.method.1], "POST");
        assert_eq!(&raw[h.target.0..h.target.0 + h.target.1], "/items?x=1");
        assert_eq!(h.content_length, Some(5));
        assert_eq!(&raw[h.len..], "hello");
        assert_eq!(offsets.len(), 2);
        let o = offsets[1];
        assert_eq!(&raw[o[0] as usize..(o[0] + o[1]) as usize], "X-A");
        assert_eq!(&raw[o[2] as usize..(o[2] + o[3]) as usize], "b");
    }

    #[test]
    fn connection_header_injection() {
        let head = b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
        let mut out = Vec::new();
        push_head(&mut out, head, true, false);
        assert_eq!(out, b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        out.clear();
        push_head(&mut out, head, false, true);
        assert_eq!(out, b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n");
        out.clear();
        push_head(&mut out, head, false, false);
        assert_eq!(out, head);
    }

    #[test]
    fn upgrade_requests() {
        let h = head("GET /ws HTTP/1.1\r\nConnection: keep-alive, Upgrade\r\nUpgrade: websocket\r\n\r\n").unwrap().unwrap();
        assert!(h.upgrade);
        assert!(!head("GET / HTTP/1.1\r\nUpgrade: websocket\r\n\r\n").unwrap().unwrap().upgrade);
        assert!(!head("GET / HTTP/1.1\r\nConnection: upgrade\r\n\r\n").unwrap().unwrap().upgrade);
    }

    fn run_pump(inbound: &mut Inbound, input: &[u8], credit: usize) -> (Pump, Vec<u8>, usize, bool) {
        let credit = AtomicUsize::new(credit);
        let mut cursor = 0;
        let mut got = Vec::new();
        let mut ended = false;
        let r = pump(inbound, input, &mut cursor, &credit, 0, |b, f| {
            got.extend_from_slice(b);
            ended |= f == DATA_FLAG_END;
        });
        (r, got, cursor, ended)
    }

    #[test]
    fn pump_decodes_chunked_bodies() {
        let mut inbound = Inbound::Body(BodyLeft::Chunked { state: ChunkState::Size, total: 0 });
        let input = b"5\r\nhello\r\n6\r\n world\r\n0\r\nX-T: 1\r\n\r\nGET";
        let (r, got, cursor, ended) = run_pump(&mut inbound, input, 1 << 20);
        assert_eq!(r, Pump::End);
        assert!(ended);
        assert_eq!(got, b"hello world");
        assert_eq!(&input[cursor..], b"GET");

        // Split mid-chunk: waits for input, then goes on where it stopped.
        let mut inbound = Inbound::Body(BodyLeft::Chunked { state: ChunkState::Size, total: 0 });
        let (r, got, cursor, _) = run_pump(&mut inbound, b"5\r\nhel", 1 << 20);
        assert_eq!((r, got.as_slice(), cursor), (Pump::NeedInput, &b"hel"[..], 6));
        let (r, got, _, ended) = run_pump(&mut inbound, b"lo\r\n0\r\n\r\n", 1 << 20);
        assert_eq!((r, got.as_slice(), ended), (Pump::End, &b"lo"[..], true));

        let mut bad = Inbound::Body(BodyLeft::Chunked { state: ChunkState::Size, total: 0 });
        assert_eq!(run_pump(&mut bad, b"5\r\nhelloXX", 1 << 20).0, Pump::Error);
    }

    #[test]
    fn pump_respects_credit_and_length() {
        let mut inbound = Inbound::Body(BodyLeft::Length(10));
        let (r, got, cursor, _) = run_pump(&mut inbound, b"0123456789NEXT", 4);
        assert_eq!((r, got.as_slice(), cursor), (Pump::NeedCredit, &b"0123"[..], 4));
        let (r, got, cursor, ended) = run_pump(&mut inbound, b"456789NEXT", 100);
        assert_eq!((r, got.as_slice(), cursor, ended), (Pump::End, &b"456789"[..], 6, true));

        let mut raw = Inbound::Raw;
        let (r, got, _, ended) = run_pump(&mut raw, b"abc", 100);
        assert_eq!((r, got.as_slice(), ended), (Pump::NeedInput, &b"abc"[..], false));
    }

    #[test]
    fn http1_heads_become_http2_headers() {
        let head = b"HTTP/1.1 201 Created\r\nContent-Type: text/plain\r\nConnection: close\r\nTransfer-Encoding: chunked\r\nX-A: 1\r\n\r\nbody";
        let (response, len) = h2_head(head).unwrap();
        assert_eq!(response.status(), 201);
        assert_eq!(&head[len..], b"body");
        assert_eq!(response.headers().get("content-type").unwrap(), "text/plain");
        assert_eq!(response.headers().get("x-a").unwrap(), "1");
        assert!(response.headers().get("connection").is_none());
        assert!(response.headers().get("transfer-encoding").is_none());
        assert!(h2_head(b"HTTP/1.1 200 OK\r\nX: 1\r\n").is_none());

        let trailers = h2_trailers(b"grpc-status: 0\r\ngrpc-message: ok\r\nbad line\r\n");
        assert_eq!(trailers.get("grpc-status").unwrap(), "0");
        assert_eq!(trailers.get("grpc-message").unwrap(), "ok");
        assert_eq!(trailers.len(), 2);
    }

    #[test]
    fn framing_rules() {
        let h = head("POST / HTTP/1.1\r\nTransfer-Encoding: gzip, chunked\r\n\r\n").unwrap().unwrap();
        assert!(h.chunked && h.keep_alive);
        assert_eq!(head("POST / HTTP/1.1\r\nTransfer-Encoding: gzip\r\n\r\n").unwrap_err(), HeadError::Invalid);
        let both = head("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n").unwrap().unwrap();
        assert!(both.chunked && !both.keep_alive && both.content_length.is_none());
        assert_eq!(head("POST / HTTP/1.1\r\nContent-Length: 3\r\nContent-Length: 4\r\n\r\n").unwrap_err(), HeadError::Invalid);
        assert_eq!(head("POST / HTTP/1.1\r\nContent-Length: -1\r\n\r\n").unwrap_err(), HeadError::Invalid);
        assert!(head("POST / HTTP/1.1\r\nExpect: 100-continue\r\nContent-Length: 1\r\n\r\n").unwrap().unwrap().expect_continue);
    }
}
