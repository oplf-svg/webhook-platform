using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// The part of Firestore's REST interface that the store uses, in memory, with Firestore's rules for preconditions and its answers to
/// them: so that the tests of the store also run where there is no emulator. CI runs the same tests against Google's emulator
/// (FirestoreStoreTests), which is what this fake is measured against.
/// </summary>
sealed class FirestoreFake : HttpMessageHandler
{
    readonly Lock _lock = new();
    readonly Dictionary<string, (JsonObject Fields, string UpdateTime)> _documents = new(StringComparer.Ordinal);
    long _clock;

    /// <summary>Asked before each call; an answer it gives is given instead, and the call is not made.</summary>
    public Func<HttpRequestMessage, string, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Commits whose answer is lost on the way back after they were made, as when the process dies or the network breaks.</summary>
    public int LoseAnswers { get; set; }

    public int Commits { get; private set; }

    public JsonObject? Fields(string name)
    {
        lock (_lock)
            return _documents.TryGetValue(name, out var document) ? (JsonObject)document.Fields.DeepClone() : null;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)["/v1/".Length..];
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        if (Before?.Invoke(request, path) is { } instead)
            return instead;
        lock (_lock)
        {
            if (request.Method == HttpMethod.Get)
                return _documents.TryGetValue(path, out var document) ? Ok(Document(path, document)) : Error(HttpStatusCode.NotFound, "NOT_FOUND");
            if (path.EndsWith(":commit", StringComparison.Ordinal))
            {
                var answer = Commit(body!["writes"]!.AsArray());
                if (answer.IsSuccessStatusCode && LoseAnswers > 0)
                {
                    LoseAnswers--;
                    throw new HttpRequestException("the answer was lost");
                }

                return answer;
            }

            if (path.EndsWith(":runQuery", StringComparison.Ordinal))
                return Ok(Query(path[..^":runQuery".Length], body!["structuredQuery"]!));
        }

        return Error(HttpStatusCode.NotFound, "NOT_FOUND");
    }

    HttpResponseMessage Commit(JsonArray writes)
    {
        Commits++;
        var changed = new Dictionary<string, (JsonObject Fields, string UpdateTime)?>(StringComparer.Ordinal);
        var time = $"2026-12-01T12:00:00.{++_clock:D6}Z";
        (JsonObject Fields, string UpdateTime)? Now(string name) => changed.TryGetValue(name, out var was) ? was : _documents.TryGetValue(name, out var document) ? document : null;

        foreach (var write in writes.Select(write => write!.AsObject()))
        {
            var name = write["update"]?["name"]?.GetValue<string>() ?? write["transform"]!["document"]!.GetValue<string>();
            var current = Now(name);
            if (write["currentDocument"] is { } precondition)
            {
                if (precondition["exists"] is { } exists)
                {
                    if (exists.GetValue<bool>() && current is null)
                        return Error(HttpStatusCode.NotFound, "NOT_FOUND");
                    if (!exists.GetValue<bool>() && current is not null)
                        return Error(HttpStatusCode.Conflict, "ALREADY_EXISTS");
                }

                if (precondition["updateTime"] is { } when && (current is null || current.Value.UpdateTime != when.GetValue<string>()))
                    return Error(HttpStatusCode.BadRequest, "FAILED_PRECONDITION");
            }

            var fields = current is { } found ? (JsonObject)found.Fields.DeepClone() : [];
            if (write["update"] is { } update)
            {
                var given = update["fields"]?.AsObject() ?? [];
                if (write["updateMask"]?["fieldPaths"]?.AsArray() is { } mask)
                {
                    foreach (var field in mask.Select(field => field!.GetValue<string>()))
                    {
                        fields.Remove(field);
                        if (given[field] is { } value)
                            fields[field] = value.DeepClone();
                    }
                }
                else
                {
                    fields = (JsonObject)given.DeepClone();
                }
            }

            foreach (var transform in (write["updateTransforms"] ?? write["transform"]?["fieldTransforms"])?.AsArray() ?? [])
            {
                var field = transform!["fieldPath"]!.GetValue<string>();
                var by = long.Parse(transform["increment"]!["integerValue"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                var was = fields[field]?["integerValue"]?.GetValue<string>() is { } text ? long.Parse(text, CultureInfo.InvariantCulture) : 0;
                fields[field] = new JsonObject { ["integerValue"] = (was + by).ToString(CultureInfo.InvariantCulture) };
            }

            changed[name] = (fields, time);
        }

        foreach (var (name, document) in changed)
            _documents[name] = document!.Value;
        return Ok(new JsonObject { ["commitTime"] = time });
    }

    JsonArray Query(string root, JsonNode query)
    {
        var collection = query["from"]![0]!["collectionId"]!.GetValue<string>();
        var filter = query["where"]!["fieldFilter"]!;
        var (field, wanted) = (filter["field"]!["fieldPath"]!.GetValue<string>(), filter["value"]!["stringValue"]!.GetValue<string>());
        Assert.Equal("EQUAL", filter["op"]!.GetValue<string>());
        var order = query["orderBy"]![0]!;
        Assert.Equal("DESCENDING", order["direction"]!.GetValue<string>());
        var by = order["field"]!["fieldPath"]!.GetValue<string>();
        var found = _documents.Where(document => document.Key.StartsWith($"{root}/{collection}/", StringComparison.Ordinal)
                && document.Value.Fields[field]?["stringValue"]?.GetValue<string>() == wanted && document.Value.Fields[by]?["stringValue"] is not null)
            .OrderByDescending(document => document.Value.Fields[by]!["stringValue"]!.GetValue<string>(), StringComparer.Ordinal)
            .Take(query["limit"]!.GetValue<int>());
        var answer = new JsonArray([.. found.Select(document => (JsonNode)new JsonObject { ["document"] = Document(document.Key, document.Value), ["readTime"] = "2026-12-01T12:00:00Z" })]);
        return answer.Count > 0 ? answer : [new JsonObject { ["readTime"] = "2026-12-01T12:00:00Z" }];
    }

    static JsonObject Document(string name, (JsonObject Fields, string UpdateTime) document) =>
        new() { ["name"] = name, ["fields"] = document.Fields.DeepClone(), ["createTime"] = document.UpdateTime, ["updateTime"] = document.UpdateTime };

    static HttpResponseMessage Ok(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode code, string status) =>
        new(code) { Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["code"] = (int)code, ["message"] = "fake", ["status"] = status } }.ToJsonString(), Encoding.UTF8, "application/json") };
}
