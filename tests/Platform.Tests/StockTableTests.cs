using Npgsql;
using Xunit;

namespace Platform.Tests;

/// <summary>What the tables of the stock do not let in, whatever a program does. See db/004_stock.sql.</summary>
public sealed class StockTableTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await database.RunAsync("truncate orders, stock");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Nobody_can_sell_what_is_not_there()
    {
        await database.RunAsync("insert into stock values ('north', 'BOX-S', 1)");
        var problem = await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync("update stock set pieces = pieces - 2"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, problem.SqlState);
        Assert.Equal(1, await database.AskAsync<int>("select pieces from stock"));
    }

    [Fact]
    public async Task An_order_that_says_no_verdict_is_accepted()
    {
        await database.RunAsync("insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at) values ('north', 'N-1', 'north-web', 'e1', 'BOX-S', 3, 1, now())");
        Assert.Equal("accepted", await database.AskAsync<string>("select verdict from orders"));
    }

    [Theory]
    [InlineData("'accepted', null", true)]
    [InlineData("'sold_out', null", true)]
    [InlineData("'not_enough', 1", true)]
    [InlineData("'not_enough', 2", true)]
    [InlineData("'not_enough', 3", false)]
    [InlineData("'not_enough', 0", false)]
    [InlineData("'not_enough', -1", false)]
    [InlineData("'not_enough', null", false)]
    [InlineData("'accepted', 1", false)]
    [InlineData("'sold_out', 1", false)]
    [InlineData("'maybe', null", false)]
    [InlineData("null, null", false)]
    public async Task An_offer_is_less_than_was_wanted_and_belongs_to_a_refusal(string verdict, bool right)
    {
        var insert = $"insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, offered) values ('north', 'N-1', 'north-web', 'e1', 'BOX-S', 3, 1, now(), {verdict})";
        if (right)
            await database.RunAsync(insert);
        else
            Assert.StartsWith("23", (await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync(insert))).SqlState, StringComparison.Ordinal);
    }
}
