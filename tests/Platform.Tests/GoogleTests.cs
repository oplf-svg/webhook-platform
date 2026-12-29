using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Platform.Core;
using Platform.Google;
using Platform.Receiving;
using Xunit;

namespace Platform.Tests;

/// <summary>The rules of every store, against Firestore's REST interface as the fake in memory keeps it.</summary>
public sealed class FirestoreFakeStoreTests : StoreContract
{
    protected override Task<IStore> MakeAsync() => Task.FromResult<IStore>(new Firestore(new HttpClient(new FirestoreFake()), new Uri("http://127.0.0.1:1/v1/"), "test-project", new EmulatorTokens()));

    protected override async Task<int> SeenAsync(IStore store, string repository, long id) => await GoogleStores.SeenAsync((Firestore)store, repository, id);
}

/// <summary>
/// The same rules against Google's Firestore emulator, as CI starts it (quick.sh). Each test has a project of its own, so nothing
/// another test wrote is seen.
/// </summary>
public sealed class FirestoreStoreTests : StoreContract
{
    protected override async Task<IStore> MakeAsync() => await GoogleStores.EmulatorAsync();

    protected override async Task<int> SeenAsync(IStore store, string repository, long id) => await GoogleStores.SeenAsync((Firestore)store, repository, id);
}

/// <summary>Firestore's emulator takes "owner", which passes by every rule. Only in the tests: the program has no way to it.</summary>
sealed class EmulatorTokens : ITokens
{
    public Task<AuthenticationHeaderValue> HeaderAsync(CancellationToken cancel) => Task.FromResult(new AuthenticationHeaderValue("Bearer", "owner"));
}

static class GoogleStores
{
    public static string Emulator => Environment.GetEnvironmentVariable("PLATFORM_TEST_FIRESTORE") is { Length: > 0 } address
        ? address
        : throw new InvalidOperationException("PLATFORM_TEST_FIRESTORE is not set. Start the tests with .github/scripts/quick.sh.");

    /// <summary>A store on the emulator, in a project of its own, once the emulator answers.</summary>
    public static async Task<Firestore> EmulatorAsync(HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(10) };
        var store = new Firestore(http, new Uri($"http://{Emulator}/v1/"), $"test-{Guid.NewGuid():N}"[..30], new EmulatorTokens());
        // The emulator may still be starting.
        for (var time = 0; ; time++)
        {
            try
            {
                await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None);
                return store;
            }
            catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException && time < 240)
            {
                await Task.Delay(500);
            }
        }
    }

    public static async Task<int> SeenAsync(Firestore store, string repository, long id)
    {
        var run = new Run(repository, id, 1, "w", "push", "queued", null, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, false);
        var document = await store.ReadAsync($"{Firestore.Runs}/{Firestore.Key(run)}", CancellationToken.None);
        return int.Parse(document!["fields"]!["seen"]!["integerValue"]!.GetValue<string>(), CultureInfo.InvariantCulture);
    }
}

/// <summary>What Firestore may do besides answering: refuse because of another commit, or lose an answer after the commit was made.</summary>
public sealed class FirestoreTroubleTests
{
    static Firestore Store(FirestoreFake fake) => new(new HttpClient(fake), new Uri("http://127.0.0.1:1/v1/"), "test-project", new EmulatorTokens());

    static Arrival Over(long id = 7) => StoreContract.Arrival(GitHubEvents.Run(id: id, status: "completed", conclusion: "success", updated: "2026-12-01T02:21:09Z"));

    [Fact]
    public async Task A_commit_that_Firestore_refused_for_another_is_read_and_tried_again()
    {
        var fake = new FirestoreFake();
        var refusals = 3;
        fake.Before = (request, path) => path.EndsWith(":commit", StringComparison.Ordinal) && refusals-- > 0 ? FirestoreFake.Error(HttpStatusCode.Conflict, "ABORTED") : null;
        Assert.Equal(Taken.New, await Store(fake).TakeAsync(Over(), CancellationToken.None));
        Assert.Equal(1, fake.Commits);
    }

    [Fact]
    public async Task Refused_every_time_it_gives_up_and_says_so()
    {
        var fake = new FirestoreFake { Before = (request, path) => path.EndsWith(":commit", StringComparison.Ordinal) ? FirestoreFake.Error(HttpStatusCode.Conflict, "ABORTED") : null };
        var problem = await Assert.ThrowsAsync<FirestoreException>(() => Store(fake).TakeAsync(Over(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, problem.Code);
    }

    [Fact]
    public async Task A_run_changed_between_reading_and_writing_it_is_read_again_and_counted_once()
    {
        var fake = new FirestoreFake();
        var store = Store(fake);
        var sneaked = false;
        // Just before this delivery's commit, another one comes first, with a later moment of the same run.
        fake.Before = (request, path) =>
        {
            if (!sneaked && path.EndsWith(":commit", StringComparison.Ordinal))
            {
                sneaked = true;
                store.TakeAsync(StoreContract.Arrival(GitHubEvents.Run(id: 7, attempt: 2, status: "in_progress", updated: "2026-12-01T03:00:00Z")), CancellationToken.None).GetAwaiter().GetResult();
            }

            return null;
        };
        Assert.Equal(Taken.New, await store.TakeAsync(Over(), CancellationToken.None));
        Assert.Equal(2, await GoogleStores.SeenAsync(store, "oplf-svg/cloud-labs", 7));
        var run = Assert.Single(await store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
        Assert.Equal((2, "in_progress"), (run.Attempt, run.Status));
    }

    [Fact]
    public async Task A_commit_whose_answer_was_lost_is_already_here_when_GitHub_sends_it_again()
    {
        var fake = new FirestoreFake { LoseAnswers = 1 };
        var store = Store(fake);
        await Assert.ThrowsAsync<HttpRequestException>(() => store.TakeAsync(Over(), CancellationToken.None));
        Assert.Equal(Taken.Already, await store.TakeAsync(Over(), CancellationToken.None));
        Assert.Equal(1, await GoogleStores.SeenAsync(store, "oplf-svg/cloud-labs", 7));
    }

    [Fact]
    public async Task Another_answer_of_Firestore_is_trouble_and_says_only_Google_s_word()
    {
        var fake = new FirestoreFake
        {
            Before = (request, path) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":403,"status":"PERMISSION_DENIED","message":"secret project details"}}""") },
        };
        var problem = await Assert.ThrowsAsync<FirestoreException>(() => Store(fake).NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
        Assert.Equal("Firestore: PERMISSION_DENIED (403)", problem.Message);
        fake.Before = (request, path) => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>anything at all</html>") };
        Assert.Equal("Firestore: UNKNOWN (502)", (await Assert.ThrowsAsync<FirestoreException>(() => Store(fake).TakeAsync(Over(), CancellationToken.None))).Message);
    }

    [Fact]
    public async Task A_run_s_document_is_named_by_a_fingerprint_whatever_GitHub_called_the_repository()
    {
        var fake = new FirestoreFake();
        await Store(fake).TakeAsync(Over(), CancellationToken.None);
        var run = new Run("../../deliveries/x", 7, 1, "w", "push", "queued", null, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, false);
        Assert.Matches("^[0-9a-f]{64}$", Firestore.Key(run));
    }

}

/// <summary>The same trouble as above, against Google's emulator, as CI starts it (quick.sh).</summary>
public sealed class FirestoreEmulatorTroubleTests
{
    static Arrival Over(long id = 7) => StoreContract.Arrival(GitHubEvents.Run(id: id, status: "completed", conclusion: "success", updated: "2026-12-01T02:21:09Z"));

    [Fact]
    public async Task On_the_emulator_a_lost_answer_and_a_refusal_are_the_same_as_on_the_fake() =>
        await RefusedThenLostAsync(handler => GoogleStores.EmulatorAsync(handler), new HttpClientHandler());

    /// <summary>The same story on the fake, so that the story itself is known to be right where there is no emulator.</summary>
    [Fact]
    public async Task On_the_fake_a_lost_answer_and_a_refusal_are_the_same_story() =>
        await RefusedThenLostAsync(handler => Task.FromResult(new Firestore(new HttpClient(handler), new Uri("http://127.0.0.1:1/v1/"), "test-project", new EmulatorTokens())), new FirestoreFake());

    /// <summary>
    /// Two commits refused for another one, then made: the first body is new. Then the answer of the second body's commit is lost
    /// after it was made: the store cannot know, and says so (GitHub gets 503). When the same body comes again, it is already here,
    /// and was counted once.
    /// </summary>
    static async Task RefusedThenLostAsync(Func<HttpMessageHandler, Task<Firestore>> make, HttpMessageHandler inner)
    {
        var refusals = 2;
        var lose = false;
        var store = await make(new Trouble(inner, path => path.EndsWith(":commit", StringComparison.Ordinal) && refusals-- > 0 ? FirestoreFake.Error(HttpStatusCode.Conflict, "ABORTED") : null,
            () => lose && !(lose = false)));
        Assert.Equal(Taken.New, await store.TakeAsync(Over(), CancellationToken.None));
        Assert.True(refusals < 0, "the refusals were not all used");
        lose = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => store.TakeAsync(Over(8), CancellationToken.None));
        Assert.False(lose, "no answer was lost");
        Assert.Equal(Taken.Already, await store.TakeAsync(Over(8), CancellationToken.None));
        Assert.Equal(1, await GoogleStores.SeenAsync(store, "oplf-svg/cloud-labs", 8));
        Assert.Equal(1, await GoogleStores.SeenAsync(store, "oplf-svg/cloud-labs", 7));
    }

    /// <summary>Between the store and Firestore: answers instead of it, or loses the answer of a commit that it made.</summary>
    sealed class Trouble(HttpMessageHandler inner, Func<string, HttpResponseMessage?> instead, Func<bool> lose) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (instead(path) is { } answer)
                return answer;
            var made = await base.SendAsync(request, cancellationToken);
            if (path.EndsWith(":commit", StringComparison.Ordinal) && made.IsSuccessStatusCode && lose())
                throw new HttpRequestException("the answer was lost");
            return made;
        }
    }
}

/// <summary>The receiver on Cloud Run: the server as Cloud Run starts it, on a port of its own, with the store in memory. Without Google.</summary>
public sealed class GoogleTests : IAsyncLifetime
{
    const string Feed = "github-cloud-labs";
    const string Site = "https://showcase-site.web.app";
    static readonly byte[] Secret = Encoding.ASCII.GetBytes("google-secret-for-the-tests-0123456789-abc");

    readonly MemoryStore _store = new();
    readonly Clock _clock = new();
    readonly StringWriter _log = new();
    readonly HttpClient _client = new();
    WebApplication? _app;
    int _made;

    public static string? Setting(string name) => name switch
    {
        "PLATFORM_GOOGLE_PROJECT" => "showcase-live",
        "PLATFORM_GITHUB_FEED" => Feed,
        "PLATFORM_GITHUB_SECRET_NAME" => "github-secret",
        "PLATFORM_LIVE_REPOSITORY" => "oplf-svg/cloud-labs",
        "PLATFORM_LIVE_ORIGINS" => Site,
        _ => null,
    };

    /// <summary>Whether the secret can be read: until then, the receiver cannot be made.</summary>
    bool SecretReadable { get; set; } = true;

    public async ValueTask InitializeAsync()
    {
        // Between finding a free port and listening on it, another test may take it.
        for (var again = 0; ; again++)
        {
            try
            {
                await StartAsync(FreePort());
                return;
            }
            catch (IOException) when (again < 5)
            {
                await _app!.DisposeAsync();
            }
        }
    }

    async Task StartAsync(int port)
    {
        var settings = Settings.Read(name => name == "PORT" ? port.ToString(CultureInfo.InvariantCulture) : Setting(name));
        _app = Server.Build(settings, () =>
        {
            Interlocked.Increment(ref _made);
            return SecretReadable
                ? Task.FromResult(new Receiver(settings.Place, Secret, _store, TimeProvider.System, _log))
                : Task.FromException<Receiver>(new HttpRequestException("Secret Manager answered 403"));
        }, _clock);
        await _app.StartAsync();
        _client.BaseAddress = new Uri($"http://127.0.0.1:{port}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _client.Dispose();
        _log.Dispose();
    }

    static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    static HttpRequestMessage Delivery(byte[] body, byte[]? secret = null, string feed = Feed, string? path = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path ?? $"/hooks/{feed}") { Content = new ByteArrayContent(body) };
        request.Headers.Add("x-github-delivery", GitHubEvents.NewId());
        request.Headers.Add("x-github-event", "workflow_run");
        request.Headers.Add("x-hub-signature-256", GitHubEvents.Sign(secret ?? Secret, body));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    static byte[] Bytes(JsonNode body) => Encoding.UTF8.GetBytes(body.ToJsonString());

    async Task<(int Status, string Text, HttpResponseMessage Answer)> SendAsync(HttpRequestMessage request)
    {
        var answer = await _client.SendAsync(request);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(), answer);
    }

    [Fact]
    public async Task A_delivery_is_kept_once_and_a_forged_one_never_reaches_the_store()
    {
        var body = Bytes(GitHubEvents.Run(id: 7));
        Assert.Equal((202, """{"result":"stored"}"""), (await SendAsync(Delivery(body))) is var (status, text, _) ? (status, text) : default);
        Assert.Equal(200, (await SendAsync(Delivery(body))).Status);
        Assert.Equal(401, (await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 8)), secret: Encoding.ASCII.GetBytes("someone-else-s-secret-0123456789-abcdefgh")))).Status);
        Assert.Equal(401, (await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 9)), feed: "github-other-feed"))).Status);
        var run = Assert.Single(await _store.NewestAsync("oplf-svg/cloud-labs", CancellationToken.None));
        Assert.Equal(7, run.Run);
    }

    [Fact]
    public async Task A_copy_that_is_stopped_says_the_refusals_it_has_not_said_yet()
    {
        for (var time = 0; time < 3; time++)
            await SendAsync(Delivery(Bytes(GitHubEvents.Run()), secret: Encoding.ASCII.GetBytes("someone-else-s-secret-0123456789-abcdefgh")));
        Assert.DoesNotContain("refused 2", _log.ToString(), StringComparison.Ordinal);
        await _app!.StopAsync();
        Assert.Contains($"{Feed}: refused 2 since the last line like this, wrong signature", _log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_path_counts_as_it_was_sent_and_a_question_mark_changes_nothing()
    {
        var body = Bytes(GitHubEvents.Run(id: 7));
        Assert.Equal(202, (await SendAsync(Delivery(body, path: "/hooks/github-cloud-labs?x=1"))).Status);
        // Not taken apart: a feed of another name, which does not exist.
        Assert.Equal(401, (await SendAsync(Delivery(body, path: "/hooks/github-cloud-labs%2F"))).Status);
        Assert.Equal(404, (await SendAsync(Delivery(body, path: "/hooks/github-cloud-labs/"))).Status);
        Assert.Equal(404, (await SendAsync(Delivery(body, path: "/hooks"))).Status);
    }

    [Fact]
    public async Task A_header_sent_twice_is_malformed_and_a_body_too_large_is_refused_without_being_read_whole()
    {
        var body = Bytes(GitHubEvents.Run(id: 7));
        var twice = Delivery(body);
        twice.Headers.TryAddWithoutValidation("x-hub-signature-256", GitHubEvents.Sign(Secret, body));
        Assert.Equal(400, (await SendAsync(twice)).Status);

        var large = new byte[Limits.BodyBytes + 1];
        var (status, _, answer) = await SendAsync(Delivery(large));
        Assert.Equal(413, status);
        Assert.True(answer.Headers.ConnectionClose);
        Assert.Equal(202, (await SendAsync(Delivery(new byte[Limits.BodyBytes]))).Status);
    }

    [Fact]
    public async Task The_page_gets_the_newest_runs_for_ten_seconds_and_only_its_own_origin_may_read_them()
    {
        await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 7))));
        var own = new HttpRequestMessage(HttpMethod.Get, "/live.json");
        own.Headers.Add("origin", Site);
        var (status, text, answer) = await SendAsync(own);
        Assert.Equal(200, status);
        Assert.Equal(Site, Assert.Single(answer.Headers.GetValues("access-control-allow-origin")));
        Assert.Equal("public, max-age=10", answer.Headers.CacheControl!.ToString());
        Assert.Equal(7, JsonNode.Parse(text)!["runs"]![0]!["run"]!.GetValue<long>());

        foreach (var other in new[] { "https://d1uid3ba1puocj.cloudfront.net", "https://ashy-bush-02adbbb10.8.azurestaticapps.net", "https://showcase-site.web.app.evil.example" })
        {
            var foreign = new HttpRequestMessage(HttpMethod.Get, "/live.json");
            foreign.Headers.Add("origin", other);
            var (_, _, refused) = await SendAsync(foreign);
            Assert.False(refused.Headers.Contains("access-control-allow-origin"), other);
        }

        // One reading for everybody: the store was asked once for all of them.
        Assert.Equal(1, _store.Reads);
    }

    [Fact]
    public async Task Until_the_secret_can_be_read_GitHub_gets_not_stored_and_the_page_what_it_gets_when_nothing_could_be_read()
    {
        SecretReadable = false;
        var (status, text, answer) = await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 7))));
        Assert.Equal((503, """{"result":"not stored"}"""), (status, text));
        Assert.Equal("10", Assert.Single(answer.Headers.GetValues("retry-after")));
        var (page, _, read) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/live.json"));
        Assert.Equal(503, page);
        // The same answer as on AWS when nothing could be read: ask again in ten seconds, keep nothing, and vary by origin.
        Assert.Equal("no-store", read.Headers.CacheControl!.ToString());
        Assert.Equal("10", Assert.Single(read.Headers.GetValues("Retry-After")));
        Assert.Equal("Origin", Assert.Single(read.Headers.Vary));
        Assert.Empty(await read.Content.ReadAsByteArrayAsync());
        // Tried at most once in ten seconds, whatever comes; then again, and from then on it takes deliveries.
        Assert.Equal(1, _made);
        _clock.Pass(TimeSpan.FromSeconds(9));
        SecretReadable = true;
        Assert.Equal(503, (await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 7))))).Status);
        Assert.Equal(1, _made);
        _clock.Pass(TimeSpan.FromSeconds(1));
        Assert.Equal(202, (await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 7))))).Status);
        Assert.Equal(202, (await SendAsync(Delivery(Bytes(GitHubEvents.Run(id: 8))))).Status);
        Assert.Equal(2, _made);
    }

    [Fact]
    public async Task Of_a_body_without_end_only_one_byte_more_than_may_come_is_read()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/hooks/github-cloud-labs";
        context.Request.Headers["X-Hub-Signature-256"] = new Microsoft.Extensions.Primitives.StringValues(["sha256=a", "sha256=b"]);
        var endless = new Endless();
        context.Request.Body = endless;
        var request = await Server.ReadAsync(context.Request, CancellationToken.None);
        Assert.Equal(Limits.BodyBytes + 1, request.Body.Length);
        Assert.True(endless.Given < Limits.BodyBytes + 64 * 1024, $"{endless.Given} bytes were read");
        Assert.Equal("sha256=a,sha256=b", request.Header("x-hub-signature-256"));
    }

    /// <summary>A body that never ends, and counts what was taken of it.</summary>
    sealed class Endless : Stream
    {
        public long Given { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => Given; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            Given += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    sealed class Clock : TimeProvider
    {
        long _passed;

        public void Pass(TimeSpan time) => Interlocked.Add(ref _passed, time.Ticks);

        public override long GetTimestamp() => global::System.Diagnostics.Stopwatch.GetTimestamp() + Interlocked.Read(ref _passed) * global::System.Diagnostics.Stopwatch.Frequency / TimeSpan.TicksPerSecond;
    }

    [Fact]
    public void The_front_door_and_this_copy_s_own_name_are_origins_of_their_own_beside_the_site()
    {
        var settings = Settings.Read(name => name == "PLATFORM_LIVE_ORIGINS" ? $"{Site},https://oplf.dev,https://gcp.oplf.dev" : Setting(name));
        Assert.Equal(new HashSet<string> { Site, "https://oplf.dev", "https://gcp.oplf.dev" }, settings.Origins);
        Assert.Equal(settings.Origins, settings.Place.Origins);
    }

    [Theory]
    [InlineData("PLATFORM_GOOGLE_PROJECT", null, "PLATFORM_GOOGLE_PROJECT is not set")]
    [InlineData("PLATFORM_GOOGLE_PROJECT", "Showcase_Live", "PLATFORM_GOOGLE_PROJECT has to be")]
    [InlineData("PLATFORM_GITHUB_FEED", "shop-cloud-labs", "PLATFORM_GITHUB_FEED has to be")]
    [InlineData("PLATFORM_GITHUB_SECRET_NAME", "../other/secret", "PLATFORM_GITHUB_SECRET_NAME has to be")]
    [InlineData("PLATFORM_LIVE_REPOSITORY", "oplf-svg", "PLATFORM_LIVE_REPOSITORY has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://d1uid3ba1puocj.cloudfront.net", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://showcase-site.web.app", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://showcase-site.web.app/", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://web.app.evil.example", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev/", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev:444", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://www.oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://*.oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://oplf.dev.evil.example", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://aws.oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://azure.oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "http://gcp.oplf.dev", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PLATFORM_LIVE_ORIGINS", "https://gcp.oplf.dev:444", "PLATFORM_LIVE_ORIGINS has to be")]
    [InlineData("PORT", "0", "PORT has to be")]
    public void Settings_in_another_form_stop_the_start(string name, string? value, string said)
    {
        string? Changed(string asked) => asked == name ? value : Setting(asked);
        Assert.Contains(said, Assert.Throws<InvalidOperationException>(() => Settings.Read(Changed)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_sent_again_and_again_reaches_the_store_once()
    {
        var body = Bytes(GitHubEvents.Run(id: 7));
        Assert.Equal(202, (await SendAsync(Delivery(body))).Status);
        foreach (var _ in Enumerable.Range(0, 20))
            Assert.Equal(200, (await SendAsync(Delivery(body))).Status);
        Assert.Equal(1, _store.Takes);
    }

    [Fact]
    public void The_receiver_on_Google_has_nothing_of_another_cloud_and_no_package()
    {
        var names = typeof(Firestore).Assembly.GetReferencedAssemblies().Select(assembly => assembly.Name!).ToList();
        Assert.Contains("Platform.Receiving", names);
        Assert.All(names, name => Assert.True(name is "Platform.Core" or "Platform.Receiving" || name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || name.StartsWith("Microsoft.Extensions", StringComparison.Ordinal), name));
        var receiving = typeof(Receiver).Assembly.GetReferencedAssemblies().Select(assembly => assembly.Name!).ToList();
        Assert.All(receiving, name => Assert.True(name is "Platform.Core" || name.StartsWith("System", StringComparison.Ordinal), name));
        // Ours, that go to Cloud Run: nothing of AWS's, of Azure's or of PostgreSQL's, not even a name.
        foreach (var file in new[] { typeof(Firestore).Assembly.Location, typeof(Receiver).Assembly.Location, typeof(Delivery).Assembly.Location })
        {
            var text = File.ReadAllBytes(file);
            foreach (var word in new[] { "amazonaws", "cloudfront", "dynamodb", "lambda", "azure", "windows.net", "ossrdbms", "npgsql", "postgres", "IDENTITY_ENDPOINT" })
            {
                Assert.Equal(-1, text.AsSpan().IndexOf(Encoding.Unicode.GetBytes(word)));
                Assert.Equal(-1, text.AsSpan().IndexOf(Encoding.UTF8.GetBytes(word)));
            }
        }
    }
}
