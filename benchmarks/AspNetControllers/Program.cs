// ASP.NET Core Web API with controllers ([ApiController]), default settings
// (console logging removed, as in every app here).

using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddControllers();

var app = builder.Build();
app.MapControllers();

app.Run($"http://127.0.0.1:{BenchData.Port()}");

[ApiController]
public sealed class BenchController : ControllerBase
{
    [HttpGet("/plaintext")]
    public string Plaintext() => BenchData.Hello;

    [HttpGet("/json")]
    public Message Json() => new(BenchData.Hello);

    [HttpGet("/items")]
    public Item[] Items() => BenchData.Items;

    [HttpGet("/users/{id}")]
    public User GetUser(int id) => BenchData.UserById(id);

    [HttpGet("/search")]
    public SearchResult Search([FromQuery] string q, [FromQuery] int page) => BenchData.Search(q, page);

    [HttpPost("/users")]
    public User Create([FromBody] CreateUserRequest body) => BenchData.Create(body);
}
