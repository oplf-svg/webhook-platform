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
    static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);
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

        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(["the database did not answer"], _log.Said);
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

        await worker.StopAsync(CancellationToken.None);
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
        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(["the database did not answer", "the database answers again", "the database did not answer"], _log.Said);
    }

    [Fact]
    public async Task Stopping_ends_a_wait_at_once()
    {
        using var worker = Worker(new() { TroubleDelay = TimeSpan.FromHours(1), Pause = TimeSpan.FromMinutes(30) }, _ => throw Away);
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < 4; i++)
            await _clock.WaitAsync();
        // The clock ends no wait: only the stop can.
        await worker.StopAsync(CancellationToken.None).WaitAsync(Soon);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Four_loops_say_once_that_it_is_away_and_once_that_it_is_back()
    {
        var away = true;
        using var worker = Worker(new(), _ => Volatile.Read(ref away) ? throw Away : Task.FromResult(false));
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < 40; i++)
            (await _clock.WaitAsync()).End();
        Volatile.Write(ref away, false);
        for (var i = 0; i < 40; i++)
            (await _clock.WaitAsync()).End();
        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(["the database did not answer", "the database answers again"], _log.Said);
    }

    [Fact]
    public async Task A_try_that_began_before_the_database_was_back_does_not_say_it_is_away_again()
    {
        var tries = Channel.CreateUnbounded<(bool Careful, TaskCompletionSource<bool> End)>();
        using var worker = Worker(new() { Loops = 2 }, careful =>
        {
            var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tries.Writer.TryWrite((careful, end));
            return end.Task;
        });
        await worker.StartAsync(CancellationToken.None);
        var first = await tries.Reader.ReadAsync().AsTask().WaitAsync(Soon);
        var slow = await tries.Reader.ReadAsync().AsTask().WaitAsync(Soon);
        first.End.SetException(Away);
        (await _clock.WaitAsync()).End();
        (await tries.Reader.ReadAsync().AsTask().WaitAsync(Soon)).End.SetResult(false);
        await _clock.WaitAsync();
        // The other loop was still waiting for its connection all that time, and only now gives up.
        slow.End.SetException(Away);
        await _clock.WaitAsync();
        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(["the database did not answer", "the database answers again"], _log.Said);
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

    sealed class Lines : ILogger<EventWorker>
    {
        readonly ConcurrentQueue<string> _said = new();

        public string[] Said => [.. _said];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _said.Enqueue(formatter(state, exception));
    }

    /// <summary>A clock on which a wait ends only when the test says so.</summary>
    sealed class HeldClock : TimeProvider
    {
        readonly Channel<Wait> _waits = Channel.CreateUnbounded<Wait>();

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
