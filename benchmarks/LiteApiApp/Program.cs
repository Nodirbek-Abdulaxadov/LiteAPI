// LiteAPI, default settings. `LiteApiApp managed` serves on the HttpListener
// host, `LiteApiApp rust` on the Rust listener (default: managed).

using LiteAPI;

var rust = args.Length > 0 && args[0] == "rust";
var port = BenchData.Port();

var builder = LiteWebApplication.CreateBuilder(args);
builder.Configure(c => c.Urls = [$"http://127.0.0.1:{port}/"]);

var app = builder.Build();

app.Get("/plaintext", () => Response.Text(BenchData.Hello));
app.Get("/json", () => Response.OkJson(new Message(BenchData.Hello)));
app.Get("/items", () => Response.OkJson(BenchData.Items));
app.Get("/users/{id}", (int id) => Response.OkJson(BenchData.UserById(id)));
app.Get("/search", (string q, int page) => Response.OkJson(BenchData.Search(q, page)));
app.Post("/users", (CreateUserRequest body) => Response.OkJson(BenchData.Create(body)));

if (rust)
{
    // The Rust listener takes its address from LITEAPI_RUST_ADDR.
    Environment.SetEnvironmentVariable("LITEAPI_RUST_ADDR", $"127.0.0.1:{port}");
    app.RunWithRust();
}
else
{
    app.Run();
}
