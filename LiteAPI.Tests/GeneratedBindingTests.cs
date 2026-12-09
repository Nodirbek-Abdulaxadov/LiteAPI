using System.ComponentModel.DataAnnotations;
using LiteAPI.Http;

// The route source generator must answer every request exactly like the
// reflection binder. The same handlers are registered twice: as method groups
// (intercepted → generated invokers) and through a Delegate-typed variable
// (not interceptable → reflection path); then both routers get the same
// requests and must give the same status, content type and body.

[CollectionDefinition("ValidationState", DisableParallelization = true)]
public sealed class ValidationStateCollection { }

[Collection("ValidationState")]
public class GeneratedBindingTests
{
    public class Dto
    {
        public string? Name { get; set; }
        public int Age { get; set; }
    }

    public class ValidatedDto
    {
        [Required] public string? Name { get; set; }
        [Range(1, 120)] public int Age { get; set; }
    }

    private static class Handlers
    {
        public static Response Item(int id) => Response.Ok($"item {id}");
        public static Response Optional(int? id) => Response.Ok($"opt {id?.ToString() ?? "none"}");
        public static Response Search([FromQuery] string q, [FromQuery] int page) => Response.Ok($"{q}:{page}");
        public static Response Mixed(Guid id, bool flag, DateTime when, LiteRequest req) => Response.Ok($"{id}|{flag}|{when:O}|{req.Method}");
        public static Response Enum(DayOfWeek day, decimal amount, long big, double ratio) => Response.Ok($"{day}|{amount}|{big}|{ratio}");
        public static Response Body([FromBody] Dto dto) => Response.OkJson(dto);
        public static Response Heuristic(Dto dto) => Response.Ok(dto is null ? "null" : $"{dto.Name}/{dto.Age}");
        public static Response Two(Dto a, Dto b) => Response.Ok("two");
        public static Response Validated([FromBody] ValidatedDto dto) => Response.OkJson(dto);
        [SkipValidation] public static Response Skipped([FromBody] ValidatedDto dto) => Response.Ok("skipped");
        public static Response RouteAttr([FromRoute] Guid id, [FromQuery] string? tag) => Response.Ok($"{id}:{tag ?? "-"}");
        public static async Task<Response> Async() { await Task.Yield(); return Response.Ok("async"); }
        public static void Void() { }
        public static Task Plain() => Task.CompletedTask;
        public static Response Throws() => throw new InvalidOperationException("nope");
        public static async Task<Response> AsyncThrows() { await Task.Yield(); throw new InvalidOperationException("later"); }
        public static Response? Null() => null;
        public static object Object() => Response.Ok("object");
        public static string NotAResponse() => "text";
        public static Response Raw(LiteRequest req) => Response.Ok($"{req.ContentLength}:{new StreamReader(req.BodyStream).ReadToEnd()}");
    }

    private static Router Generated()
    {
        var r = new Router();
        r.Get("/items/{id}", Handlers.Item);
        r.Get("/opt/{id}", Handlers.Optional);
        r.Get("/opt", Handlers.Optional);
        r.Get("/search", Handlers.Search);
        r.Get("/mixed/{id}", Handlers.Mixed);
        r.Get("/enum", Handlers.Enum);
        r.Post("/body", Handlers.Body);
        r.Post("/heuristic", Handlers.Heuristic);
        r.Get("/heuristic", Handlers.Heuristic);
        r.Post("/two", Handlers.Two);
        r.Get("/two", Handlers.Two);
        r.Post("/validated", Handlers.Validated);
        r.Post("/skipped", Handlers.Skipped);
        r.Get("/route/{id}", Handlers.RouteAttr);
        r.Get("/async", Handlers.Async);
        r.Get("/void", Handlers.Void);
        r.Get("/plain", Handlers.Plain);
        r.Get("/throws", Handlers.Throws);
        r.Get("/async-throws", Handlers.AsyncThrows);
        r.Get("/null", Handlers.Null);
        r.Get("/object", Handlers.Object);
        r.Get("/not-a-response", Handlers.NotAResponse);
        r.Post("/raw", Handlers.Raw);
        return r;
    }

    private static Router Reflected()
    {
        var r = new Router();
        void Map(string method, string path, Delegate handler)
        {
            switch (method)
            {
                case "GET": r.Get(path, handler); break;
                case "POST": r.Post(path, handler); break;
            }
        }
        Map("GET", "/items/{id}", (Func<int, Response>)Handlers.Item);
        Map("GET", "/opt/{id}", (Func<int?, Response>)Handlers.Optional);
        Map("GET", "/opt", (Func<int?, Response>)Handlers.Optional);
        Map("GET", "/search", (Func<string, int, Response>)Handlers.Search);
        Map("GET", "/mixed/{id}", (Func<Guid, bool, DateTime, LiteRequest, Response>)Handlers.Mixed);
        Map("GET", "/enum", (Func<DayOfWeek, decimal, long, double, Response>)Handlers.Enum);
        Map("POST", "/body", (Func<Dto, Response>)Handlers.Body);
        Map("POST", "/heuristic", (Func<Dto, Response>)Handlers.Heuristic);
        Map("GET", "/heuristic", (Func<Dto, Response>)Handlers.Heuristic);
        Map("POST", "/two", (Func<Dto, Dto, Response>)Handlers.Two);
        Map("GET", "/two", (Func<Dto, Dto, Response>)Handlers.Two);
        Map("POST", "/validated", (Func<ValidatedDto, Response>)Handlers.Validated);
        Map("POST", "/skipped", (Func<ValidatedDto, Response>)Handlers.Skipped);
        Map("GET", "/route/{id}", (Func<Guid, string?, Response>)Handlers.RouteAttr);
        Map("GET", "/async", (Func<Task<Response>>)Handlers.Async);
        Map("GET", "/void", (Action)Handlers.Void);
        Map("GET", "/plain", (Func<Task>)Handlers.Plain);
        Map("GET", "/throws", (Func<Response>)Handlers.Throws);
        Map("GET", "/async-throws", (Func<Task<Response>>)Handlers.AsyncThrows);
        Map("GET", "/null", (Func<Response?>)Handlers.Null);
        Map("GET", "/object", (Func<object>)Handlers.Object);
        Map("GET", "/not-a-response", (Func<string>)Handlers.NotAResponse);
        Map("POST", "/raw", (Func<LiteRequest, Response>)Handlers.Raw);
        return r;
    }

    public static TheoryData<string, string, string?> Requests() => new()
    {
        { "GET", "/items/42", null },
        { "GET", "/items/abc", null },
        { "GET", "/items/99999999999", null },
        { "GET", "/items/42?id=7", null },
        { "GET", "/opt/5", null },
        { "GET", "/opt/x", null },
        { "GET", "/opt", null },
        { "GET", "/opt?id=3", null },
        { "GET", "/opt?id=", null },
        { "GET", "/search?q=hello&page=2", null },
        { "GET", "/search?q=hello&page=two", null },
        { "GET", "/search", null },
        { "GET", "/mixed/6f9619ff-8b86-d011-b42d-00c04fc964ff?flag=true&when=2024-01-02T03:04:05Z", null },
        { "GET", "/mixed/not-a-guid?flag=true", null },
        { "GET", "/mixed/6f9619ff-8b86-d011-b42d-00c04fc964ff?flag=maybe", null },
        { "GET", "/enum?day=monday&amount=1.50&big=9000000000&ratio=0.25", null },
        { "GET", "/enum?day=funday", null },
        { "GET", "/enum?amount=abc", null },
        { "POST", "/body", "{\"name\":\"a\",\"age\":3}" },
        { "POST", "/body", "{ not json" },
        { "POST", "/body", "   " },
        { "POST", "/body", null },
        { "POST", "/heuristic", "{\"name\":\"h\",\"age\":5}" },
        { "GET", "/heuristic", null },
        { "POST", "/two", "{}" },
        { "GET", "/two", null },
        { "POST", "/validated", "{\"name\":null,\"age\":500}" },
        { "POST", "/validated", "{\"name\":\"ok\",\"age\":20}" },
        { "POST", "/skipped", "{\"name\":null,\"age\":500}" },
        { "GET", "/route/6f9619ff-8b86-d011-b42d-00c04fc964ff?tag=x", null },
        { "GET", "/route/zzz", null },
        { "GET", "/async", null },
        { "GET", "/void", null },
        { "GET", "/plain", null },
        { "GET", "/throws", null },
        { "GET", "/async-throws", null },
        { "GET", "/null", null },
        { "GET", "/object", null },
        { "GET", "/not-a-response", null },
        { "POST", "/raw", "hello" },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void Generated_and_reflected_routes_answer_alike(string method, string path, string? body)
    {
        ValidationPipeline.GlobalOptions = new ValidationOptions();

        var generated = Generated().HandleRawRequest(method, path, body);
        var reflected = Reflected().HandleRawRequest(method, path, body);

        Assert.Equal(reflected.StatusCode, generated.StatusCode);
        Assert.Equal(reflected.ContentType, generated.ContentType);
        Assert.Equal(reflected.GetBodyAsString(), generated.GetBodyAsString());
    }

    [Fact]
    public void Method_groups_and_lambdas_get_generated_invokers()
    {
        var generated = Generated();
        Assert.All(generated.GetRoutes().Values, def => Assert.NotNull(def.GeneratedInvoker));

        var reflected = Reflected();
        Assert.All(reflected.GetRoutes().Values, def => Assert.Null(def.GeneratedInvoker));

        var lambdas = new Router();
        lambdas.Get("/l/{id}", (int id) => Response.Ok($"{id}"));
        lambdas.Post("/l", async ([FromBody] Dto dto) => { await Task.Yield(); return Response.OkJson(dto); });
        Assert.All(lambdas.GetRoutes().Values, def => Assert.NotNull(def.GeneratedInvoker));
        Assert.Equal("7", lambdas.HandleRawRequest("GET", "/l/7", null).GetBodyAsString());
        Assert.Equal("{\"name\":\"z\",\"age\":1}", lambdas.HandleRawRequest("POST", "/l", "{\"name\":\"z\",\"age\":1}").GetBodyAsString());
    }

    [Fact]
    public void Signatures_the_generator_does_not_cover_keep_the_reflection_path()
    {
        var router = new Router();
        // A default value gives the lambda an anonymous delegate type.
        router.Get("/default", (int x = 5) => Response.Ok($"{x}"));
        // Form binding stays on the reflection binder.
        router.Post("/form", ([FromForm] Dto dto) => Response.Ok(dto?.Name ?? "-"));

        Assert.All(router.GetRoutes().Values, def => Assert.Null(def.GeneratedInvoker));
        Assert.Equal("0", router.HandleRawRequest("GET", "/default", null).GetBodyAsString());
        Assert.Equal("f", router.HandleRawRequest("POST", "/form", "name=f", contentType: "application/x-www-form-urlencoded").GetBodyAsString());
    }

    [Fact]
    public void Typed_parsing_matches_the_reflection_converter()
    {
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<int>("42", out var i) && i == 42);
        Assert.False(LiteAPI.Generated.GeneratedBinding.TryParse<int>("4.2", out _));
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<int?>("7", out var n) && n == 7);
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<DayOfWeek>("friday", out var d) && d == DayOfWeek.Friday);
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<decimal>("1.25", out var m) && m == 1.25m);
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<DateOnly>("2024-02-29", out var day) && day == new DateOnly(2024, 2, 29));
        Assert.True(LiteAPI.Generated.GeneratedBinding.TryParse<string>("s", out var s) && s == "s");
    }
}
