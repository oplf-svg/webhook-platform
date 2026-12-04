using System.Text.Json;

namespace Platform.Receiving;

/// <summary>A request as it came, with the header names in small letters. A header that came twice is one value with commas.</summary>
public sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>An answer as it goes, whatever the cloud carries it in.</summary>
public sealed record Answer(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public static Answer Result(int status, string result, params (string Name, string Value)[] headers) =>
        new(status, headers.Append(("content-type", "application/json; charset=utf-8")).ToDictionary(header => header.Item1, header => header.Item2, StringComparer.Ordinal),
            JsonSerializer.SerializeToUtf8Bytes(new { result }));
}
