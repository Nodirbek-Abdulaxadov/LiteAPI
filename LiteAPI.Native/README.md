# LiteAPI.Native

The native Rust (tokio + httparse) HTTP/1.1 listener behind
[LiteAPI.Core](https://www.nuget.org/packages/LiteAPI.Core) (`app.RunWithRust()`) and
[LiteAPI.AspNetCore](https://www.nuget.org/packages/LiteAPI.AspNetCore) (`builder.WebHost.UseLiteRust()`),
for Windows, Linux and macOS on x64 and arm64.

Those packages depend on it; there is nothing to call here directly.
See https://github.com/Nodirbek-Abdulaxadov/LiteAPI.
