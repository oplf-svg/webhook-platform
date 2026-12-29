using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core;
using Platform.Lambda;
using Platform.Receiving;
using Xunit;

namespace Platform.Tests;

/// <summary>A store in memory with the rules that DynamoDB has to keep too: the reference that the other is measured against.</summary>
sealed class MemoryStore : IStore
{
    readonly Lock _lock = new();
    readonly HashSet<string> _deliveries = new(StringComparer.Ordinal);
    readonly Dictionary<(string, long), (LiveRun Row, string Rank, int Seen, bool Fork, string Shown)> _runs = [];

    public bool Broken { get; set; }

    public int Seen(string repository, long id)
    {
        lock (_lock)
            return _runs[(repository, id)].Seen;
    }

    public int Reads { get; private set; }

    public int Takes { get; private set; }

    /// <summary>What reading throws, if it does: as a time that runs out in AWS's library does.</summary>
    public Exception? Throws { get; set; }

    public Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel)
    {
        lock (_lock)
        {
            Takes++;
            if (Broken)
                throw new IOException("broken");
            if (!_deliveries.Add(arrival.Fingerprint))
                return Task.FromResult(Taken.Already);
            if (arrival.Run is { } run)
            {
                var key = (run.Repository, run.Id);
                var rank = Rank.Of(run);
                var row = new LiveRun(run.Id, run.Attempt, run.Workflow, run.Event, run.Status, run.Conclusion, run.CreatedAt.UtcDateTime, run.StartedAt?.UtcDateTime, run.UpdatedAt.UtcDateTime);
                _runs[key] = _runs.TryGetValue(key, out var was)
                    ? string.CompareOrdinal(rank, was.Rank) > 0 ? (row, rank, was.Seen + 1, run.FromFork, Rank.Shown(run)) : was with { Seen = was.Seen + 1 }
                    : (row, rank, 1, run.FromFork, Rank.Shown(run));
            }

            return Task.FromResult(Taken.New);
        }
    }

    public Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel)
    {
        lock (_lock)
        {
            Reads++;
            if (Throws is { } problem)
                throw problem;
            if (Broken)
                throw new IOException("broken");
            return Task.FromResult<IReadOnlyList<LiveRun>>(_runs.Where(run => run.Key.Item1 == repository && !run.Value.Fork)
                .OrderByDescending(run => run.Value.Shown, StringComparer.Ordinal).Take(50).Select(run => run.Value.Row).ToList());
        }
    }
}

/// <summary>What every store has to do. Run against the store in memory here, and against DynamoDB Local where it is.</summary>
public abstract class StoreContract
{
    protected static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    protected abstract Task<IStore> MakeAsync();

    /// <summary>How many different deliveries the run has counted.</summary>
    protected abstract Task<int> SeenAsync(IStore store, string repository, long id);

    internal static Arrival Arrival(JsonNode body) => Of(body);

    protected static Arrival Of(JsonNode body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        return new Arrival(Convert.ToHexStringLower(SHA256.HashData(bytes)), Now, Run.Read(bytes, Now), null);
    }

    static JsonNode Started(long id = 7, int attempt = 1) => GitHubEvents.Run(id: id, attempt: attempt, status: "in_progress", updated: "2026-12-01T02:18:00Z");

    static JsonNode Over(long id = 7, int attempt = 1, string updated = "2026-12-01T02:21:09Z") => GitHubEvents.Run(id: id, attempt: attempt, status: "completed", conclusion: "success", updated: updated);

    [Fact]
    public async Task The_same_body_is_kept_once_under_any_id()
    {
        var store = await MakeAsync();
        Assert.Equal(Taken.New, await store.TakeAsync(Of(Over()), CancellationToken.None));
        Assert.Equal(Taken.Already, await store.TakeAsync(Of(Over()), CancellationToken.None));
        var run = Assert.Single(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
        Assert.Equal(("completed", "success"), (run.Status, run.Conclusion));
    }

    [Fact]
    public async Task The_same_body_many_times_at_once_is_kept_and_counted_once()
    {
        var store = await MakeAsync();
        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.TakeAsync(Of(Over()), CancellationToken.None))));
        Assert.Equal(1, taken.Count(one => one == Taken.New));
        Assert.Equal(1, await SeenAsync(store, "oplf-svg/cloud-labs", 7));
    }

    [Fact]
    public async Task In_any_order_the_run_ends_as_the_newest_news_said()
    {
        var life = new[] { GitHubEvents.Run(id: 7, status: "queued", updated: "2026-12-01T02:17:41Z"), Started(), Over(), Over(attempt: 2, updated: "2026-12-01T03:00:00Z") };
        foreach (var order in Orders(life.Length))
        {
            var store = await MakeAsync();
            foreach (var index in order)
                await store.TakeAsync(Of(life[index]), CancellationToken.None);
            var run = Assert.Single(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
            Assert.Equal((2, "completed", new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc)), (run.Attempt, run.Status, run.UpdatedAt));
        }
    }

    [Fact]
    public async Task Each_different_delivery_is_counted_once_whether_it_moved_the_run_or_not()
    {
        var store = await MakeAsync();
        foreach (var body in new[] { Over(), Started(), Over(), Started(), GitHubEvents.Run(id: 7, status: "queued", updated: "2026-12-01T02:17:41Z") })
            await store.TakeAsync(Of(body), CancellationToken.None);
        Assert.Equal(3, await SeenAsync(store, "oplf-svg/cloud-labs", 7));
        Assert.Equal("completed", Assert.Single(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task The_news_of_many_runs_at_once_is_all_kept()
    {
        var store = await MakeAsync();
        var news = Enumerable.Range(1, 10).SelectMany(id => new[] { GitHubEvents.Run(id: id, status: "queued", updated: "2026-12-01T02:17:41Z"), Started(id), Over(id) }).ToList();
        Assert.All(await Task.WhenAll(news.Select(body => store.TakeAsync(Of(body), CancellationToken.None))), taken => Assert.Equal(Taken.New, taken));
        foreach (var id in Enumerable.Range(1, 10))
            Assert.Equal(3, await SeenAsync(store, "oplf-svg/cloud-labs", id));
        Assert.All(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None), run => Assert.Equal("completed", run.Status));
    }

    [Fact]
    public async Task At_the_same_moment_the_end_comes_after_the_start()
    {
        var store = await MakeAsync();
        await store.TakeAsync(Of(GitHubEvents.Run(id: 7, status: "completed", conclusion: "failure", updated: "2026-12-01T02:18:00Z")), CancellationToken.None);
        await store.TakeAsync(Of(Started()), CancellationToken.None);
        Assert.Equal("completed", Assert.Single(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Runs_of_a_fork_and_of_another_repository_are_kept_and_never_shown()
    {
        var store = await MakeAsync();
        Assert.Equal(Taken.New, await store.TakeAsync(Of(GitHubEvents.Run(id: 8, fork: "someone/cloud-labs")), CancellationToken.None));
        Assert.Equal(Taken.New, await store.TakeAsync(Of(GitHubEvents.Run(id: 9, repository: "oplf-svg/other")), CancellationToken.None));
        Assert.Empty(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
        Assert.Single(await store.NewestAsync("oplf-svg/other", CancellationToken.None));
    }

    [Fact]
    public async Task The_50_newest_newest_first()
    {
        var store = await MakeAsync();
        for (var id = 1; id <= 60; id++)
        {
            var body = GitHubEvents.Run(id: id);
            body["workflow_run"]!["created_at"] = $"2026-12-01T{id / 60:D2}:{id % 60:D2}:00Z";
            await store.TakeAsync(Of(body), CancellationToken.None);
        }

        Assert.Equal(Enumerable.Range(11, 50).Reverse().Select(id => (long)id), (await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None)).Select(run => run.Run));
    }

    [Fact]
    public async Task A_ping_or_a_body_set_aside_is_kept_once_and_makes_no_run()
    {
        var store = await MakeAsync();
        var ping = new Arrival(new string('a', 64), Now, null, null);
        var aside = new Arrival(new string('b', 64), Now, null, "not a run of a workflow");
        Assert.Equal(Taken.New, await store.TakeAsync(ping, CancellationToken.None));
        Assert.Equal(Taken.Already, await store.TakeAsync(ping, CancellationToken.None));
        Assert.Equal(Taken.New, await store.TakeAsync(aside, CancellationToken.None));
        Assert.Empty(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
    }

    static IEnumerable<int[]> Orders(int count) =>
        count == 1 ? [[0]] : Orders(count - 1).SelectMany(order => Enumerable.Range(0, count).Select(place => order.Take(place).Append(count - 1).Concat(order.Skip(place)).ToArray()));
}

public sealed class MemoryStoreTests : StoreContract
{
    protected override Task<IStore> MakeAsync() => Task.FromResult<IStore>(new MemoryStore());

    protected override Task<int> SeenAsync(IStore store, string repository, long id) => Task.FromResult(((MemoryStore)store).Seen(repository, id));
}

/// <summary>The same rules against DynamoDB Local, with a table made as the stack on AWS makes it. Each test has a table of its own.</summary>
public sealed class DynamoStoreTests : StoreContract, IDisposable
{
    readonly Amazon.DynamoDBv2.AmazonDynamoDBClient _client = new(
        new Amazon.Runtime.BasicAWSCredentials("local", "local"),
        new Amazon.DynamoDBv2.AmazonDynamoDBConfig
        {
            ServiceURL = Environment.GetEnvironmentVariable("PLATFORM_TEST_DYNAMODB") is { Length: > 0 } address
                ? address
                : throw new InvalidOperationException("PLATFORM_TEST_DYNAMODB is not set. Start the tests with .github/scripts/quick.sh."),
            AuthenticationRegion = "eu-west-2",
        });

    public void Dispose() => _client.Dispose();

    protected override async Task<IStore> MakeAsync()
    {
        var table = $"live-{Guid.NewGuid():N}";
        var made = new Amazon.DynamoDBv2.Model.CreateTableRequest
        {
            TableName = table,
            AttributeDefinitions = [new("pk", "S"), new("shown_pk", "S"), new("shown_sk", "S")],
            KeySchema = [new("pk", "HASH")],
            ProvisionedThroughput = new(10, 10),
            GlobalSecondaryIndexes =
            [
                new()
                {
                    IndexName = Dynamo.Newest,
                    KeySchema = [new("shown_pk", "HASH"), new("shown_sk", "RANGE")],
                    Projection = new() { ProjectionType = "ALL" },
                    ProvisionedThroughput = new(5, 5),
                },
            ],
        };
        // DynamoDB Local may still be starting.
        for (var time = 0; ; time++)
        {
            try
            {
                await _client.CreateTableAsync(made);
                break;
            }
            catch (Exception problem) when (problem is HttpRequestException or Amazon.Runtime.AmazonServiceException && time < 120)
            {
                await Task.Delay(500);
            }
        }

        return new Dynamo(_client, table);
    }

    protected override async Task<int> SeenAsync(IStore store, string repository, long id)
    {
        var item = await _client.GetItemAsync(((Dynamo)store).Table, new() { ["pk"] = new() { S = $"r#{repository}#{id}" } });
        return int.Parse(item.Item["seen"].N, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>The receiver on AWS, with the store in memory. Without AWS.</summary>
public sealed class LambdaTests : IDisposable
{
    const string Feed = "github-cloud-labs";
    const string Site = "https://d1uid3ba1puocj.cloudfront.net";
    static readonly byte[] Secret = Encoding.ASCII.GetBytes("aws-secret-for-the-tests-0123456789-abcdef");

    readonly Clock _clock = new();
    readonly MemoryStore _store = new();
    readonly StringWriter _log = new();
    readonly Receiver _receiver;

    public LambdaTests() => _receiver = new Receiver(Settings.Read(Setting).Place, Secret, _store, _clock, _log);

    public void Dispose() => _log.Dispose();

    static string? Setting(string name) => name switch
    {
        "PLATFORM_LIVE_TABLE" => "live",
        "PLATFORM_GITHUB_FEED" => Feed,
        "PLATFORM_GITHUB_SECRET_PARAMETER" => "/live-receiver/github-secret",
        "PLATFORM_LIVE_REPOSITORY" => "oplf-svg/cloud-labs",
        "PLATFORM_LIVE_ORIGINS" => Site,
        "AWS_REGION" => "eu-west-2",
        _ => null,
    };

    static Request Delivery(byte[] body, byte[]? secret = null, string feed = Feed, string? id = null, string method = "POST") =>
        new(method, $"/hooks/{feed}", new Dictionary<string, string>
        {
            ["x-github-delivery"] = id ?? GitHubEvents.NewId(),
            ["x-github-event"] = "workflow_run",
            ["x-hub-signature-256"] = GitHubEvents.Sign(secret ?? Secret, body),
            ["content-type"] = "application/json",
        }, body);

    static byte[] Bytes(JsonNode body) => Encoding.UTF8.GetBytes(body.ToJsonString());

    async Task<(int Status, string Text)> SendAsync(Request request)
    {
        var answer = await _receiver.AnswerAsync(request, CancellationToken.None);
        return (answer.Status, Encoding.UTF8.GetString(answer.Body));
    }

    static Request Live(string? origin = Site) =>
        new("GET", "/live.json", origin is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["origin"] = origin }, []);

    [Fact]
    public async Task A_delivery_is_kept_once_under_its_body_and_an_id_decides_nothing()
    {
        var body = Bytes(GitHubEvents.Run());
        Assert.Equal((202, """{"result":"stored"}"""), await SendAsync(Delivery(body)));
        Assert.Equal((200, """{"result":"already here"}"""), await SendAsync(Delivery(body)));
        Assert.Equal((200, """{"result":"already here"}"""), await SendAsync(Delivery(body, id: GitHubEvents.NewId())));
    }

    [Theory]
    [InlineData("forged")]
    [InlineData("changed")]
    [InlineData("other feed")]
    public async Task A_forged_delivery_is_refused_like_a_feed_that_does_not_exist(string how)
    {
        var body = Bytes(GitHubEvents.Run());
        var request = how switch
        {
            "forged" => Delivery(body, Encoding.ASCII.GetBytes("another-secret-0123456789-abcdefghijkl")),
            "changed" => Delivery(body) with { Body = [.. body, (byte)' '] },
            _ => Delivery(body, feed: "github-other"),
        };
        Assert.Equal((401, """{"result":"refused"}"""), await SendAsync(request));
        Assert.Empty(await _store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
    }

    [Fact]
    public async Task Headers_in_another_form_are_malformed_and_a_body_too_large_is_refused()
    {
        var body = Bytes(GitHubEvents.Run());
        var upper = Delivery(body, id: GitHubEvents.NewId().ToUpperInvariant());
        var twice = Delivery(body);
        var headers = new Dictionary<string, string>(twice.Headers) { ["x-github-delivery"] = $"{GitHubEvents.NewId()},{GitHubEvents.NewId()}" };
        Assert.Equal((400, """{"result":"malformed"}"""), await SendAsync(upper));
        Assert.Equal((400, """{"result":"malformed"}"""), await SendAsync(twice with { Headers = headers }));
        var large = new byte[Limits.BodyBytes + 1];
        var answer = await _receiver.AnswerAsync(Delivery(large), CancellationToken.None);
        Assert.Equal(413, answer.Status);
        Assert.Equal("close", answer.Headers["connection"]);
    }

    [Theory]
    [InlineData("GET", "/hooks/github-cloud-labs", 405)]
    [InlineData("POST", "/live.json", 405)]
    [InlineData("POST", "/hooks/north-web", 404)]
    [InlineData("POST", "/hooks/github-cloud-labs/more", 404)]
    [InlineData("POST", "/", 404)]
    [InlineData("GET", "/health", 404)]
    public async Task Only_two_ways_lead_in(string method, string path, int status) =>
        Assert.Equal(status, (await _receiver.AnswerAsync(new Request(method, path, new Dictionary<string, string>(), []), CancellationToken.None)).Status);

    [Fact]
    public async Task A_signed_body_that_is_no_run_is_kept_set_aside_and_makes_no_run()
    {
        var body = Encoding.UTF8.GetBytes("""{"type":"order.placed","order":"N-1"}""");
        Assert.Equal(202, (await SendAsync(Delivery(body))).Status);
        Assert.Contains("set aside", _log.ToString(), StringComparison.Ordinal);
        Assert.Empty(await _store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
    }

    [Fact]
    public async Task Without_its_store_a_delivery_is_not_stored_and_GitHub_may_try_again()
    {
        _store.Broken = true;
        var answer = await _receiver.AnswerAsync(Delivery(Bytes(GitHubEvents.Run())), CancellationToken.None);
        Assert.Equal((503, "2"), (answer.Status, answer.Headers["retry-after"]));
    }

    [Fact]
    public async Task The_page_gets_the_newest_runs_with_fixed_fields_and_only_its_own_origin_may_read_them()
    {
        await SendAsync(Delivery(Bytes(GitHubEvents.Run(status: "completed", conclusion: "success"))));
        var answer = await _receiver.AnswerAsync(Live(), CancellationToken.None);
        Assert.Equal(200, answer.Status);
        Assert.Equal(Site, answer.Headers["access-control-allow-origin"]);
        Assert.Equal(("Origin", "public, max-age=5", "nosniff"), (answer.Headers["vary"], answer.Headers["cache-control"], answer.Headers["x-content-type-options"]));
        var json = JsonNode.Parse(answer.Body)!;
        Assert.Equal("oplf-svg/cloud-labs", (string)json["repository"]!);
        var run = json["runs"]![0]!.AsObject();
        Assert.Equal(["run", "attempt", "workflow", "event", "status", "conclusion", "created_at", "started_at", "updated_at"], run.Select(field => field.Key));
        Assert.Equal("2026-12-01T02:17:41Z", (string)run["created_at"]!);

        // The other cloud's site, or any other page, gets the same answer without the permission.
        foreach (var other in new[] { "https://site.azurestaticapps.net", "https://d1uid3ba1puocj.cloudfront.net.example", "http://d1uid3ba1puocj.cloudfront.net", null })
        {
            var elsewhere = await _receiver.AnswerAsync(Live(other), CancellationToken.None);
            Assert.False(elsewhere.Headers.ContainsKey("access-control-allow-origin"), other);
            Assert.Equal(answer.Body, elsewhere.Body);
        }
    }

    [Fact]
    public async Task The_front_door_and_this_copy_s_own_name_may_read_live_json_too_and_only_exactly()
    {
        var settings = Settings.Read(name => name == "PLATFORM_LIVE_ORIGINS" ? $"{Site},https://oplf.dev,https://aws.oplf.dev" : Setting(name));
        Assert.Equal(new HashSet<string> { Site, "https://oplf.dev", "https://aws.oplf.dev" }, settings.Origins);
        var receiver = new Receiver(settings.Place, Secret, _store, _clock, _log);
        foreach (var allowed in new[] { Site, "https://oplf.dev", "https://aws.oplf.dev" })
            Assert.Equal(allowed, (await receiver.AnswerAsync(Live(allowed), CancellationToken.None)).Headers["access-control-allow-origin"]);
        foreach (var other in new[] { "http://oplf.dev", "https://www.oplf.dev", "https://azure.oplf.dev", "https://gcp.oplf.dev", "http://aws.oplf.dev", "https://oplf.dev:443", "https://oplf.dev.evil.example", "null" })
            Assert.False((await receiver.AnswerAsync(Live(other), CancellationToken.None)).Headers.ContainsKey("access-control-allow-origin"), other);
    }

    [Fact]
    public async Task The_store_is_asked_at_most_once_in_five_seconds_and_a_failure_is_kept_three()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _receiver.AnswerAsync(Live(), CancellationToken.None)));
        Assert.Equal(1, _store.Reads);
        _clock.Pass(TimeSpan.FromSeconds(4.9));
        await _receiver.AnswerAsync(Live(), CancellationToken.None);
        Assert.Equal(1, _store.Reads);
        _clock.Pass(TimeSpan.FromSeconds(0.2));
        _store.Broken = true;
        var failed = await _receiver.AnswerAsync(Live(), CancellationToken.None);
        Assert.Equal((503, "10", "no-store", 0), (failed.Status, failed.Headers["retry-after"], failed.Headers["cache-control"], failed.Body.Length));
        Assert.Equal(2, _store.Reads);
        _store.Broken = false;
        _clock.Pass(TimeSpan.FromSeconds(2.9));
        Assert.Equal(503, (await _receiver.AnswerAsync(Live(), CancellationToken.None)).Status);
        _clock.Pass(TimeSpan.FromSeconds(0.2));
        Assert.Equal(200, (await _receiver.AnswerAsync(Live(), CancellationToken.None)).Status);
        Assert.Equal(1, _log.ToString().Split('\n').Count(line => line.Contains("could not be read", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_reading_that_ran_out_of_time_is_said_as_503_and_tried_again()
    {
        _store.Throws = new TaskCanceledException("the time ran out");
        var failed = await _receiver.AnswerAsync(Live(), CancellationToken.None);
        Assert.Equal((503, "no-store"), (failed.Status, failed.Headers["cache-control"]));
        _store.Throws = null;
        _clock.Pass(TimeSpan.FromSeconds(3));
        Assert.Equal(200, (await _receiver.AnswerAsync(Live(), CancellationToken.None)).Status);
    }

    [Fact]
    public void Before_the_function_is_ready_the_page_gets_what_it_gets_when_nothing_could_be_read()
    {
        var answer = Receiver.NotRead();
        Assert.Equal((503, "10", "no-store", "Origin", 0), (answer.Status, answer.Headers["retry-after"], answer.Headers["cache-control"], answer.Headers["vary"], answer.Body.Length));
    }

    [Fact]
    public async Task Refusals_are_said_once_a_minute_and_nothing_of_the_body_or_the_secret_is_said()
    {
        var body = Bytes(GitHubEvents.Run(name: "a-name-to-look-for"));
        for (var time = 0; time < 30; time++)
            await SendAsync(Delivery(body, Encoding.ASCII.GetBytes("another-secret-0123456789-abcdefghijkl")));
        Assert.Single(_log.ToString().Split('\n'), line => line.Contains("wrong signature", StringComparison.Ordinal));
        _clock.Pass(TimeSpan.FromMinutes(1));
        await SendAsync(Delivery(body, Encoding.ASCII.GetBytes("another-secret-0123456789-abcdefghijkl")));
        Assert.Contains("refused 30 since the last line like this, wrong signature", _log.ToString(), StringComparison.Ordinal);
        await SendAsync(Delivery(body));
        Assert.DoesNotContain("a-name-to-look-for", _log.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Encoding.ASCII.GetString(Secret), _log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Made_up_feeds_are_said_as_one_and_not_by_their_names()
    {
        var body = Bytes(GitHubEvents.Run());
        for (var number = 0; number < 100; number++)
            await SendAsync(Delivery(body, feed: $"github-made-up-{number}"));
        Assert.Single(_log.ToString().Split('\n'), line => line.Contains("refused", StringComparison.Ordinal));
        Assert.Contains("a feed that does not exist: refused 1", _log.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("made-up", _log.ToString(), StringComparison.Ordinal);
    }

    // No timer: a copy on Lambda is frozen between requests. Whatever comes next says what is left.

    [Fact]
    public async Task The_last_ones_are_said_with_the_next_request_after_a_minute_and_only_once()
    {
        var forged = Delivery(Bytes(GitHubEvents.Run()), Encoding.ASCII.GetBytes("another-secret-0123456789-abcdefghijkl"));
        for (var time = 0; time < 10; time++)
            await SendAsync(forged);
        _clock.Pass(TimeSpan.FromSeconds(59));
        await SendAsync(Live());
        Assert.Single(Refusals());
        _clock.Pass(TimeSpan.FromSeconds(1));
        await SendAsync(Live());
        await SendAsync(Live());
        Assert.Equal(2, Refusals().Length);
        Assert.Contains($"{Feed}: refused 9 since the last line like this, wrong signature", Refusals()[1], StringComparison.Ordinal);
        // The line with what was left counts as this minute's.
        await SendAsync(forged);
        Assert.Equal(2, Refusals().Length);
        _clock.Pass(TimeSpan.FromMinutes(5));
        await SendAsync(Live());
        await SendAsync(Live());
        Assert.Equal(3, Refusals().Length);
        Assert.Contains("refused 1 since", Refusals()[2], StringComparison.Ordinal);
    }

    string[] Refusals() => [.. _log.ToString().Split('\n').Where(line => line.Contains("refused", StringComparison.Ordinal))];

    // When DynamoDB cancels one of two writes of the same run.

    [Fact]
    public async Task A_write_that_DynamoDB_cancelled_for_another_is_tried_again()
    {
        using var client = new Conflicting(conflicts: 2);
        var store = new Dynamo(client, "live");
        Assert.Equal(Taken.New, await store.TakeAsync(StoreContract.Arrival(GitHubEvents.Run()), CancellationToken.None));
        Assert.Equal(3, client.Tries);
        using var always = new Conflicting(conflicts: 100);
        await Assert.ThrowsAsync<Amazon.DynamoDBv2.Model.TransactionCanceledException>(() => new Dynamo(always, "live").TakeAsync(StoreContract.Arrival(GitHubEvents.Run()), CancellationToken.None));
        Assert.Equal(5, always.Tries);
    }

    sealed class Conflicting(int conflicts) : Amazon.DynamoDBv2.AmazonDynamoDBClient(new Amazon.Runtime.BasicAWSCredentials("x", "y"), new Amazon.DynamoDBv2.AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:1" })
    {
        public int Tries { get; private set; }

        public override Task<Amazon.DynamoDBv2.Model.TransactWriteItemsResponse> TransactWriteItemsAsync(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken cancellationToken = default)
        {
            if (++Tries <= conflicts)
                throw new Amazon.DynamoDBv2.Model.TransactionCanceledException("cancelled") { CancellationReasons = [new() { Code = "None" }, new() { Code = "TransactionConflict" }] };
            return Task.FromResult(new Amazon.DynamoDBv2.Model.TransactWriteItemsResponse());
        }
    }

    // What the stack gives Lambda: the handler as docs/container.md names it. Lambda finds it by these names alone, and only
    // when the function is first called on AWS; so it is looked up here the same way, and called once.

    [Fact]
    public async Task The_handler_that_the_docs_name_is_one_that_Lambda_can_call()
    {
        var docs = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(docs.FullName, "docs", "container.md")))
            docs = docs.Parent ?? throw new FileNotFoundException("docs/container.md");
        var named = System.Text.RegularExpressions.Regex.Match(await File.ReadAllTextAsync(Path.Combine(docs.FullName, "docs", "container.md")), "`([A-Za-z.]+)::([A-Za-z.]+)::([A-Za-z]+)`");
        Assert.True(named.Success, "docs/container.md names no handler");
        var (assemblyName, typeName, methodName) = (named.Groups[1].Value, named.Groups[2].Value, named.Groups[3].Value);

        var assembly = typeof(Entry).Assembly;
        Assert.Equal(assemblyName, assembly.GetName().Name);
        var type = assembly.GetType(typeName);
        Assert.NotNull(type);
        Assert.True(type.IsPublic && !type.IsAbstract, $"{typeName} is not a public class that can be made");
        Assert.NotNull(type.GetConstructor(Type.EmptyTypes));
        // One method of that name, or Lambda cannot tell which: an instance's, taking the event and giving the answer as streams.
        var methods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static).Where(method => method.Name == methodName).ToList();
        var handler = Assert.Single(methods);
        Assert.False(handler.IsStatic);
        Assert.Equal([typeof(Stream)], handler.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(typeof(Task<Stream>), handler.ReturnType);

        // Called as Lambda calls it, with an event that is no event: no setting and no store is needed to answer that.
        var answer = await (Task<Stream>)handler.Invoke(Activator.CreateInstance(type), [new MemoryStream("not an event"u8.ToArray())])!;
        using var read = new StreamReader(answer);
        var written = JsonNode.Parse(await read.ReadToEndAsync())!;
        Assert.Equal((400, true), (written["statusCode"]!.GetValue<int>(), written["isBase64Encoded"]!.GetValue<bool>()));
    }

    // The shapes of a function URL.

    [Fact]
    public void A_request_is_read_as_a_function_URL_sends_it()
    {
        var plain = FunctionUrl.Read(Encoding.UTF8.GetBytes("""{"version":"2.0","rawPath":"/hooks/github-cloud-labs","headers":{"X-Hub-Signature-256":"sha256=x","content-type":"application/json"},"requestContext":{"http":{"method":"POST"}},"body":"{\"a\":1}","isBase64Encoded":false}"""));
        Assert.Equal(("POST", "/hooks/github-cloud-labs", "sha256=x", """{"a":1}"""), (plain.Method, plain.Path, plain.Header("x-hub-signature-256"), Encoding.UTF8.GetString(plain.Body)));
        var encoded = FunctionUrl.Read(Encoding.UTF8.GetBytes("""{"rawPath":"/live.json","requestContext":{"http":{"method":"GET"}},"body":"AAEC","isBase64Encoded":true}"""));
        Assert.Equal(new byte[] { 0, 1, 2 }, encoded.Body);
        Assert.Empty(encoded.Headers);
    }

    [Fact]
    public void An_answer_is_written_as_a_function_URL_takes_it_and_no_byte_changes()
    {
        var answer = new Answer(202, new Dictionary<string, string> { ["vary"] = "Origin" }, [0xff, 0x00, (byte)'a']);
        var json = JsonNode.Parse(answer.Write())!;
        Assert.Equal((202, "Origin", true), ((int)json["statusCode"]!, (string)json["headers"]!["vary"]!, (bool)json["isBase64Encoded"]!));
        Assert.Equal(new byte[] { 0xff, 0x00, (byte)'a' }, Convert.FromBase64String((string)json["body"]!));
    }

    // The settings.

    [Theory]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://site.azurestaticapps.net", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://d1uid3ba1puocj.cloudfront.net/", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://d1uid3ba1puocj.cloudfront.net", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://d1uid3ba1puocj.cloudfront.net:444", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://d1uid3ba1puocj.cloudfront.net,https://x.azurefd.net", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev/", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev:444", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://www.oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://*.oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev.evil.example", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://OPLF.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://azure.oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://gcp.oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://aws.oplf.dev", "cloudfront.net")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://aws.oplf.dev/", "cloudfront.net")]
    [InlineData("PLATFORM_GITHUB_FEED", "north-web", "github-")]
    [InlineData("PLATFORM_GITHUB_FEED", "github-Cloud", "github-")]
    [InlineData("PLATFORM_LIVE_REPOSITORY", "cloud-labs", "owner/name")]
    [InlineData("PLATFORM_GITHUB_SECRET_PARAMETER", "github-secret", "begins with /")]
    [InlineData("PLATFORM_LIVE_TABLE", "a b", "table")]
    [InlineData("AWS_REGION", "uksouth", "AWS region")]
    [InlineData("AWS_REGION", null, "AWS_REGION is not set")]
    public void Settings_in_another_form_stop_the_start(string name, string? value, string said)
    {
        string? Changed(string asked) => asked == name ? value : Setting(asked);
        Assert.Contains(said, Assert.Throws<InvalidOperationException>(() => Settings.Read(Changed)).Message, StringComparison.Ordinal);
    }

    // The order of a run's news, the same as the tuple in db/run.sql.

    [Fact]
    public void The_rank_orders_as_the_database_does()
    {
        var runs = (from attempt in new[] { 1, 2, 10, 999 }
                    from updated in new[] { "2026-12-01T02:18:00Z", "2026-12-01T02:18:01Z", "2026-12-01T12:00:00Z" }
                    from state in new[] { ("queued", (string?)null), ("in_progress", null), ("completed", "success") }
                    select Run.Read(Bytes(GitHubEvents.Run(attempt: attempt, status: state.Item1, conclusion: state.Item2, updated: updated)), DateTimeOffset.Parse("2026-12-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture))!).ToList();
        static (int, DateTimeOffset, bool, bool) Tuple(Run run) => (run.Attempt, run.UpdatedAt, run.Status == "completed", run.Status == "in_progress");
        foreach (var one in runs)
        {
            foreach (var other in runs)
                Assert.Equal(Math.Sign(Tuple(one).CompareTo(Tuple(other))), Math.Sign(string.CompareOrdinal(Rank.Of(one), Rank.Of(other))));
        }
    }

    // The owner's rule: nothing of the receiver on AWS names or reaches Azure, PostgreSQL or anything else outside AWS.

    [Fact]
    public void The_receiver_on_AWS_has_nothing_of_another_cloud()
    {
        var assembly = typeof(Entry).Assembly;
        // Ours, .NET's, and AWS's libraries for DynamoDB and SSM: nothing else.
        string[] allowed = ["Platform.Core", "Platform.Receiving", "AWSSDK.Core", "AWSSDK.DynamoDBv2", "AWSSDK.SimpleSystemsManagement"];
        Assert.All(assembly.GetReferencedAssemblies(), name => Assert.True(allowed.Contains(name.Name) || name.Name!.StartsWith("System.", StringComparison.Ordinal), name.Name));
        // Ours, that go to Lambda: the receiver, what it shares with Google's, and what it shares with Azure's.
        foreach (var file in new[] { assembly.Location, typeof(Receiver).Assembly.Location, typeof(Delivery).Assembly.Location })
        {
            var text = File.ReadAllBytes(file);
            foreach (var word in new[] { "azure", "windows.net", "ossrdbms", "npgsql", "postgres", "IDENTITY_ENDPOINT", "googleapis", "firestore", "firebase", "web.app" })
            {
                Assert.Equal(-1, text.AsSpan().IndexOf(Encoding.Unicode.GetBytes(word)));
                Assert.Equal(-1, text.AsSpan().IndexOf(Encoding.UTF8.GetBytes(word)));
            }
        }
    }

    sealed class Clock : TimeProvider
    {
        long _passed;

        public void Pass(TimeSpan time) => Interlocked.Add(ref _passed, time.Ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _passed);

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).AddTicks(Interlocked.Read(ref _passed));
    }
}
