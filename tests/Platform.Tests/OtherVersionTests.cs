using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// Programs and databases of two versions meet: the migration is started by hand, so a new program runs for a while on a database
/// without the stock, and a program that is taken back runs on a database that has it. A receiver of GitHub's news has to go on
/// in both.
/// </summary>
public sealed class OtherVersionTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    /// <summary>db/effect.sql as the images before the stock have it.</summary>
    const string EffectBefore = """
        with placed as (
          insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at)
          values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at)
          returning shop, cents
        )
        insert into totals as total (shop, orders, cents)
        select shop, 1, cents from placed
        on conflict (shop) do update
           set orders = total.orders + 1,
               cents  = total.cents + excluded.cents
        """;

    [Fact]
    public async Task The_statement_of_an_order_from_before_the_stock_still_runs()
    {
        await using var command = database.Outside.CreateCommand(EffectBefore);
        foreach (var (name, value) in new (string, object)[] { ("shop", "north"), ("number", "N-1"), ("feed", "north-web"), ("event_id", "e1"), ("sku", "BOX-S"), ("quantity", 2), ("cents", 300L), ("placed_at", DateTime.UtcNow) })
            command.Parameters.AddWithValue(name, value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        Assert.Equal("accepted", await database.AskAsync<string>("select verdict from orders where number = 'N-1'"));
    }

    [Fact]
    public async Task A_run_of_GitHub_is_worked_on_in_a_database_without_the_stock()
    {
        // A database of its own, as it was before db/004_stock.sql.
        var older = new TestDatabase();
        await older.InitializeAsync();
        try
        {
            await older.RunAsync("drop table stock");
            await older.RunAsync("alter table orders drop constraint an_offer_is_less_than_wanted, drop column verdict, drop column offered, drop column instead_of");
            await using var source = Database.OpenWithPassword(older.Connection, "test");
            var inbox = new Inbox(source);
            using var worker = new EventWorker(source, inbox, new Ledger(), new WorkerSettings(), NullLogger<EventWorker>.Instance);
            await inbox.AskAsync(CancellationToken.None);
            await inbox.StoreAsync("github-cloud-labs", "e1", "github", Encoding.UTF8.GetBytes(GitHubEvents.Run().ToJsonString()));
            Assert.True(await worker.WorkOnceAsync(careful: true));
            Assert.Equal("done", await older.AskAsync<string>("select state from inbox"));
            Assert.Equal(1, await older.AskAsync<long>("select count(*) from runs"));
        }
        finally
        {
            await older.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_order_is_decided_in_a_database_with_and_without_the_outbox()
    {
        // A database of its own, as it was before db/005_outbox.sql, and then as it is after it.
        var other = new TestDatabase();
        await other.InitializeAsync();
        try
        {
            await other.RunAsync("insert into stock values ('north', 'BOX-S', 10)");
            await using var source = Database.OpenWithPassword(other.Connection, "test");
            var inbox = new Inbox(source);
            using var worker = new EventWorker(source, inbox, new Ledger(), new WorkerSettings(), NullLogger<EventWorker>.Instance);
            await inbox.StoreAsync("north-web", "e1", "north", Sender.Order("N-1"));
            Assert.True(await worker.WorkOnceAsync(careful: true));
            // Without receivers a worker writes none, as a program from before the tellings.
            Assert.Equal(0, await other.AskAsync<long>("select count(*) from outbox"));
            await other.RunAsync("drop table outbox");
            await inbox.StoreAsync("north-web", "e2", "north", Sender.Order("N-2"));
            Assert.True(await worker.WorkOnceAsync(careful: true));
            Assert.Equal(["done", "done"], await other.ListAsync<string>("select state from inbox"));
        }
        finally
        {
            await other.DisposeAsync();
        }
    }
}
