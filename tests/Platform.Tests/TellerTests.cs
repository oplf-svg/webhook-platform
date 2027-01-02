using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// What is written to be told, and how it gets there, one step at a time. The rows are those of docs/contract-telling.md. What
/// happens when a sender is killed is in crash/.
/// </summary>
public sealed class TellerTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    /// <summary>No step here waits longer than this: a mistake has to make a test fail, not stand still.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    readonly NpgsqlDataSource _source = Database.OpenWithPassword(database.Connection, "test");
    readonly WorkerSettings _settings = new() { TellTimeout = TimeSpan.FromSeconds(1), TellFirstDelay = TimeSpan.FromMinutes(1), TellAttempts = 3, FirstDelay = TimeSpan.FromMilliseconds(50) };
    readonly StandIn _web = new();
    readonly StandIn _app = new();
    readonly ConcurrentQueue<(LogLevel Level, string Text)> _said = new();
    readonly List<IDisposable> _made = [];
    Receivers _receivers = null!;
    Dictionary<string, byte[]> _secrets = null!;
    Inbox _inbox = null!;
    EventWorker _worker = null!;
    Teller _teller = null!;
    Outbox _outbox = null!;

    public async ValueTask InitializeAsync()
    {
        (_receivers, _secrets) = StandIn.Named(("north-web", _web.Url), ("north-app", _app.Url));
        _inbox = new Inbox(_source);
        _outbox = new Outbox(_source);
        (_worker, _teller) = Make(_source);
        await database.RunAsync("truncate inbox, conflicts, orders, totals, stock, outbox");
        await database.RunAsync("insert into stock values ('north', 'BOX-S', 1000), ('south', 'BOX-S', 1000), ('north', 'LAST', 1)");
    }

    public async ValueTask DisposeAsync()
    {
        _made.ForEach(made => made.Dispose());
        await _source.DisposeAsync();
        await _web.DisposeAsync();
        await _app.DisposeAsync();
    }

    (EventWorker, Teller) Make(NpgsqlDataSource source)
    {
        var teller = Teller.For(_receivers, source, _settings, new Lines<Teller>(_said))!;
        var worker = new EventWorker(source, new Inbox(source), new Ledger(_receivers), _settings, new Lines<EventWorker>(_said), teller: teller);
        _made.Add(worker);
        return (worker, teller);
    }

    sealed class Lines<T>(ConcurrentQueue<(LogLevel, string)> said) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => said.Enqueue((logLevel, formatter(state, exception)));
    }

    async Task Decide(string id, string number, string channel = "web", string shop = "north", string sku = "BOX-S", int quantity = 1)
    {
        await _inbox.StoreAsync($"{shop}-{channel}", id, shop, Sender.Order(number, sku: sku, quantity: quantity));
        Assert.True(await _worker.WorkOnceAsync(careful: true));
    }

    Task<string> Row(string number) => database.AskAsync<string>("select concat_ws(' ', state, attempts, coalesce(reason, '-')) from outbox where number = $1", number);

    Task<long> Rows() => database.AskAsync<long>("select count(*) from outbox");

    /// <summary>Makes what waits due now, instead of waiting for it.</summary>
    Task Due() => database.RunAsync("update outbox set due_at = now() where state = 'waiting'");

    [Fact]
    public async Task A_verdict_and_what_is_told_about_it_are_written_together()
    {
        await Decide("e1", "N-1", sku: "LAST");
        await Decide("e2", "N-2", sku: "LAST");
        Assert.Equal(2, await Rows());
        Assert.Equal("""{"type":"order.decided","shop":"north","feed":"north-web","order":"N-2","verdict":"sold_out"}""",
            Encoding.UTF8.GetString(await database.AskAsync<byte[]>("select body from outbox where number = 'N-2'")));
        // The same transaction wrote both.
        Assert.Equal(2, await database.AskAsync<long>("select count(*) from outbox t join orders o on o.feed = t.feed and o.event_id = t.event_id and o.xmin = t.xmin"));
    }

    [Fact]
    public async Task An_event_cannot_say_where_it_is_told()
    {
        await _inbox.StoreAsync("north-web", "e1", "north", Encoding.UTF8.GetBytes($$"""{"type":"order.placed","order":"N-1","sku":"BOX-S","quantity":1,"cents":1,"placed_at":"2026-11-24T10:00:00Z","url":"{{_app.Url}}","receiver":"{{_app.Url}}"}"""));
        Assert.True(await _worker.WorkOnceAsync(careful: true));
        Assert.True(await _teller.TellOnceAsync("north-web"));
        Assert.Single(_web.Heard);
        Assert.Empty(_app.Heard);
    }

    [Fact]
    public async Task A_verdict_that_is_taken_back_is_not_told()
    {
        await Decide("e1", "N-1");
        // The same number again: the safety net takes the whole transaction back.
        await Decide("e2", "N-1");
        await Decide("e3", "N-3", sku: "NOWHERE");
        Assert.Equal(1, await Rows());
    }

    [Fact]
    public async Task A_telling_that_cannot_be_written_takes_the_verdict_back()
    {
        await database.RunAsync("alter table outbox add constraint never check (false) not valid");
        try
        {
            await Decide("e1", "N-1");
            Assert.Equal(0, await database.AskAsync<long>("select count(*) from orders"));
        }
        finally
        {
            await database.RunAsync("alter table outbox drop constraint never");
        }
    }

    TellingWatch Watch(Receivers? receivers, NpgsqlDataSource? source = null) => new(source ?? _source, receivers, _settings, new Lines<TellingWatch>(_said));

    /// <summary>Makes what waits look as old as that, as if nobody had touched it since.</summary>
    Task Old(TimeSpan age) => database.RunAsync("update outbox set due_at = now() - $1 where state = 'waiting'", age);

    [Fact]
    public async Task A_feed_without_a_receiver_waits_is_counted_and_is_set_aside_after_the_time_limit()
    {
        await Decide("e1", "N-1", shop: "south");
        Assert.Equal("waiting 0 -", await Row("N-1"));
        var watch = Watch(_receivers);
        await watch.LookOnceAsync(setAside: true);
        Assert.Contains(_said, line => line.Level == LogLevel.Warning && line.Text == "south-web: 1 tellings wait, and no receiver is named for this feed");
        // Not before the time that all tries of another would take.
        await Old(_settings.TellPatience - TimeSpan.FromMinutes(1));
        await watch.LookOnceAsync(setAside: true);
        Assert.Equal("waiting 0 -", await Row("N-1"));
        await Old(_settings.TellPatience + TimeSpan.FromMinutes(1));
        // The look at the start only counts.
        await watch.LookOnceAsync(setAside: false);
        Assert.Equal("waiting 0 -", await Row("N-1"));
        await watch.LookOnceAsync(setAside: true);
        Assert.Equal($"aside 0 {TellingWatch.NobodyNamed}", await Row("N-1"));
        Assert.True(await database.AskAsync<bool>("select aside_at is not null from outbox"));
        Assert.Contains(_said, line => line.Level == LogLevel.Error && line.Text == $"south-web e1: the telling is set aside after attempt 0: {TellingWatch.NobodyNamed}");
        _said.Clear();
        await watch.LookOnceAsync(setAside: true);
        Assert.Equal((LogLevel.Warning, "south-web: 1 tellings are set aside and wait for a person"), Assert.Single(_said));
    }

    [Fact]
    public async Task What_another_worker_is_sending_is_not_set_aside()
    {
        // A worker with a newer file knows south-web, and has just had a no for one of them. This one does not know the feed.
        await Decide("e1", "N-1", shop: "south");
        await Decide("e2", "N-2", shop: "south");
        await Old(TimeSpan.FromDays(30));
        await database.RunAsync("update outbox set due_at = now() + interval '1 minute', attempts = 1 where number = 'N-1'");
        await Watch(_receivers).LookOnceAsync(setAside: true);
        Assert.Equal("waiting 0 -", await Row("N-2"));
    }

    [Fact]
    public async Task The_tellings_of_a_feed_with_a_receiver_are_left_to_their_sender()
    {
        await Decide("e1", "N-1");
        await Old(TimeSpan.FromDays(30));
        _said.Clear();
        await Watch(_receivers).LookOnceAsync(setAside: true);
        Assert.Equal("waiting 0 -", await Row("N-1"));
        Assert.Empty(_said);
        // And without the setting nobody has a receiver.
        await Watch(null).LookOnceAsync(setAside: true);
        Assert.Equal($"aside 0 {TellingWatch.NobodyNamed}", await Row("N-1"));
    }

    [Fact]
    public async Task A_worker_without_receivers_says_once_that_nobody_is_told_and_counts_what_is_left()
    {
        await Decide("e1", "N-1");
        _said.Clear();
        using var worker = new EventWorker(_source, new Inbox(_source), new Ledger(), _settings with { TellLook = TimeSpan.FromMilliseconds(50) }, new Lines<EventWorker>(_said), watch: Watch(null));
        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(600);
        await worker.StopAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Single(_said, line => line.Text == "no receivers are set (PLATFORM_RECEIVERS): nobody is told what was decided");
        Assert.True(_said.Count(line => line.Text == "north-web: 1 tellings wait, and no receiver is named for this feed") > 1);
    }

    [Fact]
    public async Task A_telling_arrives_once_and_is_marked()
    {
        await Decide("e1", "N-1");
        // Nothing of another feed's.
        Assert.False(await _teller.TellOnceAsync("north-app"));
        Assert.Empty(_app.Heard);
        Assert.True(await _teller.TellOnceAsync("north-web"));
        Assert.False(await _teller.TellOnceAsync("north-web"));
        var heard = Assert.Single(_web.Heard);
        Assert.Empty(_app.Heard);
        Assert.True(StandIn.IsSigned(heard, _secrets["north-web"]));
        Assert.False(StandIn.IsSigned(heard, _secrets["north-app"]));
        Assert.Equal(await database.AskAsync<string>("select id::text from outbox"), heard.Headers["webhook-id"]);
        Assert.Equal(await database.AskAsync<byte[]>("select body from outbox"), heard.Body);
        Assert.Equal("told 1 -", await Row("N-1"));
        Assert.True(await database.AskAsync<bool>("select told_at is not null and token is null from outbox"));
    }

    [Fact]
    public async Task What_was_not_taken_waits_and_comes_again_with_the_same_id_and_body()
    {
        _web.Answer = StandIn.Says(500);
        await Decide("e1", "N-1");
        Assert.True(await _teller.TellOnceAsync("north-web"));
        Assert.Equal("waiting 1 answered 500", await Row("N-1"));
        // Not before its time.
        Assert.True(await database.AskAsync<bool>("select due_at > now() from outbox"));
        _web.Answer = StandIn.Says(200);
        await Due();
        Assert.True(await _teller.TellOnceAsync("north-web"));
        Assert.Equal("told 2 -", await Row("N-1"));
        var heard = _web.Heard.ToArray();
        Assert.Equal(heard[0].Headers["webhook-id"], heard[1].Headers["webhook-id"]);
        Assert.Equal(heard[0].Body, heard[1].Body);
    }

    [Fact]
    public async Task After_its_last_try_a_telling_is_set_aside_and_said_and_the_order_stays()
    {
        _web.Answer = StandIn.Says(503);
        await Decide("e1", "N-1");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await Due();
            Assert.True(await _teller.TellOnceAsync("north-web"));
        }

        await Due();
        Assert.False(await _teller.TellOnceAsync("north-web"));
        Assert.Equal("aside 3 answered 503", await Row("N-1"));
        Assert.Equal(3, _web.Heard.Count);
        Assert.Equal("accepted", await database.AskAsync<string>("select verdict from orders"));
        Assert.Contains(_said, line => line.Level == LogLevel.Error && line.Text == "north-web e1: the telling is set aside after attempt 3: answered 503");
        Assert.DoesNotContain(_said, line => line.Text.Contains("127.0.0.1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_telling_of_a_sender_that_said_nothing_is_taken_again()
    {
        await Decide("e1", "N-1");
        var first = (await _outbox.TakeAsync("north-web", TimeSpan.FromMilliseconds(200), 3))!;
        Assert.Null(await _outbox.TakeAsync("north-web", TimeSpan.FromSeconds(1), 3));
        await Task.Delay(400);
        var second = (await _outbox.TakeAsync("north-web", TimeSpan.FromSeconds(30), 3))!;
        Assert.Equal((first.Id, 2), (second.Id, second.Attempt));
        // The first one comes back too late, and changes nothing.
        Assert.False(await _outbox.ToldAsync(first));
        Assert.Null(await _outbox.AgainAsync(first, "late", TimeSpan.Zero, 3));
        Assert.Equal("waiting 2 -", await Row("N-1"));
        Assert.True(await _outbox.ToldAsync(second));
    }

    [Fact]
    public async Task Senders_that_keep_dying_do_not_try_for_ever()
    {
        await Decide("e1", "N-1");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Assert.NotNull(await _outbox.TakeAsync("north-web", TimeSpan.Zero, 3));
            await Task.Delay(20);
        }

        Assert.False(await _teller.TellOnceAsync("north-web"));
        Assert.Equal("aside 3 no try is left, and its last sender said nothing", await Row("N-1"));
        Assert.Contains(_said, line => line.Level == LogLevel.Error && line.Text.StartsWith("north-web e1: the telling is set aside after attempt 3", StringComparison.Ordinal));
        Assert.Empty(_web.Heard);
    }

    [Fact]
    public async Task Two_senders_never_have_the_same_telling()
    {
        for (var number = 1; number <= 20; number++)
            await Decide($"e{number}", $"N-{number}");
        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _outbox.TakeAsync("north-web", TimeSpan.FromSeconds(30), 3)));
        var ids = taken.Where(one => one is not null).Select(one => one!.Id).ToList();
        Assert.NotEmpty(ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task A_receiver_that_hangs_holds_up_no_other_and_no_connection()
    {
        _web.Answer = null;
        // The worker with its loops, and for the teller a pool of one connection.
        var connection = new NpgsqlConnectionStringBuilder(database.Connection) { MaxPoolSize = 1 }.ConnectionString;
        await using var narrow = Database.OpenWithPassword(connection, "test");
        var teller = Teller.For(_receivers, narrow, _settings with { TellTimeout = TimeSpan.FromSeconds(10) }, new Lines<Teller>(_said))!;
        var hanging = teller.TellOnceAsync("north-web");
        Assert.False(await hanging);
        await Decide("e1", "N-1");
        hanging = teller.TellOnceAsync("north-web");
        // Not for ever: with no telling there is nothing to send, and the receiver is never asked.
        var asked = DateTime.UtcNow + Patience;
        while (_web.Heard.IsEmpty && !hanging.IsCompleted && DateTime.UtcNow < asked)
            await Task.Delay(20);
        Assert.NotEmpty(_web.Heard);
        await Decide("e2", "N-2", channel: "app");
        var start = DateTime.UtcNow;
        Assert.True(await teller.TellOnceAsync("north-app"));
        Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(3));
        Assert.Equal("told 1 -", await Row("N-2"));
        Assert.False(hanging.IsCompleted);
        Assert.True(await hanging.WaitAsync(Patience));
        Assert.Equal("waiting 1 no answer in time", await Row("N-1"));
    }

    [Fact]
    public async Task The_worker_tells_each_receiver_in_a_loop_of_its_own()
    {
        // Every try at this one takes the whole second, and there are many of them. One loop for both receivers would need a
        // second for each of the other's five.
        _web.Answer = null;
        for (var number = 1; number <= 6; number++)
            await _inbox.StoreAsync("north-web", $"w{number}", "north", Sender.Order($"W-{number}"));
        for (var number = 1; number <= 5; number++)
            await _inbox.StoreAsync("north-app", $"a{number}", "north", Sender.Order($"A-{number}"));
        await _worker.StartAsync(CancellationToken.None);
        var end = DateTime.UtcNow.AddSeconds(2.5);
        while (_app.Heard.Count < 5 && DateTime.UtcNow < end)
            await Task.Delay(20);
        await _worker.StopAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(5, _app.Heard.Count);
        Assert.Equal(5, await database.AskAsync<long>("select count(*) from outbox where state = 'told'"));
    }

    [Theory]
    [InlineData("alter table outbox rename to kept")]
    [InlineData("alter table outbox rename column aside_at to was")]
    public async Task A_worker_that_cannot_write_tellings_takes_no_event_and_goes_on_when_it_can(string breaks)
    {
        // A database of its own: this one loses its table.
        var other = new TestDatabase();
        await other.InitializeAsync();
        try
        {
            await other.RunAsync("insert into stock values ('north', 'BOX-S', 10)");
            await other.RunAsync(breaks);
            await using var source = Database.OpenWithPassword(other.Connection, "test");
            var quick = _settings with { TroubleDelay = TimeSpan.FromMilliseconds(100) };
            var teller = Teller.For(_receivers, source, quick, new Lines<Teller>(_said))!;
            using var worker = new EventWorker(source, new Inbox(source), new Ledger(_receivers), quick, new Lines<EventWorker>(_said), teller: teller);
            await new Inbox(source).StoreAsync("north-web", "e1", "north", Sender.Order("N-1"));
            await worker.StartAsync(CancellationToken.None);
            await Task.Delay(500);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal("waiting 0", await other.AskAsync<string>("select concat_ws(' ', state, attempts) from inbox"));
            Assert.Single(_said, line => line.Level == LogLevel.Error && line.Text.StartsWith("tellings cannot be written", StringComparison.Ordinal));
            await other.RunAsync(breaks.EndsWith("kept", StringComparison.Ordinal) ? "alter table kept rename to outbox" : "alter table outbox rename column was to aside_at");
            var end = DateTime.UtcNow.AddSeconds(20);
            while (_web.Heard.IsEmpty && DateTime.UtcNow < end)
                await Task.Delay(20);
            await worker.StopAsync(CancellationToken.None).WaitAsync(Patience);
            Assert.Single(_web.Heard);
            Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_table_that_goes_away_while_the_worker_runs_costs_no_order_a_try()
    {
        var other = new TestDatabase();
        await other.InitializeAsync();
        try
        {
            await other.RunAsync("insert into stock values ('north', 'BOX-S', 10)");
            await using var source = Database.OpenWithPassword(other.Connection, "test");
            var (worker, teller) = Make(source);
            Assert.True(await teller.ReadyAsync());
            await other.RunAsync("alter table outbox rename to kept");
            await new Inbox(source).StoreAsync("north-web", "e1", "north", Sender.Order("N-1"));
            Assert.True(await worker.WorkOnceAsync(careful: true));
            Assert.Equal("waiting 0", await other.AskAsync<string>("select concat_ws(' ', state, attempts) from inbox"));
            // And from then on no event is taken, nor anything sent.
            Assert.False(await worker.WorkOnceAsync(careful: true));
            Assert.False(await teller.TellOnceAsync("north-web"));
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_worker_that_waits_for_the_table_stops_when_asked()
    {
        var other = new TestDatabase();
        await other.InitializeAsync();
        try
        {
            await other.RunAsync("drop table outbox");
            await using var source = Database.OpenWithPassword(other.Connection, "test");
            var (worker, _) = Make(source);
            await worker.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            await worker.StopAsync(CancellationToken.None).WaitAsync(Patience);
            Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        }
        finally
        {
            await other.DisposeAsync();
        }
    }
}
