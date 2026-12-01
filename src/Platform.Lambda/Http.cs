using System.Text;
using System.Text.Json;

namespace Platform.Lambda;

/// <summary>A request as a function URL brings it (the shape of API Gateway's payload 2.0), with the header names in small letters.</summary>
public sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    /// <summary>Reads the event. Anything in another form is no request: the function URL never sends that.</summary>
    public static Request Read(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        var method = root.GetProperty("requestContext").GetProperty("http").GetProperty("method").GetString() ?? "";
        var path = root.GetProperty("rawPath").GetString() ?? "";
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("headers", out var given) && given.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in given.EnumerateObject())
            {
                // A header that came twice is one value with commas: then it has the wrong form, and is refused as such.
                var name = header.Name.ToLowerInvariant();
                headers[name] = headers.TryGetValue(name, out var before) ? $"{before},{header.Value.GetString()}" : header.Value.GetString() ?? "";
            }
        }

        var body = root.TryGetProperty("body", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()! : "";
        var encoded = root.TryGetProperty("isBase64Encoded", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new Request(method, path, headers, encoded ? Convert.FromBase64String(body) : Encoding.UTF8.GetBytes(body));
    }

    public string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>An answer as a function URL takes it. The body is always sent as base64, so that no byte is changed on the way.</summary>
public sealed record Answer(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public static Answer Result(int status, string result, params (string Name, string Value)[] headers) =>
        new(status, headers.Append(("content-type", "application/json; charset=utf-8")).ToDictionary(header => header.Item1, header => header.Item2, StringComparer.Ordinal),
            JsonSerializer.SerializeToUtf8Bytes(new { result }));

    public byte[] Write() => JsonSerializer.SerializeToUtf8Bytes(new { statusCode = Status, headers = Headers, body = Convert.ToBase64String(Body), isBase64Encoded = true });
}
