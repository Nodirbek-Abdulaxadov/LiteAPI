// ASP.NET Core Minimal API, default settings (console logging removed, as in
// every app here, so no app logs per request). `AspNetMinimal rust` serves the
// same app with LiteAPI's Rust listener in place of Kestrel.

using LiteAPI.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
if (args.Contains("rust"))   // Kestrel → LiteAPI's Rust listener (LITEAPI_RUST_INLINE=1: handlers on the I/O threads)
    builder.WebHost.UseLiteRust(o => o.RunHandlersInline = Environment.GetEnvironmentVariable("LITEAPI_RUST_INLINE") == "1");
// Experiment: Kestrel's own inline mode (as TechEmpower runs it), to compare with LITEAPI_RUST_INLINE.
if (Environment.GetEnvironmentVariable("KESTREL_INLINE") == "1")
    builder.WebHost.UseSockets(o => o.UnsafePreferInlineScheduling = true);

var app = builder.Build();

app.MapGet("/plaintext", () => BenchData.Hello);
app.MapGet("/json", () => new Message(BenchData.Hello));
app.MapGet("/items", () => BenchData.Items);
app.MapGet("/users/{id}", (int id) => BenchData.UserById(id));
app.MapGet("/search", (string q, int page) => BenchData.Search(q, page));
app.MapPost("/users", (CreateUserRequest body) => BenchData.Create(body));

app.Run($"http://127.0.0.1:{BenchData.Port()}");
