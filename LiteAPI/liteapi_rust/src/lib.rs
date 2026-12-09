//! LiteAPI native HTTP/1.1 listener — ABI v3.
//!
//! Rust owns the sockets: a tokio multi-thread runtime (I/O workers: half the
//! logical cores by default) accepts connections, parses HTTP/1.1 with `httparse` and
//! hands each request to the managed host as a zero-copy [`RequestView`] that
//! points straight into the connection's buffers. The managed side answers
//! **asynchronously** with [`liteapi_complete`]: no thread waits for a handler,
//! and an `await`ing handler costs nothing on the Rust side.
//!
//! ## ABI (version 3)
//! - `liteapi_abi_version() -> u32`
//! - `liteapi_start(cfg, on_request) -> i32` — binds and starts serving, then returns.
//! - `liteapi_complete(handle, head, head_len, body, body_len, flags) -> i32`
//! - `liteapi_stop(drain_timeout_ms) -> i32`
//!
//! Every `on_request(handle, view)` must be answered by exactly one
//! `liteapi_complete(handle, ...)`. Until then the view, its headers and its
//! body stay valid (the connection does not touch its buffers while a request
//! is out); after it, none of them may be read.
//!
//! The managed side writes the status line and headers (`head`, ending in an
//! empty line) and the body; Rust copies both once into the connection's
//! output buffer, adds `Connection: close` / `keep-alive` when the connection
//! state calls for it, and batches pipelined responses into one write.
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

use std::ffi::c_void;
use std::io;
use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpSocket, TcpStream};
use tokio::runtime::Runtime;
use tokio::sync::{oneshot, watch, OwnedSemaphorePermit, Semaphore};

/// Bumped whenever a struct layout or a signature below changes. The managed
/// host refuses to start against a native library with a different number.
pub const ABI_VERSION: u32 = 3;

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

/// `RequestView::flags`
pub const REQ_FLAG_KEEP_ALIVE: u32 = 1;
pub const REQ_FLAG_HTTP10: u32 = 2;
/// `liteapi_complete` flags
pub const COMPLETE_FLAG_CLOSE: u32 = 1;

pub const OK: i32 = 0;
pub const ERR_ARGS: i32 = -1;
pub const ERR_ABI: i32 = -2;
pub const ERR_RUNNING: i32 = -3;
pub const ERR_RUNTIME: i32 = -4;
pub const ERR_BIND: i32 = -5;
pub const ERR_NOT_RUNNING: i32 = -6;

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
}

pub type OnRequest = unsafe extern "C" fn(handle: *mut c_void, view: *const RequestView);

// ── Settings ────────────────────────────────────────────────────────────────

#[derive(Clone)]
struct Settings {
    addr: String,
    worker_threads: usize,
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
    runtime: Runtime,
    shutdown_tx: watch::Sender<bool>,
    shared: Arc<Shared>,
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
    tx: oneshot::Sender<Done>,
    /// The connection's output buffer, lent for the response to be appended.
    out: Vec<u8>,
    keep_alive: bool,
    http10: bool,
    shared: Arc<Shared>,
    _permit: Option<OwnedSemaphorePermit>,
}

struct Done {
    out: Vec<u8>,
    close: bool,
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

    let mut slot = SERVER.lock().unwrap_or_else(|p| p.into_inner());
    if slot.is_some() {
        eprintln!("liteapi_start: a listener is already running in this process");
        return ERR_RUNNING;
    }

    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .worker_threads(settings.worker_threads)
        .thread_name("liteapi-io")
        .enable_io()
        .enable_time()
        .build()
    {
        Ok(rt) => rt,
        Err(err) => {
            eprintln!("liteapi_start: failed to build the I/O runtime: {err}");
            return ERR_RUNTIME;
        }
    };

    let listener = match runtime.block_on(bind(&settings)) {
        Ok(l) => l,
        Err(err) => {
            eprintln!("liteapi_start: failed to bind {}: {err}", settings.addr);
            return ERR_BIND;
        }
    };
    let local = listener.local_addr().map(|a| a.to_string()).unwrap_or_else(|_| settings.addr.clone());

    let (shutdown_tx, shutdown_rx) = watch::channel(false);
    let limiter = (settings.max_concurrent > 0).then(|| Arc::new(Semaphore::new(settings.max_concurrent)));
    let workers = settings.worker_threads;
    let shared = Arc::new(Shared {
        on_request,
        s: settings,
        limiter,
        shutdown: shutdown_rx,
        stopping: AtomicBool::new(false),
        connections: AtomicUsize::new(0),
        pending: AtomicUsize::new(0),
    });

    runtime.spawn(accept_loop(listener, shared.clone()));
    println!("LiteAPI.rs(v3) running on: {local} ({workers} I/O threads)");

    *slot = Some(Server { runtime, shutdown_tx, shared });
    OK
}

/// Answers a request handed out by `on_request`. `head` is the status line
/// and headers ending in an empty line; `body` follows it. Both are copied
/// before this returns.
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
    let p = *Box::from_raw(handle as *mut Pending);
    let head = bytes(head, head_len);
    let body = bytes(body, body_len);

    let close = !p.keep_alive || (flags & COMPLETE_FLAG_CLOSE) != 0 || p.shared.stopping.load(Ordering::Acquire);

    let mut out = p.out;
    out.reserve(head.len() + body.len() + 32);

    let connection_header: Option<&[u8]> = if close && !p.http10 {
        Some(b"Connection: close\r\n")
    } else if !close && p.http10 {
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
    out.extend_from_slice(body);

    // Count down before waking the connection: once this is visible the
    // managed side has stopped reading the view.
    p.shared.pending.fetch_sub(1, Ordering::AcqRel);
    let _ = p.tx.send(Done { out, close });
    OK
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
            server.runtime.shutdown_timeout(Duration::from_millis(250));
        } else {
            // The managed side still reads views that point into connection
            // buffers; dropping the runtime would free them under it.
            eprintln!("liteapi_stop: {pending} request(s) still in the managed handler; leaving the I/O runtime alive");
            std::mem::forget(server.runtime);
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

async fn accept_loop(listener: TcpListener, sh: Arc<Shared>) {
    let mut shutdown = sh.shutdown.clone();
    loop {
        tokio::select! {
            biased;
            _ = shutdown.changed() => break,
            accepted = listener.accept() => match accepted {
                Ok((stream, peer)) => {
                    sh.connections.fetch_add(1, Ordering::AcqRel);
                    let conn_shared = sh.clone();
                    tokio::spawn(async move {
                        let _guard = ConnGuard(conn_shared.clone());
                        serve(stream, peer, conn_shared).await;
                    });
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

async fn serve(mut stream: TcpStream, peer: SocketAddr, sh: Arc<Shared>) {
    let _ = stream.set_nodelay(true);
    let ip = peer.ip().to_string();
    let s = &sh.s;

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

        let rx = {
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
            };

            let (tx, rx) = oneshot::channel::<Done>();
            let pending = Box::new(Pending {
                tx,
                out: std::mem::take(&mut out),
                keep_alive: head.keep_alive,
                http10: head.http10,
                shared: sh.clone(),
                _permit: permit,
            });
            sh.pending.fetch_add(1, Ordering::AcqRel);
            let handle = Box::into_raw(pending) as *mut c_void;
            unsafe { (sh.on_request)(handle, &sc.view as *const RequestView) };
            rx
        };

        let done = match rx.await {
            Ok(done) => done,
            Err(_) => return,
        };
        out = done.out;

        // ── 4. Next request ─────────────────────────────────────────────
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

        if done.close {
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
