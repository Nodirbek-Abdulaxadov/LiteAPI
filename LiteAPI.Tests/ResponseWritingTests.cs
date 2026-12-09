using System.Text;
using LiteAPI.Http;

public class ResponseWritingTests
{
    [Fact]
    public void Json_helpers_defer_serialization_and_Body_still_returns_the_bytes()
    {
        var resp = Response.OkJson(new { Id = 1, Name = "x" });
        Assert.True(resp.HasDeferredBody);

        var written = new PooledBufferWriter();
        resp.WriteDeferredBody(written);
        var direct = Encoding.UTF8.GetString(written.WrittenSpan);

        Assert.Equal("{\"id\":1,\"name\":\"x\"}", direct);
        Assert.Equal(direct, resp.GetBodyAsString());
        Assert.False(resp.HasDeferredBody);
    }

    [Fact]
    public void Setting_Body_replaces_a_deferred_json_value()
    {
        var resp = Response.Json(new { a = 1 }, 201);
        resp.Body = "plain"u8.ToArray();
        Assert.False(resp.HasDeferredBody);
        Assert.Equal("plain", resp.GetBodyAsString());
        Assert.Equal(201, resp.StatusCode);
    }

    [Fact]
    public void Created_without_a_value_has_an_empty_body()
    {
        var resp = Response.Created("/x");
        Assert.False(resp.HasDeferredBody);
        Assert.Empty(resp.Body);
    }

    [Fact]
    public void Head_writer_emits_status_framework_and_user_headers()
    {
        var ctx = NewContext(new Dictionary<string, string> { ["X-Request-Id"] = "req-1" });
        ctx.SetResponseHeader("X-Custom", "salom");
        ctx.SetResponseHeader("Content-Length", "999"); // framework-owned: ignored

        var writer = new PooledBufferWriter();
        var close = HttpHeadWriter.Write(writer, ctx, Response.Text("hi", 201), contentLength: 2);
        var head = Encoding.UTF8.GetString(writer.WrittenSpan);

        Assert.False(close);
        Assert.StartsWith("HTTP/1.1 201 Created\r\n", head);
        Assert.EndsWith("\r\n\r\n", head);
        Assert.Contains("X-Custom: salom\r\n", head);
        Assert.Contains("Content-Type: text/plain; charset=utf-8\r\n", head);
        Assert.Contains("Content-Length: 2\r\n", head);
        Assert.DoesNotContain("999", head);
        Assert.Contains("X-Request-Id: req-1\r\n", head);
        Assert.Matches(@"Date: \w{3}, \d{2} \w{3} \d{4} \d{2}:\d{2}:\d{2} GMT\r\n", head);
    }

    [Fact]
    public void Head_writer_reports_connection_close_and_leaves_the_header_to_the_listener()
    {
        var ctx = NewContext();
        ctx.SetResponseHeader("Connection", "close");

        var writer = new PooledBufferWriter();
        var close = HttpHeadWriter.Write(writer, ctx, Response.NoContent(), contentLength: 0);

        Assert.True(close);
        Assert.DoesNotContain("Connection:", Encoding.UTF8.GetString(writer.WrittenSpan));
    }

    [Fact]
    public void Generated_request_ids_are_32_hex_digits_and_distinct()
    {
        var a = NewContext().TraceId;
        var b = NewContext().TraceId;
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.NotEqual(a, b);
    }

    private static LiteHttpContext NewContext(Dictionary<string, string>? headers = null)
    {
        var request = new LiteRequest("GET", "/", headers, null, Stream.Null, 0, null, null);
        return new LiteHttpContext(request);
    }
}
