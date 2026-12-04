using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Google;

/// <summary>
/// The store in Firestore's default database, over its REST interface. A delivery is a document in "deliveries" named by the SHA-256
/// of its body, made only if it is not there: that is "once". A run is a document in "runs" that moves only forward: its rank must be
/// greater. Both are written in one commit, which Firestore applies whole or not at all, and the run's write holds only if the run is
/// still as it was read: so a new delivery is counted in the run exactly once. The page asks for the runs whose "shown_repository" is
/// the repository, by "shown_key" from the newest: one composite index, which the stack makes. Only runs that the repository
/// started itself have those two fields.
/// </summary>
public sealed class Firestore(HttpClient http, Uri api, string project, ITokens tokens) : IStore
{
    public const string Deliveries = "deliveries", Runs = "runs";

    /// <summary>Where Google's Firestore is. The emulator in the tests is elsewhere.</summary>
    public static readonly Uri Google = new("https://firestore.googleapis.com/v1/");

    const int Tries = 5;
    static readonly string[] Fields = ["repository", "run", "attempt", "workflow", "event", "status", "conclusion", "created_at", "started_at", "updated_at", "rank", "from_fork", "shown_repository", "shown_key"];

    readonly string _root = $"projects/{project}/databases/(default)/documents";

    /// <summary>
    /// GitHub sends the news of one run within moments, and Cloud Run answers them at once, so two requests often write the same run.
    /// Firestore then refuses the one whose run was no longer as it was read. That one is read and tried again here, a few times, a
    /// little later each time: GitHub would not send it again. Trying again is safe, because the delivery is made only if it is not
    /// there.
    /// </summary>
    public async Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await TakeOnceAsync(arrival, cancel) is { } taken)
                return taken;
            if (attempt >= Tries)
                throw new FirestoreException("the run changed under every try", HttpStatusCode.Conflict);
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(20, 60) * attempt), cancel);
        }
    }

    /// <summary>What became of the delivery, or null when the run changed between reading and writing it.</summary>
    async Task<Taken?> TakeOnceAsync(Arrival arrival, CancellationToken cancel)
    {
        JsonObject[] writes = [Delivery(arrival)];
        if (arrival.Run is { } run)
        {
            var name = $"{_root}/{Runs}/{Key(run)}";
            var known = await GetAsync(name, cancel);
            var newer = known is null || Text(known, "rank") is not { } rank || string.CompareOrdinal(rank, Rank.Of(run)) < 0;
            // The run is written as it was read, or not at all: a run that is not there yet must still not be there, one that is there
            // must not have changed since.
            var unchanged = known is null ? new JsonObject { ["exists"] = false } : new JsonObject { ["updateTime"] = known["updateTime"]!.GetValue<string>() };
            writes = [.. writes, newer ? Forward(name, run, unchanged) : Counted(name, unchanged)];
        }

        if (await CommitAsync(writes, cancel) is null)
            return Taken.New;
        // Firestore does not say which of the two writes it refused. If the delivery is there, it was this one.
        if (await GetAsync($"{_root}/{Deliveries}/{arrival.Fingerprint}", cancel) is not null)
            return Taken.Already;
        return null;
    }

    public async Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel)
    {
        var query = new JsonObject
        {
            ["structuredQuery"] = new JsonObject
            {
                ["from"] = new JsonArray(new JsonObject { ["collectionId"] = Runs }),
                ["where"] = new JsonObject
                {
                    ["fieldFilter"] = new JsonObject { ["field"] = Path("shown_repository"), ["op"] = "EQUAL", ["value"] = Value(repository) },
                },
                ["orderBy"] = new JsonArray(new JsonObject { ["field"] = Path("shown_key"), ["direction"] = "DESCENDING" }),
                ["limit"] = 50,
            },
        };
        using var answer = await SendAsync(HttpMethod.Post, $"{_root}:runQuery", query, cancel);
        if (!answer.IsSuccessStatusCode)
            throw await ProblemAsync(answer, cancel);
        var results = JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancel))!.AsArray();
        return [.. results.Select(result => result?["document"]).OfType<JsonNode>().Select(document => new LiveRun(
            long.Parse(Text(document, "run")!, CultureInfo.InvariantCulture), int.Parse(Text(document, "attempt")!, CultureInfo.InvariantCulture), Text(document, "workflow")!,
            Text(document, "event")!, Text(document, "status")!, Text(document, "conclusion"), Moment(Text(document, "created_at")!),
            Text(document, "started_at") is { } started ? Moment(started) : null, Moment(Text(document, "updated_at")!)))];
    }

    /// <summary>
    /// The document under the name of a run: the SHA-256 of the repository and the run's number, so that no name GitHub sends can
    /// break out of "runs" or reach another document.
    /// </summary>
    internal static string Key(Run run) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{run.Repository}#{run.Id.ToString(CultureInfo.InvariantCulture)}")));

    JsonObject Delivery(Arrival arrival)
    {
        var fields = new JsonObject
        {
            // Kept for good, as on Azure and AWS: a recorded body that came again after it was gone would count as new.
            ["received_at"] = Value(Written(arrival.At)),
        };
        if (arrival.Run is { } run)
            fields["about"] = Value($"{run.Repository}#{run.Id.ToString(CultureInfo.InvariantCulture)}");
        if (arrival.Aside is { } aside)
            fields["aside"] = Value(aside);
        return new JsonObject
        {
            ["update"] = new JsonObject { ["name"] = $"{_root}/{Deliveries}/{arrival.Fingerprint}", ["fields"] = fields },
            ["currentDocument"] = new JsonObject { ["exists"] = false },
        };
    }

    /// <summary>Every field from this delivery, because it is newer than what the run has, and one more delivery counted.</summary>
    static JsonObject Forward(string name, Run run, JsonObject unchanged)
    {
        var fields = new JsonObject
        {
            ["repository"] = Value(run.Repository),
            ["run"] = new JsonObject { ["integerValue"] = run.Id.ToString(CultureInfo.InvariantCulture) },
            ["attempt"] = new JsonObject { ["integerValue"] = run.Attempt.ToString(CultureInfo.InvariantCulture) },
            ["workflow"] = Value(run.Workflow),
            ["event"] = Value(run.Event),
            ["status"] = Value(run.Status),
            ["conclusion"] = Value(run.Conclusion),
            ["created_at"] = Value(Written(run.CreatedAt)),
            ["started_at"] = Value(run.StartedAt is { } started ? Written(started) : null),
            ["updated_at"] = Value(Written(run.UpdatedAt)),
            ["rank"] = Value(Rank.Of(run)),
            ["from_fork"] = new JsonObject { ["booleanValue"] = run.FromFork },
        };
        // A run of a fork's pull request is kept, and has no place among the newest: so it is never shown. A field that the mask names
        // and the write does not hold is taken away.
        if (!run.FromFork)
        {
            fields["shown_repository"] = Value(run.Repository);
            fields["shown_key"] = Value(Rank.Shown(run));
        }

        return new JsonObject
        {
            ["update"] = new JsonObject { ["name"] = name, ["fields"] = fields },
            // Only these fields: "seen" is counted on below, and would be lost by a write of the whole document.
            ["updateMask"] = new JsonObject { ["fieldPaths"] = new JsonArray([.. Fields.Select(field => JsonValue.Create(field))]) },
            ["updateTransforms"] = One(),
            ["currentDocument"] = unchanged,
        };
    }

    /// <summary>Only one more delivery counted: the run stays as it is.</summary>
    static JsonObject Counted(string name, JsonObject unchanged) => new()
    {
        ["transform"] = new JsonObject { ["document"] = name, ["fieldTransforms"] = One() },
        ["currentDocument"] = unchanged,
    };

    static JsonArray One() => new(new JsonObject { ["fieldPath"] = "seen", ["increment"] = new JsonObject { ["integerValue"] = "1" } });

    /// <summary>Null when every write was made; otherwise why one of them was refused, which leaves all of them unmade.</summary>
    async Task<string?> CommitAsync(JsonObject[] writes, CancellationToken cancel)
    {
        using var answer = await SendAsync(HttpMethod.Post, $"{_root}:commit", new JsonObject { ["writes"] = new JsonArray([.. writes]) }, cancel);
        if (answer.IsSuccessStatusCode)
            return null;
        var problem = await ProblemAsync(answer, cancel);
        // A document that is there or not there, or not as it was read; or another commit on the same documents at the same moment.
        return problem.Status is "ALREADY_EXISTS" or "FAILED_PRECONDITION" or "NOT_FOUND" or "ABORTED" ? problem.Status : throw problem;
    }

    /// <summary>A document by its path below the database, such as "runs/…", or null if it is not there. For the tests.</summary>
    internal Task<JsonNode?> ReadAsync(string path, CancellationToken cancel) => GetAsync($"{_root}/{path}", cancel);

    /// <summary>The document, or null if it is not there.</summary>
    async Task<JsonNode?> GetAsync(string name, CancellationToken cancel)
    {
        using var answer = await SendAsync(HttpMethod.Get, name, null, cancel);
        if (answer.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!answer.IsSuccessStatusCode)
            throw await ProblemAsync(answer, cancel);
        return JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancel));
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, new Uri(api, path));
        request.Headers.Authorization = await tokens.HeaderAsync(cancel);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await http.SendAsync(request, cancel);
    }

    /// <summary>Google's word for what went wrong. Nothing else of the answer is kept: it could say anything.</summary>
    static async Task<FirestoreException> ProblemAsync(HttpResponseMessage answer, CancellationToken cancel)
    {
        string? status = null;
        try
        {
            var error = JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancel)) switch
            {
                JsonArray array => array.FirstOrDefault()?["error"],
                var node => node?["error"],
            };
            status = error?["status"]?.GetValue<string>();
        }
        catch (JsonException)
        {
        }

        return new FirestoreException(status is { Length: <= 40 } && status.All(c => c is >= 'A' and <= 'Z' or '_') ? status : "UNKNOWN", answer.StatusCode);
    }

    static JsonObject Path(string field) => new() { ["fieldPath"] = field };

    static JsonObject Value(string? text) => text is null ? new JsonObject { ["nullValue"] = null } : new JsonObject { ["stringValue"] = text };

    /// <summary>A field of a document as text: a string or a whole number, and null if it is null or not there.</summary>
    static string? Text(JsonNode document, string field) =>
        document["fields"]?[field] is { } value ? value["stringValue"]?.GetValue<string>() ?? value["integerValue"]?.GetValue<string>() : null;

    static string Written(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    static DateTime Moment(string text) => DateTime.ParseExact(text, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}

/// <summary>Firestore refused or failed, with Google's word for it (such as ABORTED) and the HTTP status. Worth trying again later.</summary>
public sealed class FirestoreException(string status, HttpStatusCode code) : Exception($"Firestore: {status} ({(int)code})")
{
    public string Status { get; } = status;

    public HttpStatusCode Code { get; } = code;
}
