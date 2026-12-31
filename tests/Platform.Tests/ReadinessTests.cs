using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>/health/ready keeps its answer for a moment, and all who ask at once wait for the same question.</summary>
public sealed class ReadinessTests
{
    static readonly TimeoutException Gone = new();

    [Fact]
    public async Task All_who_ask_at_once_wait_for_one_question()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var all = Enumerable.Range(0, 100).Select(_ => ready.AskAsync()).ToList();
        database.Answer();
        Assert.All(await Task.WhenAll(all), Assert.True);
        Assert.Equal(1, database.Questions);
    }

    [Fact]
    public async Task A_yes_is_kept_five_seconds()
    {
        var database = new Asked();
        var ready = database.Readiness();
        Assert.True(await database.AnswerTo(ready.AskAsync()));
        database.Clock.Go(4);
        Assert.True(await Kept(ready));
        Assert.Equal(1, database.Questions);

        database.Clock.Go(1);
        Assert.False(await database.AnswerTo(ready.AskAsync(), Gone));
        Assert.Equal(2, database.Questions);
    }

    [Fact]
    public async Task A_no_is_kept_two_seconds_and_said_once()
    {
        var database = new Asked();
        var ready = database.Readiness();
        Assert.False(await database.AnswerTo(ready.AskAsync(), Gone));
        database.Clock.Go(1);
        Assert.False(await Kept(ready));
        Assert.Equal((1, 1), (database.Questions, database.Said.Count));

        database.Clock.Go(1);
        Assert.True(await database.AnswerTo(ready.AskAsync()));
        Assert.Equal((2, 1), (database.Questions, database.Said.Count));
    }

    [Fact]
    public async Task The_age_of_an_answer_counts_from_when_it_came()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var first = ready.AskAsync();
        database.Clock.Go(4);
        var second = ready.AskAsync();
        database.Answer();
        Assert.True(await first);
        Assert.True(await second);
        database.Clock.Go(4);
        Assert.True(await Kept(ready));
        Assert.Equal(1, database.Questions);
    }

    [Fact]
    public async Task One_who_gives_up_takes_nothing_from_the_others()
    {
        var database = new Asked();
        var ready = database.Readiness();
        using var gaveUp = new CancellationTokenSource();
        var leaving = ready.AskAsync().WaitAsync(gaveUp.Token);
        var staying = ready.AskAsync();
        await gaveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.False(staying.IsCompleted);
        database.Answer();
        Assert.True(await staying);
        Assert.True(await Kept(ready));
        Assert.Equal(1, database.Questions);
    }

    [Fact]
    public async Task What_is_not_trouble_with_the_database_reaches_all_who_wait_and_is_not_kept()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var first = ready.AskAsync();
        var second = ready.AskAsync();
        database.Answer(new InvalidOperationException("broken"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.True(await database.AnswerTo(ready.AskAsync()));
        Assert.Equal(2, database.Questions);
        Assert.Empty(database.Said);
    }

    [Fact]
    public async Task A_question_without_an_answer_is_a_no_after_five_seconds_and_cancelled_after_twelve()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var all = Enumerable.Range(0, 100).Select(_ => ready.AskAsync()).ToList();
        database.Clock.Go(4);
        Assert.DoesNotContain(all, one => one.IsCompleted);

        database.Clock.Go(1);
        Assert.All(await Task.WhenAll(all).WaitAsync(Patience), Assert.False);
        Assert.False(database.Given.IsCancellationRequested);

        // Who comes meanwhile waits for the same question.
        database.Clock.Go(3);
        var joining = ready.AskAsync();
        database.Clock.Go(3);
        Assert.False(joining.IsCompleted);
        database.Clock.Go(1);
        Assert.False(await joining.WaitAsync(Patience));
        Assert.True(database.Given.IsCancellationRequested || await Cancelled(database.Given), "the question was not cancelled");
        Assert.Equal(1, database.Questions);
        Assert.IsType<TimeoutException>(Assert.Single(database.Said));

        // The no is kept like any other, and then, once the first question has ended, the database is asked again.
        database.Asks[0].SetCanceled();
        database.Clock.Go(1);
        Assert.False(await Kept(ready));
        database.LeaveUnanswered();
        database.Clock.Go(1);
        var again = await NextQuestion(database, ready);
        Assert.Equal(2, database.Questions);
        database.Asks[1].SetResult();
        Assert.True(await again.WaitAsync(Patience));
    }

    [Fact]
    public async Task A_first_question_that_takes_eight_seconds_makes_the_next_one_ready()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var first = ready.AskAsync();
        database.Clock.Go(5);
        Assert.False(await first.WaitAsync(Patience));

        database.Clock.Go(3);
        Assert.False(database.Given.IsCancellationRequested, "a slow start is cancelled before it can finish");
        database.Answer();
        Assert.True(await ready.AskAsync().WaitAsync(Patience));
        Assert.Equal((1, 1), (database.Questions, database.Said.Count));
    }

    [Fact]
    public async Task While_a_cancelled_question_is_still_ending_it_is_a_no_and_no_other_is_asked()
    {
        var database = new Asked();
        var ready = database.Readiness();
        await CancelledWithoutAnswer(database, ready);

        database.LeaveUnanswered();
        database.Clock.Go(3);
        Assert.False(await Kept(ready));
        Assert.Equal(1, database.Questions);

        // It has ended, so the next one is asked.
        database.Asks[0].SetCanceled();
        var next = await NextQuestion(database, ready);
        database.Answer();
        Assert.True(await next.WaitAsync(Patience));
    }

    [Fact]
    public async Task A_cancelled_question_that_does_not_end_is_said_once()
    {
        var database = new Asked();
        var ready = database.Readiness();
        await CancelledWithoutAnswer(database, ready);

        await Until(() =>
        {
            database.Clock.Go();
            return database.Said.Count > 1;
        });
        for (var i = 0; i < 5; i++)
        {
            database.Clock.Go(60);
            Assert.False(await Kept(ready));
        }

        await Task.Delay(100);
        Assert.Equal((1, 2), (database.Questions, database.Said.Count));
        Assert.Contains("has not ended", database.Said[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_late_yes_does_not_take_the_place_of_the_no()
    {
        var database = new Asked();
        var ready = database.Readiness();
        await CancelledWithoutAnswer(database, ready);

        database.Asks[0].SetResult();
        await Task.Delay(100);
        Assert.False(await Kept(ready));
        Assert.Equal((1, 1), (database.Questions, database.Said.Count));
    }

    [Fact]
    public async Task A_failure_that_comes_after_the_no_is_said_once()
    {
        var database = new Asked();
        var ready = database.Readiness();
        var first = ready.AskAsync();
        database.Clock.Go(5);
        Assert.False(await first.WaitAsync(Patience));

        var late = new InvalidOperationException("late");
        database.Asks[0].SetException(late);
        await Until(() => database.Said.Count > 1);
        await Task.Delay(100);
        Assert.Equal(2, database.Said.Count);
        Assert.Same(late, database.Said[1]);
    }

    /// <summary>A question that has had its five seconds, and then the rest of its time, without ending.</summary>
    static async Task CancelledWithoutAnswer(Asked database, Platform.Api.Readiness ready)
    {
        var first = ready.AskAsync();
        database.Clock.Go(5);
        Assert.False(await first.WaitAsync(Patience));
        database.Clock.Go(3);
        var joining = ready.AskAsync();
        database.Clock.Go(4);
        Assert.False(await joining.WaitAsync(Patience));
        Assert.True(database.Given.IsCancellationRequested || await Cancelled(database.Given), "the question was not cancelled");
    }

    [Fact]
    public async Task A_failure_that_comes_while_the_no_is_said_is_said_too()
    {
        var clock = new TimerClock();
        var work = new TaskCompletionSource();
        var late = new InvalidOperationException("late");
        var said = new List<Exception>();
        var ready = new Platform.Api.Readiness(
            _ => work.Task,
            problem =>
            {
                said.Add(problem);
                // It fails at the very moment when the no is said.
                work.TrySetException(late);
            },
            clock);
        var first = ready.AskAsync();
        clock.Go(5);
        Assert.False(await first.WaitAsync(Patience));
        await Until(() => said.Count > 1);
        Assert.Same(late, said[1]);
    }

    [Fact]
    public async Task A_question_to_a_database_that_sends_without_end_is_cancelled_and_gives_its_connection_back()
    {
        // In place of the database: it signs anybody in, and to a question it sends a notice that never ends, byte by byte.
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        using var stop = new CancellationTokenSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = SendWithoutEnd(database, asked, stop.Token);
        var clock = new TimerClock();
        var port = ((IPEndPoint)database.LocalEndpoint).Port;
        await using var source = Database.OpenWithPassword(
            $"Host=127.0.0.1;Port={port};Username=nobody;Password=nothing;SSL Mode=Disable;GSS Encryption Mode=Disable;Server Compatibility Mode=NoTypeLoading;Maximum Pool Size=1", "api");
        try
        {
            var ready = new Platform.Api.Readiness(new Inbox(source).AskAsync, _ => { }, clock);
            var answer = ready.AskAsync();
            await asked.Task.WaitAsync(Patience);
            clock.Go(5);
            Assert.False(await answer.WaitAsync(Patience));
            clock.Go(7);

            // The pool has one place, so this opens only when the question has let go of it.
            await using var connection = await source.OpenConnectionAsync().AsTask().WaitAsync(Patience);
        }
        finally
        {
            await stop.CancelAsync();
            database.Stop();
            await serving;
        }
    }

    static async Task SendWithoutEnd(TcpListener database, TaskCompletionSource asked, CancellationToken stop)
    {
        var all = new List<Task>();
        try
        {
            while (true)
                all.Add(Serve(await database.AcceptTcpClientAsync(stop)));
        }
        catch (Exception problem) when (problem is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        await Task.WhenAll(all);

        async Task Serve(TcpClient one)
        {
            using var _ = one;
            try
            {
                var stream = one.GetStream();
                var heard = new byte[4096];
                await stream.ReadAtLeastAsync(heard, 1, cancellationToken: stop);
                // Signed in, the key for cancelling, ready for a question.
                await stream.WriteAsync(new byte[] { (byte)'R', 0, 0, 0, 8, 0, 0, 0, 0, (byte)'K', 0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1 }, stop);
                foreach (var setting in (string[])["server_version\017.0", "client_encoding\0UTF8", "standard_conforming_strings\0on", "integer_datetimes\0on", "TimeZone\0UTC"])
                {
                    var text = Encoding.ASCII.GetBytes(setting + '\0');
                    await stream.WriteAsync(new byte[] { (byte)'S', 0, 0, 0, (byte)(4 + text.Length) }, stop);
                    await stream.WriteAsync(text, stop);
                }

                await stream.WriteAsync(new byte[] { (byte)'Z', 0, 0, 0, 5, (byte)'I' }, stop);
                if (await stream.ReadAsync(heard, stop) == 0)
                    return;
                asked.TrySetResult();
                await stream.WriteAsync(new byte[] { (byte)'N', 0, 0, 3, 0 }, stop);
                while (true)
                {
                    await Task.Delay(200, stop);
                    await stream.WriteAsync(new byte[] { (byte)'S' }, stop);
                }
            }
            catch (Exception problem) when (problem is OperationCanceledException or IOException)
            {
            }
        }
    }

    static async Task<bool> Cancelled(CancellationToken token)
    {
        try
        {
            await Task.Delay(Patience, token);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    static async Task Until(Func<bool> so)
    {
        for (var i = 0; i < 1000 && !so(); i++)
            await Task.Delay(10);
        Assert.True(so());
    }

    /// <summary>Asks until the database is asked again, which is soon after the question before has ended.</summary>
    static async Task<Task<bool>> NextQuestion(Asked database, Platform.Api.Readiness ready)
    {
        var before = database.Questions;
        Task<bool>? asking = null;
        await Until(() =>
        {
            asking = ready.AskAsync();
            return database.Questions > before;
        });
        return asking!;
    }

    /// <summary>For what has to come at once: a test that waits in vain fails and does not hang.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The answer that is there without a new question. A test that waited for a new one would hang.</summary>
    static Task<bool> Kept(Platform.Api.Readiness ready)
    {
        var answer = ready.AskAsync();
        Assert.True(answer.IsCompleted, "it asks the database again");
        return answer;
    }

    /// <summary>A clock that stands until the test moves it, and then rings what is due.</summary>
    sealed class TimerClock : TimeProvider
    {
        readonly List<Ringing> _timers = [];
        long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _now);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Ringing(this, () => callback(state));
            timer.Change(dueTime, period);
            return timer;
        }

        public void Go(int seconds = 1)
        {
            List<Ringing> due;
            lock (_timers)
            {
                _now += TimeSpan.FromSeconds(seconds).Ticks;
                due = _timers.Where(timer => timer.Due <= _now).ToList();
                _timers.RemoveAll(due.Contains);
            }

            due.ForEach(timer => timer.Ring());
        }

        sealed class Ringing(TimerClock clock, Action ring) : ITimer
        {
            public long Due { get; private set; }

            public Action Ring { get; } = ring;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._timers)
                {
                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock._now + dueTime.Ticks;
                        clock._timers.Add(this);
                    }
                }

                return true;
            }

            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A database that answers when the test says so.</summary>
    sealed class Asked
    {
        TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimerClock Clock { get; } = new();

        public int Questions { get; private set; }

        public List<Exception> Said { get; } = [];

        /// <summary>What answers each question, in the order they were asked.</summary>
        public List<TaskCompletionSource> Asks { get; } = [];

        /// <summary>What the last question was given to hear that it is over.</summary>
        public CancellationToken Given { get; private set; }

        public Platform.Api.Readiness Readiness() => new(
            cancel =>
            {
                Given = cancel;
                Questions++;
                // Whoever asks again before the answer gets the same one, so that a mistake fails a test and does not hang it.
                if (_answer.Task.IsCompleted)
                    _answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Asks.Add(_answer);
                return _answer.Task;
            },
            Said.Add, Clock);

        /// <summary>The next question gets an answer of its own, although this one has none yet.</summary>
        public void LeaveUnanswered() => _answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Answer(Exception? problem = null)
        {
            if (problem is null)
                _answer.SetResult();
            else
                _answer.SetException(problem);
        }

        public Task<bool> AnswerTo(Task<bool> asking, Exception? problem = null)
        {
            Answer(problem);
            return asking;
        }
    }

    [Fact]
    public async Task Many_who_ask_the_api_make_one_connection_until_the_answer_is_old()
    {
        // In place of the database: it counts who comes, reads their first words, and hangs up.
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        var came = 0;
        var hangingUp = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var one = await database.AcceptTcpClientAsync();
                    Interlocked.Increment(ref came);
                    await one.GetStream().ReadExactlyAsync(new byte[8]);
                }
            }
            catch (Exception problem) when (problem is SocketException or ObjectDisposedException or InvalidOperationException)
            {
            }
        });

        var feeds = Path.Combine(Path.GetTempPath(), $"feeds-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(feeds, $$"""{"feeds":[{"name":"north-web","shop":"north","secrets":["{{Sender.Written(Sender.NewSecret())}}"]}]}""");
        try
        {
            var clock = new TimerClock();
            var port = ((IPEndPoint)database.LocalEndpoint).Port;
            await using var app = Platform.Api.Api.Build(
                [$"--PLATFORM_DATABASE=Host=127.0.0.1;Port={port};Username=nobody;Password=nothing;SSL Mode=Disable;GSS Encryption Mode=Disable", "--PLATFORM_DATABASE_SIGN_IN=password", $"--PLATFORM_FEEDS={feeds}", "--urls=http://127.0.0.1:0"], clock);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var client = new HttpClient();
            async Task<HttpStatusCode> Ready()
            {
                using var answer = await client.GetAsync(new Uri(address, "/health/ready"));
                return answer.StatusCode;
            }

            var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Ready()));
            Assert.All(all, status => Assert.Equal(HttpStatusCode.ServiceUnavailable, status));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Ready());
            Assert.Equal(1, Volatile.Read(ref came));

            clock.Go(2);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Ready());
            Assert.Equal(2, Volatile.Read(ref came));
        }
        finally
        {
            File.Delete(feeds);
            database.Stop();
            await hangingUp;
        }
    }
}
