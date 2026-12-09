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
}
