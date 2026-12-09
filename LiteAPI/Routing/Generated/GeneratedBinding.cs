using System.ComponentModel;
using LiteAPI.Http;
using LiteAPI.Routing;

namespace LiteAPI.Generated;

/// <summary>
/// A route's binder and invoker as emitted by the LiteAPI source generator:
/// binds the handler's arguments with their real types and calls it directly —
/// no <c>object[]</c>, no boxing, no <c>Expression.Compile</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask<Response> RouteInvoker(Delegate handler, LiteRequest request, Dictionary<string, string> routeParams, long? maxBodyBytes);

/// <summary>
/// Runtime support for code emitted by the LiteAPI source generator. Each
/// member does exactly what the reflection binder in <see cref="Router"/> does
/// for the same parameter, so a generated route and a reflected one answer
/// every request the same way. Not meant to be called by hand.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedBinding
{
    /// <summary>
    /// Parses a route or query value. The common types are parsed without
    /// boxing (each <typeparamref name="T"/> compiles to its own branch);
    /// everything else goes through the same converter as the reflection binder.
    /// </summary>
    public static bool TryParse<T>(string raw, out T value)
    {
        if (typeof(T) == typeof(string)) { value = (T)(object)raw; return true; }
        if (typeof(T) == typeof(int))
        {
            var ok = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v);
            value = Unsafe.As<int, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(long))
        {
            var ok = long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v);
            value = Unsafe.As<long, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(Guid))
        {
            var ok = Guid.TryParse(raw, out var v);
            value = Unsafe.As<Guid, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(bool))
        {
            var ok = bool.TryParse(raw, out var v);
            value = Unsafe.As<bool, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(double))
        {
            var ok = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v);
            value = Unsafe.As<double, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(decimal))
        {
            var ok = decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var v);
            value = Unsafe.As<decimal, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(float))
        {
            var ok = float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v);
            value = Unsafe.As<float, T>(ref v);
            return ok;
        }
        if (typeof(T) == typeof(DateTime))
        {
            var ok = DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var v);
            value = Unsafe.As<DateTime, T>(ref v);
            return ok;
        }

        // Nullable<>, enums, DateTimeOffset, DateOnly, TimeOnly and the rarer
        // primitives: the reflection binder's converter, unchanged.
        if (TypeConversion.TryConvert(raw, typeof(T), out var boxed))
        {
            value = (T)boxed!;
            return true;
        }
        value = default!;
        return false;
    }

    public static Response InvalidRouteValue(string name, string raw)
        => Response.BadRequest($"Invalid route value for '{name}': '{raw}'");

    public static Response InvalidQueryValue(string name, string raw)
        => Response.BadRequest($"Invalid query value for '{name}': '{raw}'");

    public static Response TooManyBodyParameters()
        => Response.BadRequest("Only one body/form parameter is supported per handler.");

    /// <summary>Methods whose unattributed complex parameters bind from the body.</summary>
    public static bool IsBodyMethod(string method)
        => method == "POST" || method == "PUT" || method == "PATCH";

    /// <summary>The whole request body, or the 413 response when it is over the limit.</summary>
    public static async ValueTask<BodyResult> ReadBodyAsync(LiteRequest request, long? maxBodyBytes)
    {
        try
        {
            return new BodyResult(await Router.ReadBodyAsync(request.BodyStream, maxBodyBytes).ConfigureAwait(false), null);
        }
        catch (Router.PayloadTooLargeException)
        {
            return new BodyResult(default, Response.PayloadTooLarge(maxBodyBytes is long limit
                ? $"Request body exceeds limit ({limit} bytes)."
                : "Payload Too Large"));
        }
    }

    /// <summary>
    /// Deserializes a JSON body. No body read, or a blank one, gives the
    /// default value; malformed JSON gives the 400 response in <paramref name="error"/>.
    /// </summary>
    public static bool TryReadJson<T>(ArraySegment<byte>? body, out T value, out Response? error)
    {
        error = null;
        value = default!;
        if (body is not { } bytes || Router.IsBlank(bytes)) return true;

        var result = Router.DeserializeJsonOrBadRequest(bytes, typeof(T));
        if (result is Response bad) // same rule as the reflection binder
        {
            error = bad;
            return false;
        }
        value = (T)result!;
        return true;
    }

    public static bool ValidationEnabled => ValidationPipeline.IsEnabled;

    public static Response? Validate(object? value) => Validate([value]);

    public static Response? Validate(object? first, object? second) => Validate([first, second]);

    /// <summary>DataAnnotations over the bound complex arguments; the 400 response when any fails.</summary>
    public static Response? Validate(params object?[] values)
    {
        List<ValidationFailure>? aggregated = null;
        foreach (var value in values)
        {
            if (value is null) continue;
            if (!ModelValidator.TryValidate(value, out var failures))
            {
                aggregated ??= new List<ValidationFailure>();
                aggregated.AddRange(failures);
            }
        }
        return aggregated is { Count: > 0 } ? ValidationPipeline.BuildFailureResponse(aggregated) : null;
    }

    /// <summary>A handler's return value as the response (Response, Task&lt;Response&gt;, Task, null…).</summary>
    public static ValueTask<Response> FromResult(object? result) => Router.FromHandlerResult(result);

    public static ValueTask<Response> HandlerFailed(Exception ex)
        => new(Response.InternalServerError(ex.InnerException?.Message ?? ex.Message));

    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct BodyResult
    {
        public BodyResult(ArraySegment<byte> body, Response? error)
        {
            Body = body;
            Error = error;
        }

        public ArraySegment<byte> Body { get; }
        public Response? Error { get; }
    }
}
