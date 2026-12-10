// FastEndpoints on ASP.NET Core, default settings (console logging removed,
// as in every app here). Endpoints are AllowAnonymous: FastEndpoints is
// secure by default and this app has no authentication.

using FastEndpoints;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddFastEndpoints();

var app = builder.Build();
app.UseFastEndpoints();

app.Run($"http://127.0.0.1:{BenchData.Port()}");

public sealed class PlaintextEndpoint : EndpointWithoutRequest
{
    public override void Configure()
    {
        Get("/plaintext");
        AllowAnonymous();
    }

    public override Task HandleAsync(CancellationToken ct) => Send.StringAsync(BenchData.Hello, cancellation: ct);
}

public sealed class JsonEndpoint : EndpointWithoutRequest<Message>
{
    public override void Configure()
    {
        Get("/json");
        AllowAnonymous();
    }

    public override Task HandleAsync(CancellationToken ct) => Send.OkAsync(new Message(BenchData.Hello), ct);
}

public sealed class ItemsEndpoint : EndpointWithoutRequest<Item[]>
{
    public override void Configure()
    {
        Get("/items");
        AllowAnonymous();
    }

    public override Task HandleAsync(CancellationToken ct) => Send.OkAsync(BenchData.Items, ct);
}

public sealed class UserIdRequest
{
    public int Id { get; set; }
}

public sealed class GetUserEndpoint : Endpoint<UserIdRequest, User>
{
    public override void Configure()
    {
        Get("/users/{id}");
        AllowAnonymous();
    }

    public override Task HandleAsync(UserIdRequest req, CancellationToken ct) => Send.OkAsync(BenchData.UserById(req.Id), ct);
}

public sealed class SearchRequest
{
    public string Q { get; set; } = "";
    public int Page { get; set; }
}

public sealed class SearchEndpoint : Endpoint<SearchRequest, SearchResult>
{
    public override void Configure()
    {
        Get("/search");
        AllowAnonymous();
    }

    public override Task HandleAsync(SearchRequest req, CancellationToken ct) => Send.OkAsync(BenchData.Search(req.Q, req.Page), ct);
}

public sealed class CreateUserEndpoint : Endpoint<CreateUserRequest, User>
{
    public override void Configure()
    {
        Post("/users");
        AllowAnonymous();
    }

    public override Task HandleAsync(CreateUserRequest req, CancellationToken ct) => Send.OkAsync(BenchData.Create(req), ct);
}
