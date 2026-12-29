using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>db/once.sql on the tables as the migration makes them: what counts as stored, and what a mismatch is.</summary>
public sealed class OnceTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    const string Repository = "oplf-svg/cloud-labs";

    readonly NpgsqlDataSource _source = Database.OpenWithPassword(database.Connection, "test");
    int _next;

    public async ValueTask InitializeAsync() => await database.RunAsync("truncate inbox, conflicts, runs");

    public ValueTask DisposeAsync() => _source.DisposeAsync();

    Task<OnceCount> Count() => Once.CountAsync(_source, CancellationToken.None);

    static byte[] About(string repository, long? run)
    {
        var body = new JsonObject { ["repository"] = new JsonObject { ["full_name"] = repository } };
        if (run is { } id)
            body["workflow_run"] = new JsonObject { ["id"] = id };
        else
            body["zen"] = "z";
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }

    Task Delivery(byte[] body, string state = "done", string feed = "github-cloud-labs") =>
        database.RunAsync("insert into inbox (feed, event_id, shop, body, state, reason) values ($1, $2, 'github', $3, $4::text, case when $4::text = 'aside' then 'test' end)",
            feed, $"e{++_next}", body, state);

    Task Run(long id, long seen, string repository = Repository) =>
        database.RunAsync("""
            insert into runs (repository, run_id, attempt, workflow, event, status, created_at, updated_at, feed, event_id, seen, from_fork)
            values ($1, $2, 1, 'night', 'schedule', 'queued', now(), now(), 'github-cloud-labs', 'e0', $3, false)
            """, repository, id, seen);

    [Fact]
    public async Task Each_done_delivery_counted_once_holds()
    {
        await Delivery(About(Repository, 41));
        await Delivery(About(Repository, 41));
        await Delivery(About(Repository, 42));
        // Not applied (yet), set aside, a ping, another feed's, and a shop's body that is not even JSON: none of them counts.
        await Delivery(About(Repository, 42), state: "waiting");
        await Delivery(About(Repository, 42), state: "aside");
        await Delivery(About(Repository, null));
        await Delivery(About(Repository, 41), feed: "north-web");
        await Delivery("not json"u8.ToArray(), feed: "north-web");
        await Run(41, 2);
        await Run(42, 1);

        var count = await Count();
        Assert.Equal(new OnceCount(2, 2, 0), count);
        Assert.True(count.Holds);
        Assert.Equal("runs checked 2, seen==stored 2, mismatches 0", count.ToString());
    }

    [Fact]
    public async Task A_delivery_worked_on_twice_is_a_mismatch()
    {
        await Delivery(About(Repository, 41));
        await Run(41, 2);
        var count = await Count();
        Assert.Equal(new OnceCount(1, 0, 1), count);
        Assert.False(count.Holds);
    }

    [Fact]
    public async Task A_done_delivery_that_was_not_counted_is_a_mismatch()
    {
        await Delivery(About(Repository, 41));
        await Delivery(About(Repository, 41));
        await Run(41, 1);
        Assert.Equal(new OnceCount(1, 0, 1), await Count());
    }

    [Fact]
    public async Task A_delivery_about_a_run_that_is_not_there_is_a_mismatch()
    {
        await Delivery(About(Repository, 41));
        Assert.Equal(new OnceCount(0, 0, 1), await Count());
    }

    [Fact]
    public async Task The_same_run_number_in_another_repository_is_another_run()
    {
        await Delivery(About(Repository, 41));
        await Run(41, 1);
        await Run(41, 1, "oplf-svg/other");
        Assert.Equal(new OnceCount(2, 1, 1), await Count());
    }

    [Fact]
    public async Task Nothing_at_all_does_not_hold()
    {
        var count = await Count();
        Assert.Equal(new OnceCount(0, 0, 0), count);
        Assert.False(count.Holds);
    }
}

/// <summary>When the three numbers say that `once` holds. It needs no database.</summary>
public sealed class OnceCountTests
{
    [Theory]
    [InlineData(2, 2, 0, true)]
    [InlineData(2, 1, 1, false)]
    [InlineData(0, 0, 1, false)]
    [InlineData(0, 0, 0, false)]
    public void It_holds_only_when_runs_were_checked_and_none_differs(long runs, long equal, long mismatches, bool holds) =>
        Assert.Equal(holds, new OnceCount(runs, equal, mismatches).Holds);
}
