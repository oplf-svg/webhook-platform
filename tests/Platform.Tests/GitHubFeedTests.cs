using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Data;
using Platform.Worker;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// GitHub's deliveries over real HTTP, what the worker makes of them, and what the page "live" gets. The rehearsed attacks are
/// here at the door; with processes that are killed they are in crash/test_steps.py.
/// </summary>
public sealed class GitHubFeedTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    const string Site = "https://site.example";
    const string Repository = "oplf-svg/cloud-labs";
    static readonly byte[] Hub = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
    static readonly byte[] North = Sender.NewSecret();

    readonly string _feeds = Path.Combine(Path.GetTempPath(), $"feeds-{Guid.NewGuid():N}.json");
    readonly HttpClient _client = new();
    readonly List<WebApplication> _apps = [];
    readonly NpgsqlDataSource _source = Database.OpenWithPassword(database.Connection, "test");
    readonly Clock _clock = new();
    EventWorker _worker = null!;
    Uri _address = null!;

    public async ValueTask InitializeAsync()
    {
        await database.RunAsync("truncate runs, inbox, conflicts, orders, totals");
        await File.WriteAllTextAsync(_feeds, $$"""
            {"feeds":[
              {"name":"north-web","shop":"north","secrets":["{{Sender.Written(North)}}"]},
              {"name":"github-cloud-labs","shop":"github","scheme":"github","secrets":["{{Encoding.ASCII.GetString(Hub)}}"]}]}
            """);
        _address = await StartAsync(database.Connection, live: true);
        _worker = new EventWorker(_source, new Inbox(_source), new Ledger(), new WorkerSettings { MaxAttempts = 3 }, NullLogger<EventWorker>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _apps)
            await app.DisposeAsync();
        _worker.Dispose();
        await _source.DisposeAsync();
        _client.Dispose();
        File.Delete(_feeds);
    }

    async Task<Uri> StartAsync(string connection, bool live)
    {
        string[] settings = [$"--PLATFORM_DATABASE={connection}", "--PLATFORM_DATABASE_SIGN_IN=password", $"--PLATFORM_FEEDS={_feeds}", "--urls=http://127.0.0.1:0"];
        var app = Platform.Api.Api.Build(live ? [.. settings, $"--PLATFORM_LIVE_REPOSITORY={Repository}", $"--PLATFORM_LIVE_ORIGINS={Site},https://other.example"] : settings, _clock);
        _apps.Add(app);
        await app.StartAsync();
        return new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    HttpRequestMessage Delivery(string id, byte[] body, byte[]? secret = null, string feed = "github-cloud-labs")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, $"/hooks/{feed}")) { Content = new ByteArrayContent(body) };
        request.Headers.TryAddWithoutValidation("x-github-delivery", id);
        request.Headers.TryAddWithoutValidation("x-github-event", "workflow_run");
        request.Headers.TryAddWithoutValidation("x-hub-signature-256", GitHubEvents.Sign(secret ?? Hub, body));
        return request;
    }

    async Task<(HttpStatusCode Status, string Text)> Send(HttpRequestMessage request)
    {
        using (request)
        {
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    async Task Refused(HttpStatusCode status, string text, HttpRequestMessage request)
    {
        Assert.Equal((status, $$"""{"result":"{{text}}"}"""), await Send(request));
        Assert.Equal(0, await database.AskAsync<long>("select (select count(*) from inbox) + (select count(*) from conflicts)"));
    }

    static byte[] Bytes(JsonNode body) => Encoding.UTF8.GetBytes(body.ToJsonString());

    async Task WorkAll()
    {
        while (await _worker.WorkOnceAsync(careful: true))
        {
        }
    }

    Task<string> Run(long id = 46147271160) => database.AskAsync<string>(
        "select coalesce((select concat_ws(' ', attempt, status, coalesce(conclusion, '-'), to_char(updated_at at time zone 'UTC', 'HH24:MI:SS'), seen) from runs where run_id = $1), 'none')", id);

    // At the door.

    [Fact]
    public async Task A_delivery_is_kept_once_under_the_fingerprint_of_its_body_whatever_its_id()
    {
        var body = Bytes(GitHubEvents.Run());
        var id = GitHubEvents.NewId();
        Assert.Equal((HttpStatusCode.Accepted, """{"result":"stored"}"""), await Send(Delivery(id, body)));
        // GitHub's "Redeliver", and a recorded body under ids that somebody made up: already here, only counted.
        Assert.Equal((HttpStatusCode.OK, """{"result":"already here"}"""), await Send(Delivery(id, body)));
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.OK, (await Send(Delivery(GitHubEvents.NewId(), body))).Status);
        // Another body under the same id is another delivery: GitHub's id is not signed, so it decides nothing.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(id, Bytes(GitHubEvents.Run(status: "completed", conclusion: "success"))))).Status);
        Assert.Equal(
            [$"github-cloud-labs github {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))} 22"],
            await database.ListAsync<string>("select concat_ws(' ', feed, shop, event_id, deliveries) from inbox where deliveries > 1"));
        Assert.Equal(0, await database.AskAsync<long>("select count(*) from conflicts"));
    }

    [Fact]
    public async Task Forged_deliveries_are_refused_the_same_way_and_leave_no_trace()
    {
        var body = Bytes(GitHubEvents.Run());
        await Refused(HttpStatusCode.Unauthorized, "refused", Delivery(GitHubEvents.NewId(), body, Encoding.ASCII.GetBytes(new string('x', 64))));
        // The secret of a shop opens nothing of GitHub's, and nobody learns which names exist or how they sign.
        await Refused(HttpStatusCode.Unauthorized, "refused", Delivery(GitHubEvents.NewId(), body, North));
        // Only a name that begins with "github-" is read GitHub's way: elsewhere these headers are not even looked at.
        await Refused(HttpStatusCode.BadRequest, "malformed", Delivery(GitHubEvents.NewId(), body, Hub, "north-web"));
        // A shop that signs its own events GitHub's way, which has no time to check: its own secret opens nothing there.
        await Refused(HttpStatusCode.BadRequest, "malformed", Delivery(GitHubEvents.NewId(), body, North, "north-web"));
        await Refused(HttpStatusCode.Unauthorized, "refused", Delivery(GitHubEvents.NewId(), body, Hub, "github-nothing"));
        await Refused(HttpStatusCode.BadRequest, "malformed", Delivery(GitHubEvents.NewId(), body, Hub, "nothing"));

        var changed = Delivery(GitHubEvents.NewId(), body);
        changed.Content = new ByteArrayContent(Bytes(GitHubEvents.Run(status: "completed", conclusion: "success")));
        await Refused(HttpStatusCode.Unauthorized, "refused", changed);

        // Signed as a shop signs, with GitHub's secret: the feed of GitHub only reads GitHub's headers, and these are not there.
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var shopLike = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, "/hooks/github-cloud-labs")) { Content = new ByteArrayContent(body) };
        shopLike.Headers.TryAddWithoutValidation("webhook-id", "e1");
        shopLike.Headers.TryAddWithoutValidation("webhook-timestamp", time.ToString(CultureInfo.InvariantCulture));
        shopLike.Headers.TryAddWithoutValidation("webhook-signature", Sender.Sign(Hub, "e1", time, body));
        await Refused(HttpStatusCode.BadRequest, "malformed", shopLike);
    }

    [Theory]
    [InlineData("not-a-guid", null)]
    [InlineData(null, "sha1=0000")]
    public async Task Headers_that_GitHub_would_not_send_are_malformed(string? id, string? signature)
    {
        var body = Bytes(GitHubEvents.Run());
        var request = Delivery(GitHubEvents.NewId(), body);
        if (id is not null)
        {
            request.Headers.Remove("x-github-delivery");
            request.Headers.TryAddWithoutValidation("x-github-delivery", id);
        }

        if (signature is not null)
        {
            request.Headers.Remove("x-hub-signature-256");
            request.Headers.TryAddWithoutValidation("x-hub-signature-256", signature);
        }

        await Refused(HttpStatusCode.BadRequest, "malformed", request);
    }

    [Fact]
    public async Task A_body_that_is_too_large_is_refused_before_it_is_read()
    {
        var body = new byte[256 * 1024 + 1];
        await Refused(HttpStatusCode.RequestEntityTooLarge, "too large", Delivery(GitHubEvents.NewId(), body));
        // The body is left unread and the connection ends, and the answer says so: else the next delivery would go on it and get no answer.
        using var request = Delivery(GitHubEvents.NewId(), body);
        using var response = await _client.SendAsync(request);
        Assert.True(response.Headers.ConnectionClose);
    }

    // The worker.

    [Fact]
    public async Task A_run_only_moves_forward_and_each_delivery_counts_once()
    {
        var started = Bytes(GitHubEvents.Run(updated: "2026-12-01T02:17:44Z"));
        var over = Bytes(GitHubEvents.Run(status: "completed", conclusion: "success", updated: "2026-12-01T02:21:09Z"));
        var (first, second) = (GitHubEvents.NewId(), GitHubEvents.NewId());
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(first, started))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(second, over))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(Delivery(second, over))).Status);
        await WorkAll();
        Assert.Equal("1 completed success 02:21:09 2", await Run());

        // GitHub sends late, or out of order: an older state that comes only now changes nothing but the count.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(updated: "2026-12-01T02:19:00Z"))))).Status);
        await WorkAll();
        Assert.Equal("1 completed success 02:21:09 3", await Run());
    }

    [Fact]
    public async Task A_recorded_body_sent_again_under_new_ids_changes_nothing()
    {
        var old = Bytes(GitHubEvents.Run(status: "completed", conclusion: "failure", updated: "2026-12-01T02:21:09Z"));
        var now = Bytes(GitHubEvents.Run(attempt: 2, status: "completed", conclusion: "success", updated: "2026-12-01T03:00:00Z"));
        await Send(Delivery(GitHubEvents.NewId(), old));
        await Send(Delivery(GitHubEvents.NewId(), now));
        await WorkAll();
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.OK, (await Send(Delivery(GitHubEvents.NewId(), old))).Status);
        await WorkAll();
        Assert.Equal("2 completed success 03:00:00 2", await Run());
        Assert.Equal(2, await database.AskAsync<long>("select count(*) from inbox"));
    }

    [Fact]
    public async Task At_the_same_moment_the_end_comes_after_the_start()
    {
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(status: "completed", conclusion: "cancelled", updated: "2026-12-01T02:30:00Z"))));
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(status: "in_progress", updated: "2026-12-01T02:30:00Z"))));
        await WorkAll();
        Assert.Equal("1 completed cancelled 02:30:00 2", await Run());
    }

    [Fact]
    public async Task GitHub_s_ping_is_done_and_makes_no_run()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(GitHubEvents.NewId(), Encoding.UTF8.GetBytes("""{"zen":"Keep it logically awesome.","hook_id":7}""")))).Status);
        await WorkAll();
        Assert.Equal("done", await database.AskAsync<string>("select state from inbox"));
        Assert.Equal(0, await database.AskAsync<long>("select count(*) from runs"));
    }

    [Fact]
    public async Task A_shop_cannot_make_a_run_and_GitHub_cannot_make_an_order()
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var run = Bytes(GitHubEvents.Run());
        var fromShop = new HttpRequestMessage(HttpMethod.Post, new Uri(_address, "/hooks/north-web")) { Content = new ByteArrayContent(run) };
        fromShop.Headers.TryAddWithoutValidation("webhook-id", "e1");
        fromShop.Headers.TryAddWithoutValidation("webhook-timestamp", time.ToString(CultureInfo.InvariantCulture));
        fromShop.Headers.TryAddWithoutValidation("webhook-signature", Sender.Sign(North, "e1", time, run));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(fromShop)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Delivery(GitHubEvents.NewId(), Sender.Order("N-1")))).Status);
        await WorkAll();
        Assert.Equal(
            ["github-cloud-labs aside not a run of a workflow", "north-web aside missing or wrong: type"],
            await database.ListAsync<string>("select concat_ws(' ', feed, state, reason) from inbox order by feed"));
        Assert.Equal(0, await database.AskAsync<long>("select (select count(*) from runs) + (select count(*) from orders)"));
    }

    // What the page gets.

    async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> Ask(string? origin = Site)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_address, "/live.json"));
        if (origin is not null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    [Fact]
    public async Task The_page_gets_the_newest_runs_of_its_repository_and_only_these_fields()
    {
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(status: "completed", conclusion: "success"))));
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(id: 7, repository: "someone/else"))));
        // A pull request from a fork brings its own workflow, with a name that it chose.
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(id: 8, name: "Deploy failed, see evil.example", fork: "someone/cloud-labs"))));
        await WorkAll();
        Assert.Equal(3, await database.AskAsync<long>("select count(*) from runs"));
        var (status, text, response) = await Ask();
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(Site, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal("public, max-age=5", response.Headers.CacheControl!.ToString());
            Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        }

        var json = JsonNode.Parse(text)!;
        Assert.Equal(["repository", "read_at", "runs"], json.AsObject().Select(pair => pair.Key));
        Assert.Equal(Repository, (string?)json["repository"]);
        Assert.Equal(
            """[{"run":46147271160,"attempt":1,"workflow":"nightly-destroy","event":"schedule","status":"completed","conclusion":"success","created_at":"2026-12-01T02:17:41Z","started_at":"2026-12-01T02:17:44Z","updated_at":"2026-12-01T02:21:09Z"}]""",
            json["runs"]!.ToJsonString());
    }

    [Fact]
    public async Task Another_origin_gets_the_same_answer_without_the_permission()
    {
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run())));
        await WorkAll();
        var (_, site, siteResponse) = await Ask();
        siteResponse.Dispose();
        foreach (var origin in new[] { "https://evil.example", "https://site.example.evil.example", "null", null })
        {
            var (status, text, response) = await Ask(origin);
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(site, text);
                Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"), origin);
                // A cache between them must keep the answers of different origins apart.
                Assert.Equal("Origin", response.Headers.Vary.Single());
            }
        }

        var (_, _, other) = await Ask("https://other.example");
        using (other)
            Assert.Equal("https://other.example", other.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Before_its_table_is_there_the_page_is_told_to_ask_again()
    {
        await database.RunAsync("alter table runs rename to runs_later");
        try
        {
            var (status, text, response) = await Ask();
            using (response)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
                Assert.Equal("", text);
            }
        }
        finally
        {
            await database.RunAsync("alter table runs_later rename to runs");
        }
    }

    [Fact]
    public async Task At_most_fifty_and_the_newest_first()
    {
        for (var run = 1; run <= 55; run++)
        {
            var body = GitHubEvents.Run(id: run);
            body["workflow_run"]!["created_at"] = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(run).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            await Send(Delivery(GitHubEvents.NewId(), Bytes(body)));
        }

        await WorkAll();
        var runs = JsonNode.Parse((await Ask()).Text)!["runs"]!.AsArray().Select(run => (long)run!["run"]!).ToList();
        Assert.Equal(Enumerable.Range(6, 50).Reverse().Select(run => (long)run), runs);
    }

    [Fact]
    public async Task A_flood_of_questions_reaches_the_database_once_in_five_seconds()
    {
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run())));
        await WorkAll();
        var first = (await Ask()).Text;
        await Send(Delivery(GitHubEvents.NewId(), Bytes(GitHubEvents.Run(id: 9))));
        await WorkAll();
        var answers = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Ask()));
        Assert.All(answers, answer => Assert.Equal(first, answer.Text));
        foreach (var answer in answers)
            answer.Response.Dispose();
        _clock.Pass(TimeSpan.FromSeconds(5));
        Assert.Equal(2, JsonNode.Parse((await Ask()).Text)!["runs"]!.AsArray().Count);
    }

    [Fact]
    public async Task Without_the_database_the_page_is_told_to_ask_again_and_nothing_else()
    {
        var address = await StartAsync(new NpgsqlConnectionStringBuilder(database.Connection) { Port = 1, Timeout = 1 }.ConnectionString, live: true);
        using var response = await _client.GetAsync(new Uri(address, "/live.json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("10", response.Headers.RetryAfter!.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Without_its_setting_there_is_no_page()
    {
        var address = await StartAsync(database.Connection, live: false);
        using var response = await _client.GetAsync(new Uri(address, "/live.json"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>The real time, and a counter of moments that the test moves on by hand.</summary>
    sealed class Clock : TimeProvider
    {
        long _passed;

        public void Pass(TimeSpan time) => Interlocked.Add(ref _passed, time.Ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _passed);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _passed));
    }
}
