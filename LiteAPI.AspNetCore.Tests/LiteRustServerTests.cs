using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using LiteAPI.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiteAPI.AspNetCore.Tests;

[Collection("LiteRustServer")]
public sealed class LiteRustServerTests(ServerFixture server)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [NativeFact]
    public async Task Text_is_buffered_with_content_length()
    {
        using var response = await server.Client.GetAsync(server.Url("/text"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hello", await response.Content.ReadAsStringAsync());
        Assert.Equal(5, response.Content.Headers.ContentLength);
        Assert.Null(response.Headers.TransferEncodingChunked);
        Assert.StartsWith("text/plain", response.Content.Headers.ContentType?.ToString());
    }

    [NativeFact]
    public async Task Json_result()
    {
        var body = await server.Client.GetStringAsync(server.Url("/json"));
        Assert.Equal("""{"name":"lite","n":42}""", body);
    }

    [NativeFact]
    public async Task Json_body_is_bound()
    {
        using var response = await server.Client.PostAsJsonAsync(server.Url("/echo"), new Item("a", 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Item("a", 2), await response.Content.ReadFromJsonAsync<Item>());
    }

    [NativeFact]
    public async Task Route_query_and_headers()
    {
        Assert.Equal("7:x", await server.Client.GetStringAsync(server.Url("/items/7?q=x")));
        using var notFound = await server.Client.GetAsync(server.Url("/items/abc"));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url("/header"));
        request.Headers.Add("X-Test", "value-1");
        using var response = await server.Client.SendAsync(request);
        Assert.Equal("value-1", await response.Content.ReadAsStringAsync());
    }

    [NativeFact]
    public async Task Connection_info()
    {
        var parts = (await server.Client.GetStringAsync(server.Url("/conn"))).Split('|');
        Assert.Equal("127.0.0.1", parts[0]);
        Assert.True(int.Parse(parts[1]) > 0);
        Assert.Equal("127.0.0.1", parts[2]);
        Assert.Equal(server.Port, int.Parse(parts[3]));
        Assert.False(string.IsNullOrEmpty(parts[4]));
    }

    [NativeFact]
    public async Task Keep_alive_and_pipelining()
    {
        for (var i = 0; i < 20; i++)
            Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));

        using var socket = await ConnectAsync();
        var raw = "GET /text HTTP/1.1\r\nHost: x\r\n\r\nGET /items/3?q=y HTTP/1.1\r\nHost: x\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(raw));
        var text = await ReadUntilAsync(socket, t => t.Contains("hello") && t.Contains("3:y"));
        Assert.Equal(2, CountOf(text, "HTTP/1.1 200 OK"));
    }

    [NativeFact]
    public async Task Head_has_length_but_no_body()
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, server.Url("/head"));
        using var response = await server.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, response.Content.Headers.ContentLength);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [NativeFact]
    public async Task Status_codes_and_exceptions()
    {
        using var teapot = await server.Client.GetAsync(server.Url("/status"));
        Assert.Equal((HttpStatusCode)418, teapot.StatusCode);
        using var empty = await server.Client.GetAsync(server.Url("/empty"));
        Assert.Equal(HttpStatusCode.NoContent, empty.StatusCode);
        using var failed = await server.Client.GetAsync(server.Url("/throw"));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
    }

    [NativeFact]
    public async Task Event_stream_is_sent_as_it_is_written()
    {
        server.Gate = ServerFixture.NewSignal();
        using var response = await server.Client.GetAsync(server.Url("/sse"), HttpCompletionOption.ResponseHeadersRead);
        Assert.True(response.Headers.TransferEncodingChunked);
        await using var stream = await response.Content.ReadAsStreamAsync();

        // The handler is still waiting on the gate: the first event must already be here.
        Assert.Equal("data: 1\n\n", await ReadAtLeastAsync(stream, 9));
        server.Gate.TrySetResult();
        Assert.Equal("data: 2\n\n", await ReadToEndAsync(stream));
    }

    [NativeFact]
    public async Task Large_body_streams_with_backpressure()
    {
        var waitsBefore = Interlocked.Read(ref RustRequest.DrainWaits);
        using var response = await server.Client.GetAsync(server.Url("/big?kb=8192"), HttpCompletionOption.ResponseHeadersRead);
        Assert.True(response.Headers.TransferEncodingChunked);
        await using var stream = await response.Content.ReadAsStreamAsync();
        // Let the server run into its write limit before reading anything.
        await Task.Delay(300);
        var body = new MemoryStream();
        await stream.CopyToAsync(body);
        Assert.Equal(ServerFixture.Pattern(8192 * 1024), body.ToArray());
        Assert.True(Interlocked.Read(ref RustRequest.DrainWaits) > waitsBefore, "the server never had to wait for the client");
    }

    [NativeFact]
    public async Task Streamed_body_with_declared_length()
    {
        using var response = await server.Client.GetAsync(server.Url("/sized"));
        Assert.Equal(10, response.Content.Headers.ContentLength);
        Assert.Null(response.Headers.TransferEncodingChunked);
        Assert.Equal("0123456789", await response.Content.ReadAsStringAsync());
    }

    [NativeFact]
    public async Task Files_are_sent_whole_and_in_part()
    {
        var path = Path.GetTempFileName();
        try
        {
            // Past the 64 KiB response buffer: the whole file streams, the parts do not.
            var bytes = new byte[300_001];
            new Random(1).NextBytes(bytes);
            await File.WriteAllBytesAsync(path, bytes);
            var url = server.Url($"/send-file?path={Uri.EscapeDataString(path)}");

            Assert.Equal(bytes, await server.Client.GetByteArrayAsync($"{url}&offset=0"));
            Assert.Equal(bytes[299_000..], await server.Client.GetByteArrayAsync($"{url}&offset=299000"));
            Assert.Equal(bytes[70_000..70_500], await server.Client.GetByteArrayAsync($"{url}&offset=70000&count=500"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [NativeFact]
    public async Task CompleteAsync_sends_before_the_handler_ends()
    {
        server.Gate = ServerFixture.NewSignal();
        var body = await server.Client.GetStringAsync(server.Url("/complete-early")).WaitAsync(Wait);
        Assert.Equal("done", body);
        server.Gate.TrySetResult();
    }

    [NativeFact]
    public async Task Client_disconnect_cancels_RequestAborted()
    {
        server.HandlerStarted = ServerFixture.NewSignal();
        server.Aborted = ServerFixture.NewSignal();
        using (var socket = await ConnectAsync())
        {
            await socket.SendAsync("GET /slow HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
            await server.HandlerStarted.Task.WaitAsync(Wait);
        }
        await server.Aborted.Task.WaitAsync(Wait);
        Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
    }

    [NativeFact]
    public async Task Abort_drops_the_connection()
    {
        using var socket = await ConnectAsync();
        await socket.SendAsync("GET /abort HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        var buffer = new byte[256];
        var read = await socket.ReceiveAsync(buffer.AsMemory()).AsTask().WaitAsync(Wait);
        Assert.Equal(0, read);
    }

    [NativeFact]
    public async Task OnStarting_and_OnCompleted_run()
    {
        server.Completed = ServerFixture.NewSignal();
        using var response = await server.Client.GetAsync(server.Url("/callbacks"));
        Assert.Equal("yes", response.Headers.GetValues("X-Started").Single());
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
        await server.Completed.Task.WaitAsync(Wait);
    }

    [NativeFact]
    public async Task Client_leaving_a_stream_leaves_the_server_healthy()
    {
        using (var response = await server.Client.GetAsync(server.Url("/big?kb=16384"), HttpCompletionOption.ResponseHeadersRead))
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            await ReadAtLeastAsync(stream, 64 * 1024);
        }
        for (var i = 0; i < 5; i++)
            Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
    }

    [NativeFact]
    public async Task WebSocket_echoes_small_and_large_messages()
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), CancellationToken.None).WaitAsync(Wait);

        await ws.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);
        var (type, data) = await ReceiveMessageAsync(ws);
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal("hello", Encoding.UTF8.GetString(data));

        // Over the listener's 256 KiB window both ways: credit and drain are exercised.
        var big = ServerFixture.Pattern(1024 * 1024);
        await ws.SendAsync(big, WebSocketMessageType.Binary, true, CancellationToken.None);
        (type, data) = await ReceiveMessageAsync(ws);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(big, data);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, ws.CloseStatus);
        Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
    }

    [NativeFact]
    public async Task Large_body_streams_to_the_app()
    {
        var body = ServerFixture.Pattern(8 * 1024 * 1024);
        var streamsBefore = Interlocked.Read(ref Inbound.Created);
        using var response = await server.Client.PostAsync(server.Url("/upload"), new ByteArrayContent(body));
        Assert.True(Interlocked.Read(ref Inbound.Created) > streamsBefore, "the body was buffered, not streamed");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{body.Length}:{Convert.ToHexString(SHA256.HashData(body))}", await response.Content.ReadAsStringAsync());
    }

    [NativeFact]
    public async Task Chunked_body_streams_to_the_app()
    {
        var body = ServerFixture.Pattern(3 * 1024 * 1024 + 17);
        using var request = new HttpRequestMessage(HttpMethod.Post, server.Url("/upload")) { Content = new ChunkedContent(body) };
        using var response = await server.Client.SendAsync(request);
        Assert.True(request.Headers.TransferEncodingChunked ?? request.Content.Headers.ContentLength is null);
        Assert.Equal($"{body.Length}:{Convert.ToHexString(SHA256.HashData(body))}", await response.Content.ReadAsStringAsync());

        // A small chunked body streams too.
        using var small = new HttpRequestMessage(HttpMethod.Post, server.Url("/upload")) { Content = new ChunkedContent("abc"u8.ToArray()) };
        using var smallResponse = await server.Client.SendAsync(small);
        Assert.Equal($"3:{Convert.ToHexString(SHA256.HashData("abc"u8))}", await smallResponse.Content.ReadAsStringAsync());
    }

    [NativeFact]
    public async Task Body_the_app_never_reads_does_not_hang()
    {
        using var response = await server.Client.PostAsync(server.Url("/ignore-body"), new ByteArrayContent(ServerFixture.Pattern(2 * 1024 * 1024)))
            .WaitAsync(Wait);
        Assert.Equal("ignored", await response.Content.ReadAsStringAsync());
        Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
    }

    [NativeFact]
    public async Task Second_server_binds_several_addresses_and_free_ports()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseLiteRust();
        await using var app = builder.Build();
        app.MapGet("/", () => "second");
        app.Urls.Add("http://127.0.0.1:0");
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
            Assert.Equal(2, addresses.Length);
            Assert.All(addresses, a => Assert.DoesNotContain(":0", a.Replace("127.0.0.1", "")));
            Assert.NotEqual(addresses[0], addresses[1]);
            foreach (var address in addresses)
                Assert.Equal("second", await server.Client.GetStringAsync(address + "/"));
            // The fixture's own server keeps running alongside.
            Assert.Equal("hello", await server.Client.GetStringAsync(server.Url("/text")));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task<(WebSocketMessageType, byte[])> ReceiveMessageAsync(ClientWebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        using var cts = new CancellationTokenSource(Wait);
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, cts.Token);
            message.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return (r.MessageType, message.ToArray());
        }
    }

    /// <summary>Content of unknown length: HttpClient sends it chunked.</summary>
    private sealed class ChunkedContent(byte[] data) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var at = 0; at < data.Length; at += 100_000)
                await stream.WriteAsync(data.AsMemory(at, Math.Min(100_000, data.Length - at)));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private async Task<Socket> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, server.Port);
        return socket;
    }

    private static async Task<string> ReadUntilAsync(Socket socket, Func<string, bool> done)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(Wait);
        while (!done(text.ToString()))
        {
            var n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            if (n == 0) break;
            text.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }
        return text.ToString();
    }

    private static async Task<string> ReadAtLeastAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(Wait);
        return Encoding.ASCII.GetString(buffer);
    }

    private static async Task<string> ReadToEndAsync(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync().WaitAsync(Wait);
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal))
            count++;
        return count;
    }
}

[Collection("LiteRustServer")]
public sealed class LiteRustServerTlsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    internal static System.Security.Cryptography.X509Certificates.X509Certificate2 SelfSigned()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    [NativeFact]
    public async Task Https_and_http_addresses_serve_side_by_side()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseLiteRust(o => o.ServerCertificate = SelfSigned());
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/scheme", (HttpContext ctx) => $"{ctx.Request.Scheme}:{ctx.Request.IsHttps}");
        app.MapPost("/length", async (HttpRequest request) =>
        {
            long length = 0;
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = await request.Body.ReadAsync(buffer)) > 0) length += n;
            return length.ToString();
        });
        app.Map("/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[1024];
            var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
            await ws.SendAsync(buffer.AsMemory(0, r.Count), r.MessageType, true, CancellationToken.None);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        });
        app.Urls.Add("http://127.0.0.1:0");
        app.Urls.Add("https://127.0.0.1:0");
        await app.StartAsync();
        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
            var http = addresses.Single(a => a.StartsWith("http://"));
            var https = addresses.Single(a => a.StartsWith("https://"));

            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var client = new HttpClient(handler);
            Assert.Equal("http:False", await client.GetStringAsync(http + "/scheme"));
            Assert.Equal("https:True", await client.GetStringAsync(https + "/scheme"));
            for (var i = 0; i < 5; i++)
                Assert.Equal("https:True", await client.GetStringAsync(https + "/scheme"));

            // A streamed body over TLS.
            var body = ServerFixture.Pattern(3 * 1024 * 1024);
            using var upload = await client.PostAsync(https + "/length", new ByteArrayContent(body));
            Assert.Equal(body.Length.ToString(), await upload.Content.ReadAsStringAsync());

            // An upgraded connection over TLS.
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            await ws.ConnectAsync(new Uri(https.Replace("https://", "wss://") + "/ws"), CancellationToken.None).WaitAsync(Wait);
            await ws.SendAsync("tls"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[64];
            var r = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(Wait);
            Assert.Equal("tls", Encoding.UTF8.GetString(buffer, 0, r.Count));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [NativeFact]
    public async Task Https_without_a_certificate_fails_to_start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseLiteRust();
        await using var app = builder.Build();
        app.Urls.Add("https://127.0.0.1:0");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync());
        Assert.Contains("ServerCertificate", ex.Message);
    }
}
