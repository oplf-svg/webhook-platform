using Npgsql;
using Xunit;

namespace Platform.Tests;

/// <summary>What the table of the tellings does not let in, whatever a program does. See db/005_outbox.sql.</summary>
public sealed class OutboxTableTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await database.RunAsync("truncate outbox");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    const string Insert = "insert into outbox (feed, shop, event_id, number, body";

    [Fact]
    public async Task A_new_telling_waits_untried_with_an_id_of_its_own()
    {
        await database.RunAsync(Insert + ") values ('north-web', 'north', 'e1', 'N-1', '\\x7b7d'), ('north-web', 'north', 'e2', 'N-2', '\\x7b7d')");
        Assert.Equal(2, await database.AskAsync<long>("select count(distinct id) from outbox where state = 'waiting' and attempts = 0 and due_at <= now() and token is null and told_at is null"));
    }

    [Theory]
    [InlineData("'waiting', 0, null, null, null, null", true)]
    [InlineData("'waiting', 1, gen_random_uuid(), null, null, null", true)]
    [InlineData("'told', 1, null, null, now(), null", true)]
    [InlineData("'aside', 8, null, 'answered 500', null, now()", true)]
    [InlineData("'sent', 1, null, null, null, null", false)]
    [InlineData("'waiting', -1, null, null, null, null", false)]
    [InlineData("'told', 1, gen_random_uuid(), null, now(), null", false)]
    [InlineData("'aside', 8, null, null, null, now()", false)]
    [InlineData("'told', 1, null, null, null, null", false)]
    [InlineData("'waiting', 1, null, null, now(), null", false)]
    [InlineData("'aside', 8, null, 'answered 500', null, null", false)]
    [InlineData("'waiting', 1, null, null, null, now()", false)]
    [InlineData("'told', 1, null, null, now(), now()", false)]
    public async Task A_telling_is_waiting_told_or_aside_and_says_why(string values, bool right)
    {
        var insert = $"{Insert}, state, attempts, token, reason, told_at, aside_at) values ('north-web', 'north', 'e1', 'N-1', '\\x7b7d', {values})";
        if (right)
            await database.RunAsync(insert);
        else
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync(insert))).SqlState);
    }

    // What a person writes to send one again, as docs/contract-telling.md has it.
    const string Resend = "update outbox set state = 'waiting', attempts = 0, due_at = now(), token = null, reason = null, told_at = null, aside_at = null where id = $1 and state <> 'waiting'";

    [Theory]
    [InlineData("'told', 1, null, now(), null")]
    [InlineData("'aside', 8, 'answered 500', null, now()")]
    public async Task One_statement_sends_again_what_was_told_or_set_aside_and_leaves_nothing_behind(string values)
    {
        var id = await database.AskAsync<Guid>($"{Insert}, state, attempts, reason, told_at, aside_at) values ('north-web', 'north', 'e1', 'N-1', '\\x7b7d', {values}) returning id");
        await database.RunAsync(Resend, id);
        Assert.Equal(1, await database.AskAsync<long>("select count(*) from outbox where state = 'waiting' and attempts = 0 and reason is null and told_at is null and aside_at is null and due_at <= now()"));
        // Half a statement cannot be done: the table refuses what would leave a moment behind.
        await database.RunAsync($"update outbox set state = 'told', told_at = now()");
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync("update outbox set state = 'waiting'"))).SqlState);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2048, true)]
    [InlineData(2049, false)]
    public async Task A_telling_is_short(int bytes, bool right)
    {
        var insert = $"{Insert}) values ('north-web', 'north', 'e1', 'N-1', decode(repeat('00', {bytes}), 'hex'))";
        if (right)
            await database.RunAsync(insert);
        else
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync(insert))).SqlState);
    }
}
