public class LiteServerOptions
{
    /// <summary>
    /// Maximum number of requests processed concurrently; <c>0</c> (the
    /// default) means no limit, as in Kestrel. Counts requests, not
    /// connections: idle keep-alive connections never use a slot, and a
    /// request over the limit waits for one instead of being refused.
    /// </summary>
    public int MaxConcurrentRequests { get; set; }

    /// <summary>
    /// Maximum allowed request body size in bytes. If exceeded, returns 413.
    /// When null, no limit is enforced.
    /// </summary>
    public long? MaxRequestBodyBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Rust listener only. When true, a request's middleware and handler start
    /// on the I/O thread that read it instead of being queued to the .NET
    /// thread pool: one thread hop less per request, which is the fastest
    /// option for short handlers. A handler that blocks (long CPU work, a
    /// synchronous wait) then holds up other connections on that I/O thread, so
    /// leave this off unless handlers are short or await their I/O.
    /// </summary>
    public bool RunHandlersInline { get; set; }

    /// <summary>
    /// Rust listener: request bodies up to this size are read in full before the handler runs;
    /// larger ones, and chunked ones, stream into <see cref="LiteAPI.Http.LiteRequest.BodyStream"/>
    /// as it is read, with backpressure. Default 256 KiB.
    /// </summary>
    public long MaxBufferedRequestBodyBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// Rust listener: the certificate for <c>https://</c> addresses in <c>LITEAPI_RUST_ADDR</c>
    /// (TLS 1.2/1.3, rustls). Its key must be exportable:
    /// <c>X509Certificate2.CreateFromPemFile(cert, key)</c>, or a PFX loaded with
    /// <c>X509KeyStorageFlags.Exportable</c>.
    /// </summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? ServerCertificate { get; set; }

    /// <summary>Rust listener: HTTP/2 over TLS (ALPN <c>h2</c>) and cleartext with prior knowledge (h2c). Default: true.</summary>
    public bool EnableHttp2 { get; set; } = true;

    /// <summary>Rust listener: intermediate certificates sent after <see cref="ServerCertificate"/>.</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2Collection? ServerCertificateChain { get; set; }
}
