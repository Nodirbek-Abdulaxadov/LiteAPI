using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;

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
