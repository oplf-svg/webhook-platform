using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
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
        database.Clock.Go(60);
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

    /// <summary>The answer that is there without a new question. A test that waited for a new one would hang.</summary>
    static Task<bool> Kept(Platform.Api.Readiness ready)
    {
        var answer = ready.AskAsync();
        Assert.True(answer.IsCompleted, "it asks the database again");
        return answer;
    }

    /// <summary>A database that answers when the test says so.</summary>
    sealed class Asked
    {
        TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HandClock Clock { get; } = new();

        public int Questions { get; private set; }

        public List<Exception> Said { get; } = [];

        public Platform.Api.Readiness Readiness() => new(
            () =>
            {
                Questions++;
                // Whoever asks again before the answer gets the same one, so that a mistake fails a test and does not hang it.
                if (_answer.Task.IsCompleted)
                    _answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _answer.Task;
            },
            Said.Add, Clock);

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
            var clock = new HandClock();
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
