using System.Security.Cryptography;
using System.Text.Json;
using Platform.Core;

namespace Platform.Receiving;

/// <summary>
/// What a receiver is for: GitHub's deliveries for one feed, the repository whose runs the page shows, the origins of the one site
/// that may read them in a browser, how long one reading of the store is given to everybody, and the name of the level in a log line
/// as the cloud's log reads it, in capitals if it wants them. Nothing in it names another cloud (the owner's rule).
/// </summary>
/// <summary>
/// The front door: one address before every copy of the site, which sends a reader to whichever copy answers. Its page reads the
/// receiver of that copy, so every receiver lets it read, as exactly this origin: https, this host, no port, no path.
/// </summary>
public static class FrontDoor
{
    public const string Origin = "https://oplf.dev";
}

public sealed record Place(string Feed, string Repository, IReadOnlySet<string> Origins, TimeSpan Fresh, string LevelName = "level", bool LevelInCapitals = false);

/// <summary>
/// The receiver on AWS Lambda and on Google's Cloud Run: GitHub's deliveries for one feed, and /live.json, with the same answers as
/// on Azure (docs/contract-github.md). There is no worker here: a delivery is checked, kept and applied in the same request. The store
/// is touched only after GitHub's signature is right.
/// </summary>
public sealed class Receiver(Place settings, byte[] secret, IStore store, TimeProvider clock, TextWriter log)
{
    readonly TimeSpan Fresh = settings.Fresh;
    static readonly TimeSpan Failed = TimeSpan.FromSeconds(3);
    static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);
    static readonly JsonSerializerOptions Written = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // Stands in for a feed that does not exist, so that asking for one takes as long as a wrong signature.
    readonly byte[] _nobody = RandomNumberGenerator.GetBytes(64);
    readonly Lock _lock = new();
    readonly Dictionary<(string Feed, string Reason), (int Count, long? Last)> _refused = [];
    const int Remembered = 4096;
    readonly HashSet<string> _known = new(StringComparer.Ordinal);
    readonly Queue<string> _order = new();
    Task<Snapshot>? _current;

    public async Task<Answer> AnswerAsync(Request request, CancellationToken cancel)
    {
        // After every request, whatever it was: there is no timer, because Lambda freezes a copy between requests.
        try
        {
            return await ReplyAsync(request, cancel);
        }
        finally
        {
            SayRefused();
        }
    }

    async Task<Answer> ReplyAsync(Request request, CancellationToken cancel)
    {
        if (request.Path == "/live.json")
            return request.Method == "GET" ? await LiveAsync(request) : Answer.Result(405, "only GET");
        if (!request.Path.StartsWith("/hooks/", StringComparison.Ordinal) || request.Path.Count(c => c == '/') != 2)
            return Answer.Result(404, "no such address");
        if (request.Method != "POST")
            return Answer.Result(405, "only POST");

        // Only GitHub's feeds are here. A feed of another name does not exist, as an unknown feed of GitHub's does not.
        var feed = request.Path["/hooks/".Length..];
        if (!feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal))
            return Answer.Result(404, "no such address");
        var delivery = Delivery.Read([request.Header("x-github-delivery")], [request.Header("x-hub-signature-256")]);
        if (delivery is null)
            return Refuse(feed, 400, "malformed");
        if (request.Body.Length > Limits.BodyBytes)
            return Refuse(feed, 413, "too large");
        if (!delivery.IsSignedBy([feed == settings.Feed ? secret : _nobody], request.Body))
            return Refuse(feed, 401, "refused", "wrong signature");

        // From here on it is GitHub's. Kept under the fingerprint of its body, whatever id came with it.
        var now = clock.GetUtcNow();
        Arrival arrival;
        try
        {
            arrival = new Arrival(Convert.ToHexStringLower(SHA256.HashData(request.Body)), now, Run.Read(request.Body, now), null);
        }
        catch (UnreadableException problem)
        {
            arrival = new Arrival(Convert.ToHexStringLower(SHA256.HashData(request.Body)), now, null, problem.Message);
        }

        // A body that this copy has kept or found already is not asked for again: the store keeps deliveries for good, and a signed
        // body that somebody sends again and again would otherwise cost a read each time.
        Taken taken;
        try
        {
            taken = Known(arrival.Fingerprint) ? Taken.Already : await store.TakeAsync(arrival, cancel);
            Remember(arrival.Fingerprint);
        }
        catch (Exception problem) when (problem is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            Say("error", $"{settings.Feed} {arrival.Fingerprint}: not stored ({problem.GetType().Name})");
            return Answer.Result(503, "not stored", ("retry-after", "2"));
        }

        Say(arrival.Aside is null ? "info" : "warning", $"{settings.Feed} {arrival.Fingerprint}: {taken}{(arrival.Aside is null ? "" : $", set aside: {arrival.Aside}")}");
        return taken == Taken.New ? Answer.Result(202, "stored") : Answer.Result(200, "already here");
    }

    /// <summary>The newest runs: the same answer for everybody, read at most once in <see cref="Place.Fresh"/> by this copy.</summary>
    async Task<Answer> LiveAsync(Request request)
    {
        var headers = new List<(string, string)> { ("vary", "Origin"), ("x-content-type-options", "nosniff") };
        if (request.Header("origin") is { } origin && settings.Origins.Contains(origin))
            headers.Add(("access-control-allow-origin", origin));

        Task<Snapshot> reading;
        var first = false;
        lock (_lock)
        {
            // A reading that ended without a result at all is not kept either: the next question tries again.
            if (_current is null || (_current.IsCompleted && (!_current.IsCompletedSuccessfully || clock.GetElapsedTime(_current.Result.At) >= (_current.Result.Text is null ? Failed : Fresh))))
            {
                _current = ReadAsync();
                first = true;
            }

            reading = _current;
        }

        var snapshot = await reading;
        if (snapshot.Text is null)
        {
            if (first)
                Say("error", $"the newest runs could not be read ({snapshot.Problem})");
            return NotRead(headers);
        }

        headers.AddRange([("cache-control", $"public, max-age={(int)Fresh.TotalSeconds}"), ("content-type", "application/json")]);
        return new Answer(200, headers.ToDictionary(header => header.Item1, header => header.Item2, StringComparer.Ordinal), snapshot.Text);
    }

    /// <summary>What the page gets when nothing could be read: ask again in ten seconds, and nothing else.</summary>
    public static Answer NotRead(List<(string, string)>? headers = null)
    {
        headers ??= [("vary", "Origin"), ("x-content-type-options", "nosniff")];
        headers.AddRange([("retry-after", "10"), ("cache-control", "no-store")]);
        return new Answer(503, headers.ToDictionary(header => header.Item1, header => header.Item2, StringComparer.Ordinal), []);
    }

    // Not cancelled when the question that started it goes away: the others still want it.
    async Task<Snapshot> ReadAsync()
    {
        try
        {
            var runs = await store.NewestAsync(settings.Repository, CancellationToken.None);
            var text = JsonSerializer.SerializeToUtf8Bytes(new { settings.Repository, ReadAt = clock.GetUtcNow().UtcDateTime, Runs = runs }, Written);
            return new Snapshot(text, clock.GetTimestamp(), null);
        }
        catch (Exception problem)
        {
            // Any reason, also a time that ran out in the cloud's client: nobody cancels this reading.
            return new Snapshot(null, clock.GetTimestamp(), problem.GetType().Name);
        }
    }

    bool Known(string fingerprint)
    {
        lock (_lock)
            return _known.Contains(fingerprint);
    }

    /// <summary>The last <see cref="Remembered"/> bodies that the store holds, oldest out first.</summary>
    void Remember(string fingerprint)
    {
        lock (_lock)
        {
            if (!_known.Add(fingerprint))
                return;
            _order.Enqueue(fingerprint);
            if (_order.Count > Remembered)
                _known.Remove(_order.Dequeue());
        }
    }

    /// <summary>Refused, and counted for <see cref="SayRefused"/>.</summary>
    Answer Refuse(string feed, int status, string result, string? reason = null)
    {
        // A feed that does not exist is said as such, and not by the name that was sent: names can be made up without end.
        var key = (feed == settings.Feed ? feed : "a feed that does not exist", reason ?? result);
        lock (_lock)
        {
            var (count, last) = _refused.GetValueOrDefault(key);
            _refused[key] = (count + 1, last);
        }

        return status == 413 ? Answer.Result(status, result, ("connection", "close")) : Answer.Result(status, result);
    }

    /// <summary>
    /// Says what was refused, at most once a minute for each feed and reason, so that nobody can fill the log. What is left of
    /// the last minute waits for the next request. A copy that is taken away says it with <paramref name="all"/>, if it is told
    /// in time; if not, those are never said.
    /// </summary>
    public void SayRefused(bool all = false)
    {
        var due = new List<string>();
        lock (_lock)
        {
            foreach (var (key, (count, last)) in _refused.ToArray())
            {
                if (count == 0 || (!all && last is { } then && clock.GetElapsedTime(then) < Pause))
                    continue;
                due.Add($"{key.Feed}: refused {count} since the last line like this, {key.Reason}");
                _refused[key] = (0, clock.GetTimestamp());
            }
        }

        foreach (var line in due)
            Say("warning", line);
    }

    void Say(string level, string message)
    {
        lock (log)
            log.WriteLine(JsonSerializer.Serialize(new Dictionary<string, string> { [settings.LevelName] = settings.LevelInCapitals ? level.ToUpperInvariant() : level, ["message"] = message }));
    }

    sealed record Snapshot(byte[]? Text, long At, string? Problem);
}
