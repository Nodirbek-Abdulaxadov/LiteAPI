//! LiteAPI native HTTP/1.1 listener — ABI v4.
//!
//! Rust owns the sockets: tokio runtimes (I/O threads: half the logical cores
//! by default; see "Runtime layout" below) accept connections, parses HTTP/1.1 with `httparse` and
//! hands each request to the managed host as a zero-copy [`RequestView`] that
//! points straight into the connection's buffers. The managed side answers
//! **asynchronously** with [`liteapi_complete`]: no thread waits for a handler,
//! and an `await`ing handler costs nothing on the Rust side.
//!
//! ## ABI (version 4)
//! - `liteapi_abi_version() -> u32`
//! - `liteapi_start(cfg, on_request) -> i32` — binds and starts serving, then returns.
//! - `liteapi_complete(handle, head, head_len, body, body_len, flags) -> i32`
//! - `liteapi_begin(handle, head, head_len, flags) -> i32`, `liteapi_write(handle, data, len) -> i32`,
//!   `liteapi_end(handle, flags) -> i32` — a streamed response
//! - `liteapi_stop(drain_timeout_ms) -> i32`
//!
//! Every `on_request(handle, view)` is answered either by exactly one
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
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpSocket, TcpStream};
use tokio::runtime::{Handle, Runtime};
use tokio::sync::{mpsc, oneshot, watch, OwnedSemaphorePermit, Semaphore};

/// Bumped whenever a struct layout or a signature below changes. The managed
/// host refuses to start against a native library with a different number.
pub const ABI_VERSION: u32 = 4;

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
/// A streamed response past this much unsent output makes `liteapi_write` return `WRITE_WAIT`.
const STREAM_HIGH_WATER: usize = 256 * 1024;
/// ... and `on_drain` comes once it is back under this.
const STREAM_LOW_WATER: usize = 64 * 1024;

/// `RequestView::flags`
pub const REQ_FLAG_KEEP_ALIVE: u32 = 1;
pub const REQ_FLAG_HTTP10: u32 = 2;
/// `liteapi_complete` / `liteapi_begin` / `liteapi_end` flags: close the connection afterwards.
pub const COMPLETE_FLAG_CLOSE: u32 = 1;
/// `liteapi_complete` / `liteapi_end`: drop the connection without sending (the rest of) this response.
pub const COMPLETE_FLAG_ABORT: u32 = 2;
/// `liteapi_begin`: frame each write as an HTTP/1.1 chunk (the head says `Transfer-Encoding: chunked`).
pub const BEGIN_FLAG_CHUNKED: u32 = 4;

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
    pub addr: Slice,
    pub worker_threads: u32,
    pub max_concurrent: u32,
    pub max_body_bytes: u64,
    pub max_header_bytes: u32,
    pub read_timeout_ms: u32,
    pub idle_timeout_ms: u32,
    pub backlog: u32,
    /// Optional: the client of a request with a non-zero context went away.
    pub on_abort: Option<OnAbort>,
    /// Optional: a streamed response that got `WRITE_WAIT` may write again.
    pub on_drain: Option<OnDrain>,
}

/// Returns a context value for `on_abort` / `on_drain` (0: none).
pub type OnRequest = unsafe extern "C" fn(handle: *mut c_void, view: *const RequestView) -> usize;
pub type OnAbort = unsafe extern "C" fn(ctx: usize, request_id: u64);
pub type OnDrain = unsafe extern "C" fn(ctx: usize);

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

#[derive(Clone)]
struct Settings {
    addr: String,
    worker_threads: usize,
    mode: RuntimeMode,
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
    on_request: OnRequest,
    on_abort: Option<OnAbort>,
    on_drain: Option<OnDrain>,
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

struct Server {
    io: Io,
    shutdown_tx: watch::Sender<bool>,
    shared: Arc<Shared>,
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

static SERVER: Mutex<Option<Server>> = Mutex::new(None);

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
    /// The response is complete: append `out` and go on (or close).
    Done { out: Vec<u8>, close: bool },
}

/// Per connection, shared with the managed side while a response streams.
struct StreamCtl {
    /// Streamed bytes not written to the socket yet.
    queued: AtomicUsize,
    /// `liteapi_write` returned `WRITE_WAIT`; the connection owes an `on_drain`.
    waiting: AtomicBool,
    /// A write to the client failed: further writes are refused.
    closed: AtomicBool,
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

/// Binds and starts serving on a new runtime, then returns. One server per
/// process at a time; it may be started again after `liteapi_stop`.
///
/// # Safety
/// `cfg` is null or points to a valid `ListenerConfig`; `on_request` stays
/// callable until `liteapi_stop` returns.
#[no_mangle]
pub unsafe extern "C" fn liteapi_start(cfg: *const ListenerConfig, on_request: Option<OnRequest>) -> i32 {
    let Some(on_request) = on_request else {
        eprintln!("liteapi_start: on_request callback is null");
        return ERR_ARGS;
    };

    let settings = match Settings::resolve(cfg) {
        Ok(s) => s,
        Err(code) => return code,
    };
    let (on_abort, on_drain) = if cfg.is_null() { (None, None) } else { ((*cfg).on_abort, (*cfg).on_drain) };

    let mut slot = SERVER.lock().unwrap_or_else(|p| p.into_inner());
    if slot.is_some() {
        eprintln!("liteapi_start: a listener is already running in this process");
        return ERR_RUNNING;
    }

    let io = match Io::start(settings.mode, settings.worker_threads) {
        Ok(io) => io,
        Err(err) => {
            eprintln!("liteapi_start: failed to build the I/O runtime: {err}");
            return ERR_RUNTIME;
        }
    };

    // Bound inside the first runtime: the listener registers with its driver.
    let first = io.first();
    let listener = match first.block_on(bind(&settings)) {
        Ok(l) => l,
        Err(err) => {
            eprintln!("liteapi_start: failed to bind {}: {err}", settings.addr);
            io.shutdown();
            return ERR_BIND;
        }
    };
    let local = listener.local_addr().map(|a| a.to_string()).unwrap_or_else(|_| settings.addr.clone());

    let (shutdown_tx, shutdown_rx) = watch::channel(false);
    let limiter = (settings.max_concurrent > 0).then(|| Arc::new(Semaphore::new(settings.max_concurrent)));
    let workers = settings.worker_threads;
    let mode = settings.mode;
    let shared = Arc::new(Shared {
        on_request,
        on_abort,
        on_drain,
        next_connection_id: AtomicU64::new(0),
        s: settings,
        limiter,
        shutdown: shutdown_rx,
        stopping: AtomicBool::new(false),
        connections: AtomicUsize::new(0),
        pending: AtomicUsize::new(0),
    });

    first.spawn(accept_loop(listener, shared.clone(), io.dealer()));
    println!("LiteAPI.rs(v4) running on: {local} ({workers} I/O threads, {})", mode.name());

    *slot = Some(Server { io, shutdown_tx, shared });
    OK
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
    let close = abort || !p.keep_alive || (flags & COMPLETE_FLAG_CLOSE) != 0 || p.shared.stopping.load(Ordering::Acquire);

    let mut out = p.out;
    if !abort {
        let head = bytes(head, head_len);
        let body = bytes(body, body_len);
        out.reserve(head.len() + body.len() + 32);
        push_head(&mut out, head, close, p.http10);
        out.extend_from_slice(body);
    }

    // Count down before waking the connection: once this is visible the
    // managed side has stopped reading the view.
    p.shared.pending.fetch_sub(1, Ordering::AcqRel);
    let _ = p.tx.send(Frame::Done { out, close });
    OK
}

/// Starts a streamed response: `head` goes out now (behind any pipelined
/// responses before it). With `BEGIN_FLAG_CHUNKED` each `liteapi_write` is sent
/// as one chunk; otherwise as it is (the head carries `Content-Length`, or
/// `COMPLETE_FLAG_CLOSE` ends the body by closing). The view is released.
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
    let close = !p.keep_alive || (flags & COMPLETE_FLAG_CLOSE) != 0 || p.shared.stopping.load(Ordering::Acquire);
    p.stream = Some(Streaming { chunked: (flags & BEGIN_FLAG_CHUNKED) != 0, close });
    let mut out = std::mem::take(&mut p.out);
    push_head(&mut out, bytes(head, head_len), close, p.http10);
    queue(p, out)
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
    queue(p, frame)
}

/// Ends a streamed response (chunked: sends the last chunk) and releases the
/// handle. `COMPLETE_FLAG_ABORT` drops the connection instead.
///
/// # Safety
/// `handle` is after `liteapi_begin`; it is invalid once this returns.
#[no_mangle]
pub unsafe extern "C" fn liteapi_end(handle: *mut c_void, flags: u32) -> i32 {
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
    let tail = if st.chunked && !abort { b"0\r\n\r\n".to_vec() } else { Vec::new() };
    p.shared.pending.fetch_sub(1, Ordering::AcqRel);
    let _ = p.tx.send(Frame::Done { out: tail, close });
    OK
}

/// Hands streamed bytes to the connection; see `liteapi_write` for the result.
fn queue(p: &Pending, data: Vec<u8>) -> i32 {
    let ctl = &p.ctl;
    if ctl.closed.load(Ordering::Acquire) {
        return ERR_CLOSED;
    }
    let n = data.len();
    let queued = ctl.queued.fetch_add(n, Ordering::SeqCst) + n;
    if p.tx.send(Frame::Data(data)).is_err() {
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
/// then shuts the runtime down. Blocks the calling thread while it drains.
#[no_mangle]
pub extern "C" fn liteapi_stop(drain_timeout_ms: u32) -> i32 {
    let server = {
        let mut slot = SERVER.lock().unwrap_or_else(|p| p.into_inner());
        slot.take()
    };
    let Some(server) = server else {
        return ERR_NOT_RUNNING;
    };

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

async fn bind(s: &Settings) -> io::Result<TcpListener> {
    let addr = resolve_addr(&s.addr)?;
    let socket = if addr.is_ipv4() { TcpSocket::new_v4()? } else { TcpSocket::new_v6()? };
    // SO_REUSEADDR on Windows lets another process take the port; elsewhere
    // it only lets a restart bind past TIME_WAIT.
    #[cfg(not(windows))]
    socket.set_reuseaddr(true)?;
    socket.bind(addr)?;
    socket.listen(s.backlog)
}

async fn accept_loop(listener: TcpListener, sh: Arc<Shared>, dealer: Option<Vec<Handle>>) {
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
                                handle.spawn(async move {
                                    let _guard = guard;
                                    if let Ok(stream) = TcpStream::from_std(std_stream) {
                                        serve(stream, peer, conn_shared).await;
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
                            tokio::spawn(async move {
                                let _guard = guard;
                                serve(stream, peer, conn_shared).await;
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
                }
            }
        } else if name.eq_ignore_ascii_case("expect") {
            expect_continue = trim(h.value).eq_ignore_ascii_case(b"100-continue");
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
    }))
}

enum Read {
    Data,
    Closed,
}

async fn read_more(
    stream: &mut TcpStream,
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

async fn write_out(stream: &mut TcpStream, out: &mut Vec<u8>, timeout: Duration) -> bool {
    if out.is_empty() {
        return true;
    }
    let ok = matches!(tokio::time::timeout(timeout, stream.write_all(out)).await, Ok(Ok(())));
    out.clear();
    if out.capacity() > RETAIN_LIMIT {
        out.shrink_to(READ_CHUNK);
    }
    ok
}

async fn reject(stream: &mut TcpStream, out: &mut Vec<u8>, status: &str, message: &str, timeout: Duration) {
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
    Peer(bool),
}

async fn serve(mut stream: TcpStream, peer: SocketAddr, sh: Arc<Shared>) {
    let _ = stream.set_nodelay(true);
    let ip = peer.ip().to_string();
    let (local_ip, local_port) = match stream.local_addr() {
        Ok(a) => (a.ip().to_string(), a.port() as u32),
        Err(_) => (String::new(), 0),
    };
    let connection_id = sh.next_connection_id.fetch_add(1, Ordering::Relaxed) + 1;
    let mut request_seq: u64 = 0;
    let s = &sh.s;
    // One channel per connection; each request's handle carries a sender.
    let (tx, mut rx) = mpsc::unbounded_channel::<Frame>();
    let ctl = Arc::new(StreamCtl {
        queued: AtomicUsize::new(0),
        waiting: AtomicBool::new(false),
        closed: AtomicBool::new(false),
    });

    let mut inbuf: Vec<u8> = Vec::with_capacity(READ_CHUNK);
    let mut start = 0usize; // first unconsumed byte of `inbuf`
    let mut out: Vec<u8> = Vec::with_capacity(READ_CHUNK);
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
        let end; // first byte after this request

        if let Some(cl) = head.content_length {
            if s.max_body_bytes > 0 && cl > s.max_body_bytes {
                let msg = format!("Request body exceeds limit ({} bytes).", s.max_body_bytes);
                reject(&mut stream, &mut out, "413 Payload Too Large", &msg, s.read_timeout).await;
                return;
            }
            let Ok(cl) = usize::try_from(cl) else {
                reject(&mut stream, &mut out, "413 Payload Too Large", "Request body too large.", s.read_timeout).await;
                return;
            };
            end = body_at + cl;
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
        } else if head.chunked {
            if head.expect_continue && inbuf.len() == body_at {
                out.extend_from_slice(b"HTTP/1.1 100 Continue\r\n\r\n");
                if !write_out(&mut stream, &mut out, s.read_timeout).await {
                    return;
                }
            }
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
        } else {
            end = body_at;
        }

        // ── 3. Hand the request over ────────────────────────────────────
        // `inbuf` does not change again until the response comes back, so
        // the pointers below stay valid for the managed side.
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
                body: if head.chunked { Slice::of(&chunked_body) } else { at((head.len, end - body_at)) },
                remote_ip: Slice::of(ip.as_bytes()),
                flags: (if head.keep_alive { REQ_FLAG_KEEP_ALIVE } else { 0 })
                    | (if head.http10 { REQ_FLAG_HTTP10 } else { 0 }),
                remote_port: peer.port() as u32,
                local_ip: Slice::of(local_ip.as_bytes()),
                local_port,
                connection_id,
                request_id,
            };

            ctl.queued.store(0, Ordering::SeqCst);
            let pending = Box::new(Pending {
                tx: tx.clone(),
                out: std::mem::take(&mut out),
                keep_alive: head.keep_alive,
                http10: head.http10,
                shared: sh.clone(),
                ctl: ctl.clone(),
                stream: None,
                _permit: permit,
            });
            sh.pending.fetch_add(1, Ordering::AcqRel);
            let handle = Box::into_raw(pending) as *mut c_void;
            unsafe { (sh.on_request)(handle, &sc.view as *const RequestView) }
        };

        // ── 4. Wait for the response; stream it when it is streamed ────────
        let abort_cb = if ctx != 0 { sh.on_abort } else { None };
        let mut watch_peer = abort_cb.is_some();
        let mut abort_sent = false;
        let done_close;
        loop {
            let wake = tokio::select! {
                biased;
                frame = rx.recv() => Wake::Frame(frame),
                closed = peer_closed(&stream), if watch_peer => Wake::Peer(closed),
            };
            match wake {
                Wake::Frame(Some(Frame::Done { out: tail, close })) => {
                    if out.capacity() == 0 {
                        out = tail;
                    } else {
                        out.extend_from_slice(&tail);
                    }
                    done_close = close;
                    break;
                }
                Wake::Frame(Some(Frame::Data(mut data))) => {
                    let n = data.len();
                    if !ctl.closed.load(Ordering::Acquire) {
                        let ok = matches!(tokio::time::timeout(s.read_timeout, stream.write_all(&data)).await, Ok(Ok(())));
                        if !ok {
                            ctl.closed.store(true, Ordering::SeqCst);
                            watch_peer = false;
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
                    data.clear();
                    if out.capacity() == 0 {
                        out = data;
                    }
                }
                // This task holds a sender, so the channel never closes.
                Wake::Frame(None) => return,
                Wake::Peer(closed) => {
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
            }
        }

        // ── 5. Next request ─────────────────────────────────────────────
        start = end;
        if start == inbuf.len() {
            inbuf.clear();
            start = 0;
            if inbuf.capacity() > RETAIN_LIMIT {
                inbuf.shrink_to(READ_CHUNK);
            }
        }
        if chunked_body.capacity() > RETAIN_LIMIT {
            chunked_body = Vec::new();
        }

        if done_close || ctl.closed.load(Ordering::Acquire) {
            let _ = write_out(&mut stream, &mut out, s.read_timeout).await;
            let _ = stream.shutdown().await;
            return;
        }
        if out.len() >= FLUSH_THRESHOLD && !write_out(&mut stream, &mut out, s.read_timeout).await {
            return;
        }
        first = false;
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
