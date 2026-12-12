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
// Experiment: TLS on both servers with a throwaway self-signed certificate made
// in memory (BENCH_TLS=1), for https:// addresses in ASPNETCORE_URLS.
if (Environment.GetEnvironmentVariable("BENCH_TLS") == "1")
{
    using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
        "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
    using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    // Through PFX: on Windows SChannel refuses the ephemeral key CreateSelfSigned
    // makes, and LiteAPI needs the key exportable to hand it to the listener.
    var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
        selfSigned.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null,
        System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable);
    builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
    builder.Services.Configure<LiteRustServerOptions>(o => o.ServerCertificate = cert);
}

var app = builder.Build();

app.MapGet("/plaintext", () => BenchData.Hello);
app.MapGet("/json", () => new Message(BenchData.Hello));
app.MapGet("/items", () => BenchData.Items);
app.MapGet("/users/{id}", (int id) => BenchData.UserById(id));
app.MapGet("/search", (string q, int page) => BenchData.Search(q, page));
app.MapPost("/users", (CreateUserRequest body) => BenchData.Create(body));

if (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is { Length: > 0 })
    app.Run();
else
    app.Run($"http://127.0.0.1:{BenchData.Port()}");
