using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Core;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// No other class of tests runs while these do. Fifty buyers want a connection each at the same moment, and a database as
/// quick.sh starts it takes a hundred.
/// </summary>
[CollectionDefinition(nameof(AloneForTheRush), DisableParallelization = true)]
public sealed class AloneForTheRush;

/// <summary>Who gets the last piece, and what everybody else is told. See docs/contract-stock.md.</summary>
[Collection(nameof(AloneForTheRush))]
public sealed class StockTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    readonly NpgsqlDataSource _source = Database.OpenWithPassword(database.Connection, "test");
    readonly WorkerSettings _settings = new() { FirstDelay = TimeSpan.FromMilliseconds(50), TroubleDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 3 };
    Inbox _inbox = null!;
    Ledger _ledger = null!;
    EventWorker _worker = null!;

    public async ValueTask InitializeAsync()
    {
        _inbox = new Inbox(_source);
        _ledger = new Ledger();
        _worker = new EventWorker(_source, _inbox, _ledger, _settings, NullLogger<EventWorker>.Instance);
        await database.RunAsync("truncate inbox, conflicts, orders, totals, stock");
    }

    public async ValueTask DisposeAsync()
    {
        _worker.Dispose();
        await _source.DisposeAsync();
    }

    Task Put(int pieces, string sku = "BOX-S", string shop = "north") => database.RunAsync("insert into stock values ($1, $2, $3)", shop, sku, pieces);

    Task<int> Left(string sku = "BOX-S", string shop = "north") => database.AskAsync<int>("select pieces from stock where shop = $1 and sku = $2", shop, sku);

    static Claim For(string shop = "north") => new($"{shop}-web", "e1", shop, [], 1, Guid.NewGuid());

    static Order Wants(int quantity, string sku = "BOX-S") => new("N-1", sku, quantity, 100, DateTimeOffset.UnixEpoch);

    /// <summary>What reserve.sql says, for example "accepted" or "not_enough 2", in a transaction of its own.</summary>
    async Task<string> Reserve(int quantity, string sku = "BOX-S", string shop = "north", bool commit = true)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var verdict = await _ledger.ReserveAsync(For(shop), Wants(quantity, sku), connection, transaction);
        if (commit)
            await transaction.CommitAsync();
        return Said(verdict);
    }

    static string Said(Verdict? verdict) => verdict is null ? "unknown" : string.Create(CultureInfo.InvariantCulture, $"{verdict.Says} {verdict.Offered}").TrimEnd();

    /// <summary>
    /// Everybody asks at the same moment, each in a transaction of its own. The first one keeps the row until all the others wait
    /// for it, so that they really meet there. Says what each was told, and its turn: the order in which they had the row.
    /// </summary>
    async Task<(long Turn, string Said)[]> AllAtOnce(List<int> quantities)
    {
        await database.RunAsync("create sequence if not exists turn");
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var through = 0;
        var buyers = quantities.Select(quantity => Task.Run(async () =>
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await go.Task;
            var said = Said(await _ledger.ReserveAsync(For(), Wants(quantity), connection, transaction));
            // Still while it has the row, so the turn is the order in which they had it.
            await using var next = new NpgsqlCommand("select nextval('turn')", connection, transaction);
            var turn = (long)(await next.ExecuteScalarAsync())!;
            Interlocked.Increment(ref through);
            await commit.Task;
            await transaction.CommitAsync();
            return (turn, said);
        })).ToList();
        await Task.Delay(100);
        go.SetResult();
        for (var i = 0; Volatile.Read(ref through) != 1 || await Waiting() != quantities.Count - 1; i++)
        {
            Assert.True(i < 150 && Volatile.Read(ref through) <= 1, $"{Volatile.Read(ref through)} have the row, and {await Waiting()} of {quantities.Count - 1} wait for it");
            await Task.Delay(10);
        }

        commit.SetResult();
        return await Task.WhenAll(buyers);

        Task<long> Waiting() => database.AskAsync<long>("select count(*) from pg_stat_activity where datname = current_database() and application_name = 'test' and wait_event_type = 'Lock'");
    }

    // The worker.

    Task<Stored> Store(string id, byte[] body, string shop = "north", string channel = "web") => _inbox.StoreAsync($"{shop}-{channel}", id, shop, body);

    async Task Work(int times = 1)
    {
        for (var i = 0; i < times; i++)
            Assert.True(await _worker.WorkOnceAsync(careful: true));
    }

    /// <summary>Works on the next event as soon as it is due again, instead of after a time that is thought to be enough.</summary>
    async Task WorkWhenDue()
    {
        for (var i = 0; !await _worker.WorkOnceAsync(careful: true); i++)
        {
            Assert.True(i < 500, "nothing is due again");
            await Task.Delay(10);
        }
    }

    /// <summary>One event, stored and worked on.</summary>
    async Task Event(string id, string number, int quantity, string? insteadOf = null, string sku = "BOX-S", string shop = "north", string channel = "web", int cents = 100)
    {
        Assert.Equal(Stored.New, await Store(id, Sender.Order(number, sku, quantity, cents, insteadOf), shop, channel));
        await Work();
    }

    Task<string> Row(string id) => database.AskAsync<string>("select concat_ws(' ', state, attempts, coalesce(reason, '-')) from inbox where event_id = $1", id);

    Task<string> Order(string id) => database.AskAsync<string>(
        "select coalesce((select concat_ws(' ', number, quantity, verdict, coalesce(offered::text, '-'), coalesce(instead_of, '-')) from orders where event_id = $1), 'none')", id);

    Task<string> Total(string shop = "north") => database.AskAsync<string>("select coalesce((select orders || ' ' || cents from totals where shop = $1), 'none')", shop);

    // Taking.

    [Fact]
    public async Task All_of_it_is_taken_or_nothing()
    {
        await Put(7);
        Assert.Equal("accepted", await Reserve(3));
        Assert.Equal("not_enough 4", await Reserve(5));
        Assert.Equal(4, await Left());
        Assert.Equal("accepted", await Reserve(4));
        Assert.Equal("sold_out", await Reserve(1));
        Assert.Equal("sold_out", await Reserve(5));
        Assert.Equal(0, await Left());
    }

    [Fact]
    public async Task A_refusal_takes_nothing_and_offers_what_is_there()
    {
        await Put(2);
        Assert.Equal("not_enough 2", await Reserve(3));
        Assert.Equal("not_enough 2", await Reserve(999));
        Assert.Equal(2, await Left());
        Assert.Equal("accepted", await Reserve(2));
    }

    [Fact]
    public async Task An_item_that_nobody_knows_is_not_sold_out()
    {
        await Put(0, "BAG");
        Assert.Equal("sold_out", await Reserve(1, "BAG"));
        Assert.Equal("unknown", await Reserve(1, "HAT"));
        Assert.Equal("unknown", await Reserve(1, "BAG", "south"));
    }

    [Fact]
    public async Task The_same_item_of_another_shop_stays_as_it_is()
    {
        await Put(5);
        await Put(5, shop: "south");
        await Put(5, "BOX-M");
        Assert.Equal("accepted", await Reserve(5));
        Assert.Equal("sold_out", await Reserve(1));
        Assert.Equal(5, await Left(shop: "south"));
        Assert.Equal(5, await Left("BOX-M"));
    }

    [Fact]
    public async Task What_is_taken_back_is_there_again()
    {
        await Put(3);
        Assert.Equal("accepted", await Reserve(3, commit: false));
        Assert.Equal(3, await Left());
        Assert.Equal("accepted", await Reserve(3));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task Of_many_that_want_the_last_piece_one_gets_it(int buyers)
    {
        for (var round = 0; round < 10; round++)
        {
            await database.RunAsync("truncate stock");
            await Put(1);
            var said = (await AllAtOnce(Enumerable.Repeat(1, buyers).ToList())).Select(one => one.Said).ToList();
            Assert.Single(said, "accepted");
            Assert.Equal(buyers - 1, said.Count(one => one == "sold_out"));
            Assert.Equal(0, await Left());
        }
    }

    [Fact]
    public async Task Never_more_than_was_there_and_nobody_gets_a_part()
    {
        for (var round = 0; round < 20; round++)
        {
            await database.RunAsync("truncate stock");
            await Put(7);
            var wanted = Enumerable.Range(0, 24).Select(number => number % 3 + 1).ToList();
            var said = await AllAtOnce(wanted);
            // Decided once more, one after the other, in the order in which they had the row: each was told what was there then.
            var left = 7;
            foreach (var (quantity, (_, told)) in wanted.Zip(said).OrderBy(one => one.Second.Turn))
            {
                Assert.Equal(quantity <= left ? "accepted" : left > 0 ? string.Create(CultureInfo.InvariantCulture, $"not_enough {left}") : "sold_out", told);
                left -= quantity <= left ? quantity : 0;
            }

            Assert.Equal(0, left);
            Assert.Equal(0, await Left());
        }
    }

    [Fact]
    public async Task What_is_offered_is_what_is_left_and_not_what_was_there_before()
    {
        await Put(5);
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal("accepted", Said(await _ledger.ReserveAsync(For(), Wants(4), connection, transaction)));
        // This one begins while 5 are still there for it, and waits.
        var second = Task.Run(() => Reserve(3));
        await WaitsForARow();
        Assert.False(second.IsCompleted);
        await transaction.CommitAsync();
        Assert.Equal("not_enough 1", await second);
        Assert.Equal(1, await Left());
    }

    [Fact]
    public async Task What_is_offered_is_still_there_when_the_refusal_is_committed()
    {
        await Put(2);
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal("not_enough 2", Said(await _ledger.ReserveAsync(For(), Wants(3), connection, transaction)));
        // Nobody can take one of the two before the refusal is there.
        var second = Task.Run(() => Reserve(1));
        await WaitsForARow();
        Assert.False(second.IsCompleted);
        Assert.Equal(2, await Left());
        await transaction.CommitAsync();
        Assert.Equal("accepted", await second);
    }

    async Task WaitsForARow()
    {
        for (var i = 0; i < 100; i++)
        {
            if (await database.AskAsync<long>("select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'") > 0)
                return;
            await Task.Delay(10);
        }

        Assert.Fail("nobody waits");
    }

    // What the tables do not let in, whatever the code does.

    [Fact]
    public async Task Nobody_can_sell_what_is_not_there()
    {
        await Put(1);
        var problem = await Assert.ThrowsAsync<PostgresException>(() => database.RunAsync("update stock set pieces = pieces - 2"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, problem.SqlState);
        Assert.Equal(1, await Left());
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

    // Working.

    [Fact]
    public async Task A_refused_order_is_an_order_and_in_no_total()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        await Event("e2", "N-2", 2, cents: 700);
        await Event("e3", "N-3", 1);
        Assert.Equal("N-1 3 not_enough 2 -", await Order("e1"));
        Assert.Equal("N-2 2 accepted - -", await Order("e2"));
        Assert.Equal("N-3 1 sold_out - -", await Order("e3"));
        Assert.Equal(3, await database.AskAsync<long>("select count(*) from inbox where state = 'done' and attempts = 1 and reason is null"));
        Assert.Equal("1 700", await Total());
        Assert.Equal(0, await Left());
    }

    [Fact]
    public async Task An_event_that_comes_again_is_not_decided_again()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        await Event("e2", "N-2", 2);
        var body = Sender.Order("N-1", quantity: 3, cents: 100);
        Assert.Equal(Stored.Already, await Store("e1", body));
        Assert.Equal(Stored.Already, await Store("e2", Sender.Order("N-2", quantity: 2, cents: 100)));
        Assert.False(await _worker.WorkOnceAsync(careful: true));
        // The same offer as before, although nothing is there any more.
        Assert.Equal("N-1 3 not_enough 2 -", await Order("e1"));
        Assert.Equal(0, await Left());
        Assert.Equal(2, await database.AskAsync<long>("select count(*) from orders"));
    }

    [Fact]
    public async Task An_order_that_is_already_there_takes_no_second_piece()
    {
        await Put(5);
        await Event("e1", "N-1", 2);
        await Event("e2", "N-1", 2);
        Assert.Equal("aside 1 the order is already there", await Row("e2"));
        Assert.Equal(3, await Left());
        // Also when it was refused before.
        await Event("e3", "N-2", 9);
        await Event("e4", "N-2", 1);
        Assert.Equal("aside 1 the order is already there", await Row("e4"));
        Assert.Equal(3, await Left());
    }

    [Fact]
    public async Task Each_channel_is_decided_for_itself()
    {
        await Put(1);
        await Event("e1", "N-1", 1);
        await Event("e2", "N-1", 1, channel: "app");
        Assert.Equal("N-1 1 accepted - -", await Order("e1"));
        Assert.Equal("N-1 1 sold_out - -", await Order("e2"));
    }

    [Fact]
    public async Task An_order_for_an_item_that_nobody_knows_is_for_a_person()
    {
        await Put(5);
        await Event("e1", "N-1", 1, sku: "HAT");
        Assert.Equal("aside 1 nobody knows the item", await Row("e1"));
        Assert.Equal("none", await Order("e1"));
        Assert.Equal("none", await Total());
        Assert.Equal(5, await Left());
        Assert.Equal(1, await database.AskAsync<long>("select count(*) from stock"));
    }

    [Fact]
    public async Task A_step_that_fails_afterwards_gives_the_pieces_back()
    {
        await Put(5);
        await database.RunAsync("alter table totals add constraint full_up check (orders < 1) not valid");
        try
        {
            Assert.Equal(Stored.New, await Store("e1", Sender.Order("N-1", quantity: 2)));
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await WorkWhenDue();
                Assert.Equal(5, await Left());
            }

            Assert.Equal("aside 3 a step failed: 23514", await Row("e1"));
            Assert.Equal("none", await Order("e1"));
        }
        finally
        {
            await database.RunAsync("alter table totals drop constraint full_up");
        }
    }

    [Fact]
    public async Task Whoever_lost_the_claim_takes_nothing()
    {
        await Put(5);
        await Store("e1", Sender.Order("N-1", quantity: 2));
        // Somebody else has finished it in the meantime.
        await database.RunAsync("create function somebody_else() returns trigger language plpgsql as $$ begin return null; end $$");
        await database.RunAsync("create trigger lost before update on inbox for each row when (new.state = 'done') execute function somebody_else()");
        try
        {
            await Work();
        }
        finally
        {
            await database.RunAsync("drop trigger lost on inbox; drop function somebody_else()");
        }

        Assert.Equal(5, await Left());
        Assert.Equal("none", await Order("e1"));
    }

    [Fact]
    public async Task While_somebody_holds_the_item_others_wait_and_are_not_counted()
    {
        await Put(1);
        await using (var connection = await database.Outside.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var hold = new NpgsqlCommand("select 1 from stock for update", connection, transaction);
            await hold.ExecuteNonQueryAsync();
            await Store("e1", Sender.Order("N-1"));
            await Work();
        }

        Assert.Equal("waiting 0 trouble with the database: 55P03", await Row("e1"));
        Assert.Equal("none", await Order("e1"));
        await WorkWhenDue();
        Assert.Equal("N-1 1 accepted - -", await Order("e1"));
        Assert.Equal(0, await Left());
    }

    [Fact]
    public async Task Many_workers_share_out_what_is_there()
    {
        const int events = 240;
        await Put(150);
        await Put(1000, "BOX-M");
        for (var number = 0; number < events; number++)
            await Store($"e{number}", Sender.Order($"N-{number}", number % 5 == 0 ? "BOX-M" : "BOX-S", number % 3 + 1, number), channel: number % 2 == 0 ? "web" : "app");
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            while (await _worker.WorkOnceAsync(careful: true))
            {
            }
        })));
        Assert.Equal(events, await database.AskAsync<long>("select count(*) from inbox where state = 'done'"));
        Assert.Equal(events, await database.AskAsync<long>("select count(*) from orders"));
        Assert.Equal(150, await Left() + await database.AskAsync<long>("select sum(quantity) from orders where sku = 'BOX-S' and verdict = 'accepted'"));
        Assert.Equal(0, await Left());
        Assert.Equal(1000, await Left("BOX-M") + await database.AskAsync<long>("select sum(quantity) from orders where sku = 'BOX-M' and verdict = 'accepted'"));
        Assert.Equal(0, await database.AskAsync<long>("select count(*) from orders where sku = 'BOX-M' and verdict <> 'accepted'"));
        Assert.Equal(await database.AskAsync<string>("select count(*) || ' ' || sum(cents) from orders where verdict = 'accepted'"), await Total());
    }

    // Answering.

    [Fact]
    public async Task An_answer_to_an_offer_is_decided_like_any_order()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        await Event("e2", "N-2", 2, insteadOf: "N-1", cents: 70);
        Assert.Equal("N-2 2 accepted - N-1", await Order("e2"));
        // The refused one stays as it was.
        Assert.Equal("N-1 3 not_enough 2 -", await Order("e1"));
        Assert.Equal("1 70", await Total());
        Assert.Equal(0, await Left());
    }

    [Fact]
    public async Task Of_two_that_say_yes_to_the_same_pieces_one_gets_them()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        await Event("e2", "N-1", 3, channel: "app");
        await Event("e3", "N-2", 2, insteadOf: "N-1");
        await Event("e4", "N-2", 2, insteadOf: "N-1", channel: "app");
        Assert.Equal("N-2 2 accepted - N-1", await Order("e3"));
        Assert.Equal("N-2 2 sold_out - N-1", await Order("e4"));
    }

    [Fact]
    public async Task Two_answers_to_one_offer_are_two_orders()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        await Event("e2", "N-2", 1, insteadOf: "N-1");
        await Event("e3", "N-3", 2, insteadOf: "N-1");
        await Event("e4", "N-4", 1, insteadOf: "N-3");
        Assert.Equal("N-2 1 accepted - N-1", await Order("e2"));
        Assert.Equal("N-3 2 not_enough 1 N-1", await Order("e3"));
        // An answer that was refused with an offer can be answered as well.
        Assert.Equal("N-4 1 accepted - N-3", await Order("e4"));
        Assert.Equal("N-1 3 not_enough 2 -", await Order("e1"));
    }

    [Fact]
    public async Task An_offer_that_nobody_answers_stays_an_offer()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        Assert.False(await _worker.WorkOnceAsync(careful: true));
        Assert.Equal(2, await Left());
        Assert.Equal("none", await Total());
        Assert.Equal(1, await database.AskAsync<long>("select count(*) from orders"));
        await Event("e2", "N-2", 2);
        Assert.Equal("N-2 2 accepted - -", await Order("e2"));
    }

    [Theory]
    [InlineData("N-9", "BOX-S", "web")] // Nobody has such an order.
    [InlineData("N-2", "BOX-S", "web")] // It was accepted.
    [InlineData("N-3", "BAG", "web")] // It was sold out.
    [InlineData("N-1", "BOX-M", "web")] // It was for another item.
    [InlineData("N-1", "BOX-S", "app")] // It was on another channel.
    [InlineData("N-10", "BOX-S", "web")] // It names itself.
    public async Task An_answer_that_names_no_offer_is_for_a_person(string insteadOf, string sku, string channel)
    {
        await Put(6);
        await Put(5, "BOX-M");
        await Put(0, "BAG");
        await Event("e1", "N-1", 9);
        await Event("e2", "N-2", 1);
        await Event("e3", "N-3", 1, sku: "BAG");
        var before = await database.ListAsync<string>("select orders::text from orders order by number");
        await Event("e10", "N-10", 1, insteadOf, sku, channel: channel);
        Assert.Equal("aside 1 it answers an offer that was not made", await Row("e10"));
        Assert.Equal(before, await database.ListAsync<string>("select orders::text from orders order by number"));
        Assert.Equal("5 5 0", $"{await Left()} {await Left("BOX-M")} {await Left("BAG")}");
    }

    [Fact]
    public async Task An_answer_cannot_name_an_order_of_another_shop()
    {
        await Put(2);
        await Put(9, shop: "south");
        await Event("e1", "N-1", 3);
        // The other shop's feed has the same name, as far as the database is concerned.
        Assert.Equal(Stored.New, await _inbox.StoreAsync("north-web", "e2", "south", Sender.Order("N-2", quantity: 1, insteadOf: "N-1")));
        await Work();
        Assert.Equal("aside 1 it answers an offer that was not made", await Row("e2"));
        Assert.Equal(9, await Left(shop: "south"));
    }

    [Fact]
    public async Task The_named_order_stays_as_it_was()
    {
        await Put(2);
        await Event("e1", "N-1", 3);
        var before = await database.AskAsync<string>("select orders::text from orders where number = 'N-1'");
        await Event("e2", "N-2", 2, insteadOf: "N-1");
        await Event("e3", "N-3", 2, insteadOf: "N-1");
        Assert.Equal(before, await database.AskAsync<string>("select orders::text from orders where number = 'N-1'"));
    }
}
