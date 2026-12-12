using System.Net;
using System.Net.Sockets;
using System.Text;
using LiteAPI.Http;

// End-to-end tests of the Rust listener (ABI v3): a real socket, raw HTTP/1.1
// bytes in and out. They need the native library next to the test assembly
// (build it with scripts/build-rust-native.* or `cargo build --release` in
// LiteAPI/liteapi_rust); without it they are skipped, not failed.

/// <summary>A fact that is skipped when the native listener library is not built.</summary>
public sealed class RustListenerFactAttribute : FactAttribute
{
    // The test project is a ProjectReference consumer: P/Invoke finds the
    // native next to the test assembly, nowhere else.
    public static readonly bool NativeAvailable =
        new[] { "libliteapi_rust.so", "liteapi_rust.dll", "libliteapi_rust.dylib" }
            .Any(name => File.Exists(Path.Combine(AppContext.BaseDirectory, name)));

    public RustListenerFactAttribute()
    {
        if (!NativeAvailable)
            Skip = "liteapi_rust native library not built for this platform.";
    }
}

[CollectionDefinition("RustListener", DisableParallelization = true)]
public sealed class RustListenerCollection { }

public record EchoBody(int Id, string Name);

/// <summary>Starts one listener (one per process at a time) with a set of test routes.</summary>
public class RustListenerFixture : IAsyncLifetime
{
    /// <summary>16 MiB: more than a socket takes at once, so a direct write leaves the rest to the connection.</summary>
    public static readonly string BigText = string.Concat(Enumerable.Repeat("0123456789abcdef", 1024 * 1024));

    public int Port { get; private set; }
    private LiteWebApplication? _app;
    private Task? _run;

    protected virtual bool Inline => false;

    public async Task InitializeAsync()
    {
        if (!RustListenerFactAttribute.NativeAvailable) return;

        Port = RawHttp.FreePort();
        Environment.SetEnvironmentVariable("LITEAPI_RUST_ADDR", $"127.0.0.1:{Port}");

        _app = LiteWebApplication.CreateBuilder([]).Build();
        _app.Use(async (ctx, next) =>
        {
            await next();
            ctx.SetResponseHeader("X-Mw", "1");
        });

        _app.Get("/ping", () => Response.Text("pong"));
        _app.Get("/json", () => Response.OkJson(new { id = 7, name = "seven" }));
        _app.Get("/items/{id}", (int id) => Response.Text($"item {id}"));
        _app.Get("/search", ([FromQuery] string q) => Response.Text($"q={q}"));
        _app.Get("/header", (LiteRequest req) => Response.Text(req.Headers.TryGetValue("X-Test", out var v) ? v : "-"));
        _app.Get("/delay", async () =>
        {
            await Task.Delay(20);
            return Response.Text("late");
        });
        _app.Get("/boom", Response () => throw new InvalidOperationException("boom"));
        _app.Get("/big", () => Response.Text(BigText));
        _app.Post("/echo", ([FromBody] EchoBody body) => Response.OkJson(body));
        _app.Post("/raw", async (LiteRequest req) =>
        {
            using var reader = new StreamReader(req.BodyStream);
            return Response.Text(await reader.ReadToEndAsync());
        });

        _run = _app.RunWithRustAsync(new LiteServerOptions { MaxRequestBodyBytes = 1024, RunHandlersInline = Inline });
        await RawHttp.WaitForPortAsync(Port, _run);
    }

    public async Task DisposeAsync()
    {
        if (_app is null || _run is null) return;
        _app.StopAsync();
        await _run.WaitAsync(TimeSpan.FromSeconds(20));
    }
}

public sealed class InlineRustListenerFixture : RustListenerFixture
{
    protected override bool Inline => true;
}

[Collection("RustListener")]
public class RustListenerTests(RustListenerFixture fixture) : IClassFixture<RustListenerFixture>
{
    protected int Port => fixture.Port;

    [RustListenerFact]
    public async Task Keep_alive_serves_several_requests_on_one_connection()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        for (int i = 0; i < 3; i++)
        {
            await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\n\r\n");
            var r = await conn.ReadResponseAsync();
            Assert.Equal(200, r.Status);
            Assert.Equal("pong", r.Body);
            Assert.False(r.Headers.ContainsKey("Connection"));
        }
    }

    [RustListenerFact]
    public async Task Pipelined_requests_are_answered_in_order()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync(
            "GET /ping HTTP/1.1\r\nHost: t\r\n\r\n" +
            "GET /json HTTP/1.1\r\nHost: t\r\n\r\n" +
            "GET /items/5 HTTP/1.1\r\nHost: t\r\n\r\n");

        Assert.Equal("pong", (await conn.ReadResponseAsync()).Body);
        Assert.Equal("{\"id\":7,\"name\":\"seven\"}", (await conn.ReadResponseAsync()).Body);
        Assert.Equal("item 5", (await conn.ReadResponseAsync()).Body);
    }

    [RustListenerFact]
    public async Task Request_sent_while_the_previous_one_runs_is_answered_after_it()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /delay HTTP/1.1\r\nHost: t\r\n\r\n");
        await Task.Delay(5);
        await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\n\r\n");

        Assert.Equal("late", (await conn.ReadResponseAsync()).Body);
        Assert.Equal("pong", (await conn.ReadResponseAsync()).Body);
    }

    [RustListenerFact]
    public async Task Response_larger_than_the_socket_takes_arrives_whole_and_the_connection_goes_on()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /big HTTP/1.1\r\nHost: t\r\n\r\n");
        await Task.Delay(300); // not reading: the socket fills up

        var (status, body) = await conn.ReadLargeResponseAsync();
        Assert.Equal(200, status);
        Assert.Equal(RustListenerFixture.BigText.Length, body.Length);
        Assert.True(Encoding.ASCII.GetBytes(RustListenerFixture.BigText).AsSpan().SequenceEqual(body));

        await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\n\r\n");
        Assert.Equal("pong", (await conn.ReadResponseAsync()).Body);
    }

    [RustListenerFact]
    public async Task Json_body_binds_and_round_trips()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        var body = "{\"id\":3,\"name\":\"x\"}";
        await conn.SendAsync($"POST /echo HTTP/1.1\r\nHost: t\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(200, r.Status);
        Assert.Equal("application/json; charset=utf-8", r.Headers["Content-Type"]);
        Assert.Equal(body, r.Body);
    }

    [RustListenerFact]
    public async Task Chunked_request_body_is_decoded()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("POST /raw HTTP/1.1\r\nHost: t\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n world\r\n0\r\nX-Trailer: y\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(200, r.Status);
        Assert.Equal("hello world", r.Body);

        // The connection is still usable afterwards.
        await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\n\r\n");
        Assert.Equal("pong", (await conn.ReadResponseAsync()).Body);
    }

    [RustListenerFact]
    public async Task Expect_100_continue_is_answered_before_the_body()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("POST /raw HTTP/1.1\r\nHost: t\r\nExpect: 100-continue\r\nContent-Length: 5\r\n\r\n");
        var interim = await conn.ReadResponseAsync();
        Assert.Equal(100, interim.Status);

        await conn.SendAsync("hello");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(200, r.Status);
        Assert.Equal("hello", r.Body);
    }

    [RustListenerFact]
    public async Task Async_handlers_and_concurrent_requests_complete()
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}") };
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => client.GetStringAsync("/delay")));
        Assert.All(results, body => Assert.Equal("late", body));
    }

    [RustListenerFact]
    public async Task Body_over_the_limit_gets_413_and_the_connection_closes()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("POST /raw HTTP/1.1\r\nHost: t\r\nContent-Length: 5000\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(413, r.Status);
        Assert.Equal("close", r.Headers["Connection"]);
        Assert.True(await conn.IsClosedAsync());
    }

    [RustListenerFact]
    public async Task Handler_exception_gets_500()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /boom HTTP/1.1\r\nHost: t\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(500, r.Status);
        Assert.Equal("boom", r.Body);
    }

    [RustListenerFact]
    public async Task Connection_close_is_honoured()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\nConnection: close\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal("pong", r.Body);
        Assert.Equal("close", r.Headers["Connection"]);
        Assert.True(await conn.IsClosedAsync());
    }

    [RustListenerFact]
    public async Task Http10_keep_alive_is_acknowledged()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /ping HTTP/1.0\r\nConnection: keep-alive\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal("keep-alive", r.Headers["Connection"]);

        await conn.SendAsync("GET /ping HTTP/1.0\r\n\r\n");
        var last = await conn.ReadResponseAsync();
        Assert.Equal("pong", last.Body);
        Assert.True(await conn.IsClosedAsync());
    }

    [RustListenerFact]
    public async Task Headers_query_and_route_values_reach_the_handler()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("GET /header HTTP/1.1\r\nHost: t\r\nX-Test: hello\r\nX-Request-Id: abc-123\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal("hello", r.Body);
        Assert.Equal("abc-123", r.Headers["X-Request-Id"]);
        Assert.Equal("1", r.Headers["X-Mw"]);
        Assert.True(r.Headers.ContainsKey("Date"));

        await conn.SendAsync("GET /search?q=uz%20bek HTTP/1.1\r\nHost: t\r\n\r\n");
        var q = await conn.ReadResponseAsync();
        Assert.Equal("q=uz bek", q.Body);
        Assert.Matches("^[0-9a-f]{32}$", q.Headers["X-Request-Id"]);

        await conn.SendAsync("GET /items/abc HTTP/1.1\r\nHost: t\r\n\r\n");
        Assert.Equal(400, (await conn.ReadResponseAsync()).Status);

        await conn.SendAsync("GET /missing HTTP/1.1\r\nHost: t\r\n\r\n");
        Assert.Equal(404, (await conn.ReadResponseAsync()).Status);
    }

    [RustListenerFact]
    public async Task Malformed_request_gets_400()
    {
        using var conn = await RawHttp.ConnectAsync(Port);
        await conn.SendAsync("NOT HTTP AT ALL\r\n\r\n");
        var r = await conn.ReadResponseAsync();
        Assert.Equal(400, r.Status);
        Assert.True(await conn.IsClosedAsync());
    }
}

[Collection("RustListener")]
public sealed class InlineRustListenerTests(InlineRustListenerFixture fixture) : IClassFixture<InlineRustListenerFixture>
{
    [RustListenerFact]
    public async Task Inline_mode_serves_sync_and_async_handlers()
    {
        using var conn = await RawHttp.ConnectAsync(fixture.Port);
        await conn.SendAsync("GET /ping HTTP/1.1\r\nHost: t\r\n\r\nGET /delay HTTP/1.1\r\nHost: t\r\n\r\nGET /json HTTP/1.1\r\nHost: t\r\n\r\n");
        Assert.Equal("pong", (await conn.ReadResponseAsync()).Body);
        Assert.Equal("late", (await conn.ReadResponseAsync()).Body);
        Assert.Equal("{\"id\":7,\"name\":\"seven\"}", (await conn.ReadResponseAsync()).Body);
    }
}

[Collection("RustListener")]
public sealed class RustListenerLifecycleTests
{
    [RustListenerFact]
    public async Task Stop_drains_frees_the_port_and_allows_a_restart()
    {
        for (int round = 0; round < 2; round++)
        {
            var port = RawHttp.FreePort();
            Environment.SetEnvironmentVariable("LITEAPI_RUST_ADDR", $"127.0.0.1:{port}");
            var app = LiteWebApplication.CreateBuilder([]).Build();
            app.Get("/slow", async () =>
            {
                await Task.Delay(300);
                return Response.Text("done");
            });

            var run = app.RunWithRustAsync();
            await RawHttp.WaitForPortAsync(port, run);

            // A request already in the handler finishes despite the stop.
            using var conn = await RawHttp.ConnectAsync(port);
            await conn.SendAsync("GET /slow HTTP/1.1\r\nHost: t\r\n\r\n");
            await Task.Delay(50);
            app.StopAsync();

            var r = await conn.ReadResponseAsync();
            Assert.Equal("done", r.Body);
            Assert.Equal("close", r.Headers["Connection"]);

            await run.WaitAsync(TimeSpan.FromSeconds(20));
            await Assert.ThrowsAnyAsync<SocketException>(() => RawHttp.ConnectAsync(port));
        }
    }
}

/// <summary>A minimal HTTP/1.1 client over a raw socket, to see exactly what goes on the wire.</summary>
internal sealed class RawHttp : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start, _end;

    private RawHttp(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _stream.ReadTimeout = 10_000;
    }

    public record Result(int Status, Dictionary<string, string> Headers, string Body);

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static async Task<RawHttp> ConnectAsync(int port)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        return new RawHttp(client);
    }

    public static async Task WaitForPortAsync(int port, Task run)
    {
        for (int i = 0; i < 100; i++)
        {
            if (run.IsCompleted) await run; // surfaces a start failure
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException($"Listener did not come up on port {port}.");
    }

    public Task SendAsync(string text) => _stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

    public async Task<Result> ReadResponseAsync()
    {
        int headEnd;
        while ((headEnd = IndexOf("\r\n\r\n"u8)) < 0)
            await FillAsync();

        var head = Encoding.ASCII.GetString(_buffer, _start, headEnd - _start);
        _start = headEnd + 4;

        var lines = head.Split("\r\n");
        var status = int.Parse(lines[0].Split(' ')[1]);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            headers[line[..colon]] = line[(colon + 1)..].Trim();
        }

        var length = status == 100 ? 0 : int.Parse(headers.GetValueOrDefault("Content-Length", "0"));
        while (_end - _start < length)
            await FillAsync();
        var body = Encoding.UTF8.GetString(_buffer, _start, length);
        _start += length;
        return new Result(status, headers, body);
    }

    /// <summary>A response whose body may exceed the buffer: the status and the body bytes.</summary>
    public async Task<(int Status, byte[] Body)> ReadLargeResponseAsync()
    {
        int headEnd;
        while ((headEnd = IndexOf("\r\n\r\n"u8)) < 0)
            await FillAsync();
        var head = Encoding.ASCII.GetString(_buffer, _start, headEnd - _start);
        _start = headEnd + 4;
        var lines = head.Split("\r\n");
        var length = int.Parse(lines.First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim());

        var body = new byte[length];
        var got = Math.Min(length, _end - _start);
        Buffer.BlockCopy(_buffer, _start, body, 0, got);
        _start += got;
        while (got < length)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var n = await _stream.ReadAsync(body.AsMemory(got), cts.Token);
            if (n == 0) throw new EndOfStreamException("Server closed the connection.");
            got += n;
        }
        return (int.Parse(lines[0].Split(' ')[1]), body);
    }

    /// <summary>True when the server has closed its side (EOF within a short wait).</summary>
    public async Task<bool> IsClosedAsync()
    {
        if (_end > _start) return false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await _stream.ReadAsync(_buffer.AsMemory(0, 1), cts.Token) == 0;
        }
        catch (IOException)
        {
            return true; // reset
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task FillAsync()
    {
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var n = await _stream.ReadAsync(_buffer.AsMemory(_end), cts.Token);
        if (n == 0) throw new EndOfStreamException("Server closed the connection.");
        _end += n;
    }

    private int IndexOf(ReadOnlySpan<byte> needle)
    {
        var i = _buffer.AsSpan(_start, _end - _start).IndexOf(needle);
        return i < 0 ? -1 : _start + i;
    }

    public void Dispose()
    {
        _stream.Dispose();
        _client.Dispose();
    }
}

/// <summary>
/// A second listener next to the fixture's (several per process since ABI v5),
/// with large bodies allowed: they stream into BodyStream instead of being
/// buffered whole.
/// </summary>
[Collection("RustListener")]
public class RustListenerStreamingBodyTests
{
    [RustListenerFact]
    public async Task Large_and_chunked_bodies_stream_to_the_handler()
    {
        var port = RawHttp.FreePort();
        var previous = Environment.GetEnvironmentVariable("LITEAPI_RUST_ADDR");
        Environment.SetEnvironmentVariable("LITEAPI_RUST_ADDR", $"127.0.0.1:{port}");
        var app = LiteWebApplication.CreateBuilder([]).Build();
        app.Post("/hash", async (LiteRequest req) =>
        {
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[16 * 1024];
            long length = 0;
            int n;
            while ((n = await req.BodyStream.ReadAsync(buffer)) > 0)
            {
                sha.AppendData(buffer, 0, n);
                length += n;
            }
            return Response.Text($"{length}:{Convert.ToHexString(sha.GetHashAndReset())}");
        });
        var run = app.RunWithRustAsync(new LiteServerOptions
        {
            MaxRequestBodyBytes = 64L * 1024 * 1024,
            MaxBufferedRequestBodyBytes = 64 * 1024,
        });
        try
        {
            await RawHttp.WaitForPortAsync(port, run);
            using var client = new HttpClient();
            var body = new byte[5 * 1024 * 1024 + 3];
            new Random(7).NextBytes(body);
            var expected = $"{body.Length}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body))}";

            using var whole = await client.PostAsync($"http://127.0.0.1:{port}/hash", new ByteArrayContent(body));
            Assert.Equal(expected, await whole.Content.ReadAsStringAsync());

            using var chunked = new HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"http://127.0.0.1:{port}/hash")
            {
                Content = new StreamContent(new NoLengthStream(body)),
            };
            using var chunkedResponse = await client.SendAsync(chunked);
            Assert.Equal(expected, await chunkedResponse.Content.ReadAsStringAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LITEAPI_RUST_ADDR", previous);
            app.StopAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    /// <summary>A stream that hides its length, so HttpClient sends it chunked.</summary>
    private sealed class NoLengthStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}

[Collection("RustListener")]
public class RustListenerHttp2Tests(RustListenerFixture fixture) : IClassFixture<RustListenerFixture>
{
    [RustListenerFact]
    public async Task Http2_prior_knowledge_reaches_the_same_pipeline()
    {
        using var client = new HttpClient
        {
            DefaultRequestVersion = System.Net.HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var response = await client.GetAsync($"http://127.0.0.1:{fixture.Port}/ping");
        Assert.Equal(System.Net.HttpVersion.Version20, response.Version);
        Assert.Equal("pong", await response.Content.ReadAsStringAsync());
        Assert.Equal("1", response.Headers.GetValues("X-Mw").Single());

        using var json = await client.GetAsync($"http://127.0.0.1:{fixture.Port}/json");
        Assert.Contains("\"seven\"", await json.Content.ReadAsStringAsync());
    }
}
