using System.Text;
using System.Text.Json;
using Platform.Receiving;

namespace Platform.Lambda;

/// <summary>Requests and answers in the form of a function URL (the shape of API Gateway's payload 2.0).</summary>
public static class FunctionUrl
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

    /// <summary>The answer as a function URL takes it. The body is always sent as base64, so that no byte is changed on the way.</summary>
    public static byte[] Write(this Answer answer) =>
        JsonSerializer.SerializeToUtf8Bytes(new { statusCode = answer.Status, headers = answer.Headers, body = Convert.ToBase64String(answer.Body), isBase64Encoded = true });
}
