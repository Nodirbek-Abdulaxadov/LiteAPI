// Payloads shared by every benchmark app, so each framework serializes and
// binds exactly the same shapes.

public sealed record Message(string Text);

public sealed record Item(int Id, string Name, int Value);

public sealed record User(int Id, string Name, string Email, int Age);

public sealed record SearchResult(string Query, int Page, int PageSize, int Total);

/// <summary>JSON body of <c>POST /users</c>. A class with setters so every binder can fill it.</summary>
public sealed class CreateUserRequest
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public int Age { get; set; }
}

public static class BenchData
{
    public const string Hello = "Hello, World!";

    /// <summary>The 100-item list served by <c>/items</c>, built once.</summary>
    public static readonly Item[] Items = Enumerable.Range(1, 100)
        .Select(i => new Item(i, "Item " + i, i * 10))
        .ToArray();

    public static User UserById(int id) => new(id, "John Doe", "john@example.com", 30);

    public static SearchResult Search(string q, int page) => new(q, page, 20, 1000);

    public static User Create(CreateUserRequest r) => new(1, r.Name, r.Email, r.Age);

    public static int Port() =>
        int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 5080;
}
