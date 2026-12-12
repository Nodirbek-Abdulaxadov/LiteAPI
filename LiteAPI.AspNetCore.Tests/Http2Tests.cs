using System.Net;
using System.Text;
using LiteAPI.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiteAPI.AspNetCore.Tests;

/// <summary>An app on the Rust listener with an http:// and an https:// address, for HTTP/2.</summary>
public sealed class Http2Fixture : IAsyncLifetime
{
    private WebApplication? _app;

    public string Http { get; private set; } = "";
    public string Https { get; private set; } = "";
    public TaskCompletionSource Gate { get; set; } = ServerFixture.NewSignal();
    public TaskCompletionSource Aborted { get; set; } = ServerFixture.NewSignal();
    public TaskCompletionSource Started { get; set; } = ServerFixture.NewSignal();

    public async Task InitializeAsync()
    {
        if (!NativeFactAttribute.NativeAvailable) return;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseLiteRust(o => o.ServerCertificate = LiteRustServerTlsTests.SelfSigned());
        var app = builder.Build();

        app.MapGet("/protocol", (HttpContext ctx) => $"{ctx.Request.Protocol} {ctx.Request.Scheme} {ctx.Request.Host}");
        app.MapGet("/trailers", (HttpContext ctx) =>
        {
            ctx.Response.AppendTrailer("x-status", "0");
            return "with trailers";
        });
        app.MapGet("/stream", async (HttpContext ctx) =>
        {
            ctx.Features.GetRequiredFeature<IHttpResponseBodyFeature>().DisableBuffering();
            await ctx.Response.WriteAsync("first;");
            await ctx.Response.Body.FlushAsync();
            await Gate.Task;
            await ctx.Response.WriteAsync("second");
        });
        app.MapGet("/big", async (HttpContext ctx) =>
        {
            var data = ServerFixture.Pattern(8 * 1024 * 1024);
            for (var at = 0; at < data.Length; at += 64 * 1024)
                await ctx.Response.Body.WriteAsync(data.AsMemory(at, 64 * 1024));
        });
        app.MapPost("/length", async (HttpRequest request) =>
        {
            long length = 0;
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = await request.Body.ReadAsync(buffer)) > 0) length += n;
            return length.ToString();
        });
        app.MapGet("/slow", async (HttpContext ctx) =>
        {
            ctx.RequestAborted.Register(() => Aborted.TrySetResult());
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) { }
        });

        app.Urls.Add("http://127.0.0.1:0");
        app.Urls.Add("https://127.0.0.1:0");
        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        Http = addresses.Single(a => a.StartsWith("http://"));
        Https = addresses.Single(a => a.StartsWith("https://"));
        _app = app;
    }

    public async Task DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>A client that speaks HTTP/2 only: ALPN over TLS, prior knowledge (h2c) in cleartext.</summary>
    public static HttpClient Http2Client() => new(new SocketsHttpHandler
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
    })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };
}

[Collection("LiteRustServer")]
public sealed class Http2Tests(Http2Fixture server) : IClassFixture<Http2Fixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [NativeFact]
    public async Task Tls_negotiates_h2_and_cleartext_takes_prior_knowledge()
    {
        using var client = Http2Fixture.Http2Client();
        using var tls = await client.GetAsync(server.Https + "/protocol");
        Assert.Equal(HttpVersion.Version20, tls.Version);
        Assert.StartsWith("HTTP/2 https 127.0.0.1:", await tls.Content.ReadAsStringAsync());

        using var h2c = await client.GetAsync(server.Http + "/protocol");
        Assert.Equal(HttpVersion.Version20, h2c.Version);
        Assert.StartsWith("HTTP/2 http 127.0.0.1:", await h2c.Content.ReadAsStringAsync());

        // HTTP/1.1 still works on both.
        using var plain = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        Assert.StartsWith("HTTP/1.1 http", await plain.GetStringAsync(server.Http + "/protocol"));
    }

    [NativeFact]
    public async Task Streams_multiplex_on_one_connection()
    {
        using var client = Http2Fixture.Http2Client();
        var all = Enumerable.Range(0, 50).Select(_ => client.GetStringAsync(server.Https + "/protocol")).ToArray();
        var bodies = await Task.WhenAll(all).WaitAsync(Wait);
        Assert.All(bodies, b => Assert.StartsWith("HTTP/2", b));
    }

    [NativeFact]
    public async Task Trailers_follow_the_body()
    {
        using var client = Http2Fixture.Http2Client();
        using var response = await client.GetAsync(server.Http + "/trailers");
        Assert.Equal("with trailers", await response.Content.ReadAsStringAsync());
        Assert.Equal("0", response.TrailingHeaders.GetValues("x-status").Single());
    }

    [NativeFact]
    public async Task Response_streams_as_it_is_written()
    {
        server.Gate = ServerFixture.NewSignal();
        using var client = Http2Fixture.Http2Client();
        using var response = await client.GetAsync(server.Https + "/stream", HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        var first = new byte[6];
        await stream.ReadExactlyAsync(first).AsTask().WaitAsync(Wait);
        Assert.Equal("first;", Encoding.ASCII.GetString(first));
        server.Gate.TrySetResult();
        using var reader = new StreamReader(stream);
        Assert.Equal("second", await reader.ReadToEndAsync().WaitAsync(Wait));
    }

    [NativeFact]
    public async Task Large_bodies_both_ways()
    {
        using var client = Http2Fixture.Http2Client();
        var body = ServerFixture.Pattern(3 * 1024 * 1024);
        using var upload = await client.PostAsync(server.Https + "/length", new ByteArrayContent(body));
        Assert.Equal(body.Length.ToString(), await upload.Content.ReadAsStringAsync());

        var download = await client.GetByteArrayAsync(server.Http + "/big").WaitAsync(Wait);
        Assert.Equal(ServerFixture.Pattern(8 * 1024 * 1024), download);
    }

    [NativeFact]
    public async Task Cancelled_stream_aborts_the_request()
    {
        server.Started = ServerFixture.NewSignal();
        server.Aborted = ServerFixture.NewSignal();
        using var client = Http2Fixture.Http2Client();
        using var cts = new CancellationTokenSource();
        var call = client.GetAsync(server.Https + "/slow", cts.Token);
        await server.Started.Task.WaitAsync(Wait);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await server.Aborted.Task.WaitAsync(Wait);
        // The connection lives on for other streams.
        Assert.StartsWith("HTTP/2", await client.GetStringAsync(server.Https + "/protocol"));
    }
}
