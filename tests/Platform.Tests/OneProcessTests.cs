using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>The API with PLATFORM_WORKER=inside: one process that takes the events and makes their effect.</summary>
public sealed class OneProcessTests : IDisposable
{
    readonly string _feeds = Path.Combine(Path.GetTempPath(), $"feeds-{Guid.NewGuid():N}.json");

    public OneProcessTests() => File.WriteAllText(_feeds, $$"""{"feeds":[{"name":"north-web","shop":"north","secrets":["{{Sender.Written(Sender.NewSecret())}}"]}]}""");

    public void Dispose() => File.Delete(_feeds);

    // Nothing here opens a connection: the database is only named.
    WebApplication Build(params string[] more) => Platform.Api.Api.Build(
        ["--PLATFORM_DATABASE=Host=127.0.0.1;Port=1;Username=nobody;Password=none;Database=none", "--PLATFORM_DATABASE_SIGN_IN=password", $"--PLATFORM_FEEDS={_feeds}", .. more]);

    static EventWorker[] Workers(WebApplication app) => [.. app.Services.GetServices<IHostedService>().OfType<EventWorker>()];

    [Theory]
    [InlineData("Inside")]
    [InlineData("INSIDE")]
    [InlineData(" inside")]
    [InlineData("inside ")]
    [InlineData("yes")]
    [InlineData("true")]
    [InlineData("apart")]
    public void Only_one_word_turns_it_on(string word)
    {
        var problem = Assert.Throws<InvalidOperationException>(() => Build($"--PLATFORM_WORKER={word}"));
        Assert.Equal("PLATFORM_WORKER has to be \"inside\" or not set.", problem.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_it_the_API_has_no_worker(string? word)
    {
        await using var app = word is null ? Build() : Build($"--PLATFORM_WORKER={word}");
        Assert.Empty(Workers(app));
        Assert.Equal(0, Platform.Api.Api.ExitCode(app));
    }

    [Fact]
    public async Task With_it_the_API_has_one_worker_that_stops_after_the_server()
    {
        await using var app = Build("--PLATFORM_WORKER=inside");
        Assert.Single(Workers(app));
        // The host stops its services in the reverse order. So the server, being last, stops first and takes nothing new; then
        // the worker finishes what it has.
        var services = app.Services.GetServices<IHostedService>().ToList();
        Assert.Equal("GenericWebHostService", services[^1].GetType().Name);
        Assert.True(services.FindIndex(service => service is EventWorker) < services.Count - 1);
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(30), options.ShutdownTimeout);
        Assert.False(options.ServicesStopConcurrently);
    }

    [Fact]
    public void The_API_alone_has_the_same_time_to_stop() =>
        Assert.Equal(TimeSpan.FromSeconds(30), Build().Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value.ShutdownTimeout);

    [Theory]
    [InlineData("PLATFORM_LOOPS", "many")]
    [InlineData("PLATFORM_LEASE_MS", "0")]
    [InlineData("PLATFORM_PAUSE_MS", "-1")]
    [InlineData("PLATFORM_MAX_ATTEMPTS", "1.5")]
    public void Its_settings_are_checked_as_the_worker_checks_them(string name, string value)
    {
        var problem = Assert.Throws<InvalidOperationException>(() => Build("--PLATFORM_WORKER=inside", $"--{name}={value}"));
        Assert.Equal($"{name} is not a whole number above 0.", problem.Message);
    }

    [Fact]
    public async Task The_worker_settings_mean_nothing_without_it()
    {
        await using var app = Build("--PLATFORM_LOOPS=many");
        Assert.Empty(Workers(app));
    }
}

/// <summary>The same, with a real database.</summary>
public sealed class OneProcessDatabaseTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    static readonly byte[] North = Sender.NewSecret();
    readonly string _feeds = Path.Combine(Path.GetTempPath(), $"feeds-{Guid.NewGuid():N}.json");
    readonly HttpClient _client = new();

    public async ValueTask InitializeAsync()
    {
        await database.RunAsync("truncate inbox, conflicts, orders, totals");
        await File.WriteAllTextAsync(_feeds, $$"""{"feeds":[{"name":"north-web","shop":"north","secrets":["{{Sender.Written(North)}}"]}]}""");
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        File.Delete(_feeds);
        return ValueTask.CompletedTask;
    }

    WebApplication Build(string connection) => Platform.Api.Api.Build(
        [$"--PLATFORM_DATABASE={connection}", "--PLATFORM_DATABASE_SIGN_IN=password", $"--PLATFORM_FEEDS={_feeds}", "--urls=http://127.0.0.1:0",
         "--PLATFORM_WORKER=inside", "--PLATFORM_PAUSE_MS=40"]);

    static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    async Task<HttpStatusCode> Send(Uri address, string id, byte[] body)
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "/hooks/north-web")) { Content = new ByteArrayContent(body) };
        request.Headers.TryAddWithoutValidation("webhook-id", id);
        request.Headers.TryAddWithoutValidation("webhook-timestamp", at.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("webhook-signature", Sender.Sign(North, id, at, body));
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    async Task<string> Eventually(string sql, string expected)
    {
        var seen = "";
        for (var tries = 0; tries < 200 && seen != expected; tries++)
        {
            seen = await database.AskAsync<string>(sql);
            if (seen != expected)
                await Task.Delay(50);
        }

        return seen;
    }

    [Fact]
    public async Task One_process_takes_the_event_makes_its_effect_once_and_stops_with_0()
    {
        var app = Build(database.Connection);
        var running = app.RunAsync();
        try
        {
            var address = Address(app);
            Assert.Equal(HttpStatusCode.Accepted, await Send(address, "e1", Sender.Order("N-1", quantity: 2, cents: 300)));
            Assert.Equal(HttpStatusCode.OK, await Send(address, "e1", Sender.Order("N-1", quantity: 2, cents: 300)));
            Assert.Equal("1 300", await Eventually("select coalesce((select orders || ' ' || cents from totals where shop = 'north'), 'none')", "1 300"));
            Assert.Equal("done", await Eventually("select string_agg(state, ',') from inbox", "done"));
            // Each part keeps its own pool, under its own name.
            Assert.Equal("api,worker", await Eventually(
                $"select string_agg(distinct application_name, ',' order by application_name) from pg_stat_activity where datname = current_database() and application_name in ('api', 'worker')", "api,worker"));
        }
        finally
        {
            await app.StopAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(35));
            await app.DisposeAsync();
        }

        Assert.Equal(0, Platform.Api.Api.ExitCode(app));
    }

    [Fact]
    public async Task A_worker_that_breaks_stops_the_process_and_says_1()
    {
        // A database without the tables: the worker breaks at its first claim, as it does on its own.
        var empty = new NpgsqlConnectionStringBuilder(database.Connection) { Database = "postgres" }.ConnectionString;
        var app = Build(empty);
        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Platform.Api.Api.ExitCode(app));
        await app.DisposeAsync();
    }
}
