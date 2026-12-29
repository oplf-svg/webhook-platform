using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>A worker whose database is away. No database is needed for this, and no test waits for the time to pass.</summary>
public sealed class WorkerAwayTests
{
    static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);
    static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    static readonly NpgsqlException Away = new("no connection");

    readonly HeldClock _clock = new();
    readonly Lines _log = new();

    [Fact]
    public async Task With_a_database_that_is_not_there_it_waits_longer_each_time_up_to_a_limit()
    {
        // Nothing listens on port 1: the real way from a refused connection to the wait.
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x");
        using var worker = new EventWorker(source, new Inbox(source), new Ledger(), new WorkerSettings { Loops = 1 }, _log, _clock);
        await worker.StartAsync(CancellationToken.None);

        foreach (var window in new[] { 500, 1000, 2000, 4000, 5000, 5000, 5000 })
        {
            var wait = await _clock.WaitAsync();
            Assert.InRange(wait.Length.TotalMilliseconds, window / 2.0, window);
            wait.End();
        }

        await Stop(worker);
        var line = Assert.Single(_log.All);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<NpgsqlException>(line.Problem);
        Assert.Equal(Trouble("NpgsqlException", 1, 1, 1), line.Text);
    }

    [Fact]
    public async Task The_waits_at_the_limit_are_not_all_the_same()
    {
        using var worker = Worker(new() { Loops = 1 }, _ => throw Away);
        await worker.StartAsync(CancellationToken.None);
        var waits = new List<double>();
        for (var i = 0; i < 60; i++)
        {
            var wait = await _clock.WaitAsync();
            waits.Add(wait.Length.TotalSeconds);
            wait.End();
        }

        await Stop(worker);
        Assert.All(waits.Skip(4), seconds => Assert.InRange(seconds, 2.5, 5));
        Assert.True(waits.Skip(4).Distinct().Count() > 40);
    }

    [Fact]
    public async Task The_first_answer_starts_over_and_an_empty_queue_is_asked_as_often_as_ever()
    {
        // Away four times, then an empty queue twice, then an event, then away again.
        var answers = new Queue<bool?>([null, null, null, null, false, false, true, null]);
        using var worker = Worker(new() { Loops = 1 }, _ => answers.TryDequeue(out var answer) ? Task.FromResult(answer ?? throw Away) : Task.FromResult(false));
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < 4; i++)
            (await _clock.WaitAsync()).End();

        for (var i = 0; i < 2; i++)
        {
            var empty = await _clock.WaitAsync();
            Assert.Equal(TimeSpan.FromMilliseconds(250), empty.Length);
            empty.End();
        }

        // No wait after the event, and the next trouble begins small.
        var again = await _clock.WaitAsync();
        Assert.InRange(again.Length.TotalMilliseconds, 250, 500);
        await Stop(worker);
        var trouble = Trouble("NpgsqlException", 1, 1, 1);
        Assert.Equal([trouble, Again(3), trouble], _log.Said);
    }

    [Fact]
    public async Task Stopping_ends_a_wait_at_once()
    {
        using var worker = Worker(new() { TroubleDelay = TimeSpan.FromHours(1), Pause = TimeSpan.FromMinutes(30) }, _ => throw Away);
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < 4; i++)
            await _clock.WaitAsync();
        // The clock ends no wait: only the stop can.
        await Stop(worker);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_long_outage_is_said_at_once_then_once_a_minute_and_its_end_once()
    {
        var away = true;
        using var worker = Worker(new(), _ => Volatile.Read(ref away) ? throw Away : Task.FromResult(false));
        await worker.StartAsync(CancellationToken.None);
        // Ten minutes: every five seconds all four loops try again.
        var waits = await Round(4);
        for (var i = 0; i < 120; i++)
        {
            _clock.Go(TimeSpan.FromSeconds(5));
            waits.ForEach(wait => wait.End());
            waits = await Round(4);
        }

        Volatile.Write(ref away, false);
        waits.ForEach(wait => wait.End());
        await Round(4);
        await Stop(worker);
        Assert.Equal(
            [Trouble("NpgsqlException", 1, 4, 1), .. Enumerable.Repeat(Trouble("NpgsqlException", 4, 4, 48), 10), Again(3)],
            _log.Said);
        Assert.All(_log.All.SkipLast(1), line => Assert.Equal((LogLevel.Error, (Exception?)Away), (line.Level, line.Problem)));
        Assert.Equal(LogLevel.Information, _log.All[^1].Level);
    }

    [Fact]
    public async Task One_loop_that_keeps_failing_alone_is_said_as_that_and_nothing_says_it_is_over()
    {
        var broken = true;
        var full = new PostgresException("could not extend file", "ERROR", "ERROR", "53100");
        using var worker = Worker(new(), careful => careful && Volatile.Read(ref broken) ? throw full : Task.FromResult(false));
        await worker.StartAsync(CancellationToken.None);
        var waits = await Round(4);
        for (var i = 0; i < 120; i++)
        {
            _clock.Go(TimeSpan.FromSeconds(5));
            waits.ForEach(wait => wait.End());
            waits = await Round(4);
        }

        var first = Trouble("PostgresException: 53100", 1, 4, 1);
        var later = Trouble("PostgresException: 53100", 1, 4, 12);
        Assert.Equal([first, .. Enumerable.Repeat(later, 10)], _log.Said);
        Assert.All(_log.All, line => Assert.Equal((LogLevel.Error, (Exception?)full), (line.Level, line.Problem)));

        Volatile.Write(ref broken, false);
        waits.ForEach(wait => wait.End());
        await Round(4);
        await Stop(worker);
        Assert.Equal(Again(0), _log.Said[^1]);
        Assert.Equal(12, _log.Said.Length);
    }

    [Fact]
    public async Task A_new_kind_of_cause_is_said_at_once_and_two_that_take_turns_do_not_fill_the_log()
    {
        Exception[] causes =
        [
            Away,
            new PostgresException("disk full", "ERROR", "ERROR", "53100"),
            new PostgresException("statement timeout", "ERROR", "ERROR", "57014"),
        ];
        var now = 0;
        using var worker = Worker(new() { Loops = 1 }, _ => throw causes[Volatile.Read(ref now)]);
        await worker.StartAsync(CancellationToken.None);
        var wait = await _clock.WaitAsync();

        async Task Fail(int cause)
        {
            Volatile.Write(ref now, cause);
            wait.End();
            wait = await _clock.WaitAsync();
        }

        await Fail(0);
        await Fail(1);
        Assert.Equal([Trouble("NpgsqlException", 1, 1, 1), Trouble("PostgresException: 53100", 1, 1, 2)], _log.Said);
        Assert.Same(causes[1], _log.All[^1].Problem);
        for (var i = 0; i < 40; i++)
            await Fail(i % 2);
        Assert.Equal(2, _log.Said.Length);
        await Fail(2);
        Assert.Equal(Trouble("PostgresException: 57014", 1, 1, 41), _log.Said[^1]);
        Assert.Same(causes[2], _log.All[^1].Problem);
        // A minute later the line says what is wrong now, although that kind was said before.
        _clock.Go(Minute);
        await Fail(0);
        Assert.Equal(Trouble("NpgsqlException", 1, 1, 1), _log.Said[^1]);
        Assert.Same(Away, _log.All[^1].Problem);
        await Stop(worker);
        Assert.Equal(4, _log.Said.Length);
    }

    [Fact]
    public async Task A_try_that_began_before_the_trouble_does_not_say_it_is_over()
    {
        var tries = new Tries();
        using var worker = Worker(new() { Loops = 2 }, tries.Begin);
        await worker.StartAsync(CancellationToken.None);
        var first = await tries.NextAsync();
        var slow = await tries.NextAsync();
        first.SetException(Away);
        await _clock.WaitAsync();
        slow.SetResult(false);
        await _clock.WaitAsync();
        await Stop(worker);
        Assert.Equal([Trouble("NpgsqlException", 1, 2, 1)], _log.Said);
    }

    [Fact]
    public async Task A_try_that_began_before_the_database_was_back_does_not_say_it_is_away_again()
    {
        var tries = new Tries();
        using var worker = Worker(new() { Loops = 2 }, tries.Begin);
        await worker.StartAsync(CancellationToken.None);
        var first = await tries.NextAsync();
        var slow = await tries.NextAsync();
        first.SetException(Away);
        (await _clock.WaitAsync()).End();
        (await tries.NextAsync()).SetResult(false);
        await _clock.WaitAsync();
        // The other loop was still waiting for its connection all that time, and only now gives up.
        slow.SetException(Away);
        var wait = await _clock.WaitAsync();
        Assert.Equal([Trouble("NpgsqlException", 1, 2, 1), Again(0)], _log.Said);
        // Its next try began after the database was back: if that fails too, it is said.
        wait.End();
        (await tries.NextAsync()).SetException(Away);
        await _clock.WaitAsync();
        await Stop(worker);
        Assert.Equal(Trouble("NpgsqlException", 1, 2, 1), _log.Said[^1]);
        Assert.Equal(3, _log.Said.Length);
    }

    [Theory]
    [InlineData(4_999)]
    [InlineData(5_000)]
    [InlineData(60_000)]
    public async Task With_a_long_pause_it_waits_between_one_and_two_pauses_while_away(int pause)
    {
        using var worker = Worker(new() { Loops = 1, Pause = TimeSpan.FromMilliseconds(pause) }, _ => throw Away);
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < 20; i++)
        {
            var wait = await _clock.WaitAsync();
            Assert.InRange(wait.Length.TotalMilliseconds, pause, 2 * pause);
            wait.End();
        }

        await Stop(worker);
    }

    [Fact]
    public async Task What_is_no_trouble_with_the_database_still_ends_the_worker()
    {
        using var worker = Worker(new(), _ => throw new InvalidOperationException("broken"));
        await worker.StartAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(Soon));
    }

    /// <summary>A worker that never comes near a database: what a try does is said here.</summary>
    EventWorker Worker(WorkerSettings settings, Func<bool, Task<bool>> work) => new(null!, null!, new Ledger(), settings, _log, _clock) { Work = work };

    static string Trouble(string cause, int failing, int loops, int tries) =>
        $"trouble with the database ({cause}): {failing} of {loops} loops failed their last try, {tries} tries failed since the last line";

    static string Again(int tries) => $"the database answers again: no loop is failing, {tries} tries failed since the last line";

    static Task Stop(EventWorker worker) => worker.StopAsync(CancellationToken.None).WaitAsync(Soon);

    /// <summary>The next wait of so many loops.</summary>
    async Task<List<HeldClock.Wait>> Round(int loops)
    {
        var waits = new List<HeldClock.Wait>();
        for (var i = 0; i < loops; i++)
            waits.Add(await _clock.WaitAsync());
        return waits;
    }

    /// <summary>Tries that end only when the test says how.</summary>
    sealed class Tries
    {
        readonly Channel<TaskCompletionSource<bool>> _begun = Channel.CreateUnbounded<TaskCompletionSource<bool>>();

        public Task<bool> Begin(bool careful)
        {
            var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _begun.Writer.TryWrite(end);
            return end.Task;
        }

        public Task<TaskCompletionSource<bool>> NextAsync() => _begun.Reader.ReadAsync().AsTask().WaitAsync(Soon);
    }

    sealed class Lines : ILogger<EventWorker>
    {
        readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Problem)> _lines = new();

        public (LogLevel Level, string Text, Exception? Problem)[] All => [.. _lines];

        public string[] Said => [.. _lines.Select(line => line.Text)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue((logLevel, formatter(state, exception), exception));
    }

    /// <summary>A clock on which a wait ends only when the test says so.</summary>
    sealed class HeldClock : TimeProvider
    {
        readonly Channel<Wait> _waits = Channel.CreateUnbounded<Wait>();

        long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        /// <summary>Time passes. No wait ends by that.</summary>
        public void Go(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);

        /// <summary>The next wait that somebody has begun.</summary>
        public Task<Wait> WaitAsync() => _waits.Reader.ReadAsync().AsTask().WaitAsync(Soon);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var wait = new Wait(callback, state, dueTime);
            _waits.Writer.TryWrite(wait);
            return wait;
        }

        public sealed class Wait(TimerCallback callback, object? state, TimeSpan length) : ITimer
        {
            public TimeSpan Length => length;

            public void End() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
