using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using LiteAPI.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace LiteAPI.AspNetCore.Tests;

/// <summary>A test that needs the liteapi_rust native library; skipped where it is not built.</summary>
public sealed class NativeFactAttribute : FactAttribute
{
    // Project-reference consumers get the native next to the test assembly.
    public static readonly bool NativeAvailable =
        new[] { "libliteapi_rust.so", "liteapi_rust.dll", "libliteapi_rust.dylib" }
            .Any(name => File.Exists(Path.Combine(AppContext.BaseDirectory, name)));

    public NativeFactAttribute()
    {
        if (!NativeAvailable)
            Skip = "liteapi_rust native library not built for this platform.";
    }
}

[CollectionDefinition("LiteRustServer")]
public sealed class LiteRustServerCollection : ICollectionFixture<ServerFixture>;

public sealed record Item(string Name, int Count);

/// <summary>
/// One ASP.NET Core app on the Rust listener for the whole test run (one
/// listener per process). Tests that need to hold a handler mid-way swap in a
/// fresh gate before their request.
/// </summary>
public sealed class ServerFixture : IAsyncLifetime
{
    private WebApplication? _app;

    public int Port { get; private set; }
    public HttpClient Client { get; } = new();

    public TaskCompletionSource Gate { get; set; } = NewSignal();
    public TaskCompletionSource HandlerStarted { get; set; } = NewSignal();
    public TaskCompletionSource Aborted { get; set; } = NewSignal();
    public TaskCompletionSource Completed { get; set; } = NewSignal();

    public static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Uri Url(string path) => new($"http://127.0.0.1:{Port}{path}");

    public async Task InitializeAsync()
    {
        if (!NativeFactAttribute.NativeAvailable) return;
        Port = FreePort();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseLiteRust();
        var app = builder.Build();
        Map(app);
        app.Urls.Add($"http://127.0.0.1:{Port}");
        await app.StartAsync();
        _app = app;
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    private void Map(WebApplication app)
    {
        app.UseWebSockets();

        // Echoes every message back, until the client closes.
        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                    return;
                }
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                await ws.SendAsync(message.ToArray(), r.MessageType, true, CancellationToken.None);
                message.SetLength(0);
            }
        });

        // Reads the whole body as a stream: its length and SHA-256.
        app.MapPost("/upload", async (HttpRequest request) =>
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[16 * 1024];
            long length = 0;
            int n;
            while ((n = await request.Body.ReadAsync(buffer)) > 0)
            {
                sha.AppendData(buffer, 0, n);
                length += n;
            }
            return $"{length}:{Convert.ToHexString(sha.GetHashAndReset())}";
        });

        app.MapPost("/ignore-body", () => "ignored");

        app.MapGet("/text", () => "hello");
        app.MapGet("/json", () => new { name = "lite", n = 42 });
        app.MapPost("/echo", (Item item) => item with { Count = item.Count + 1 });
        app.MapGet("/items/{id:int}", (int id, string? q) => $"{id}:{q}");
        app.MapGet("/header", (HttpRequest request) => request.Headers["X-Test"].ToString());
        app.MapGet("/conn", (HttpContext ctx) =>
            $"{ctx.Connection.RemoteIpAddress}|{ctx.Connection.RemotePort}|{ctx.Connection.LocalIpAddress}|{ctx.Connection.LocalPort}|{ctx.Connection.Id}");
        app.MapMethods("/head", ["GET", "HEAD"], () => "hello");
        app.MapGet("/throw", string () => throw new InvalidOperationException("boom"));
        app.MapGet("/status", () => Results.StatusCode(418));
        app.MapGet("/empty", () => Results.NoContent());

        app.MapGet("/sse", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: 1\n\n");
            await ctx.Response.Body.FlushAsync();
            await Gate.Task;
            await ctx.Response.WriteAsync("data: 2\n\n");
        });

        app.MapGet("/big", async (HttpContext ctx, int kb) =>
        {
            var data = Pattern(kb * 1024);
            for (var at = 0; at < data.Length; at += 32 * 1024)
                await ctx.Response.Body.WriteAsync(data.AsMemory(at, Math.Min(32 * 1024, data.Length - at)));
        });

        // SendFileAsync of the file at `path` (a test's own temp file), whole or a part.
        app.MapGet("/send-file", (HttpContext ctx, string path, long offset, long? count) =>
            ctx.Response.SendFileAsync(path, offset, count));

        app.MapGet("/sized", async (HttpContext ctx) =>
        {
            ctx.Response.ContentLength = 10;
            ctx.Features.GetRequiredFeature<IHttpResponseBodyFeature>().DisableBuffering();
            await ctx.Response.Body.WriteAsync("01234"u8.ToArray());
            await ctx.Response.Body.FlushAsync();
            await ctx.Response.Body.WriteAsync("56789"u8.ToArray());
        });

        app.MapGet("/complete-early", async (HttpContext ctx) =>
        {
            await ctx.Response.WriteAsync("done");
            await ctx.Response.CompleteAsync();
            await Gate.Task;
        });

        app.MapGet("/slow", async (HttpContext ctx) =>
        {
            ctx.RequestAborted.Register(() => Aborted.TrySetResult());
            HandlerStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });

        app.MapGet("/abort", (HttpContext ctx) => ctx.Abort());

        app.MapGet("/callbacks", (HttpContext ctx) =>
        {
            ctx.Response.OnStarting(() =>
            {
                ctx.Response.Headers["X-Started"] = "yes";
                return Task.CompletedTask;
            });
            ctx.Response.OnCompleted(() =>
            {
                Completed.TrySetResult();
                return Task.CompletedTask;
            });
            return "ok";
        });
    }
}
