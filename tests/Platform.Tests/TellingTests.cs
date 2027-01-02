using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Core;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>What a receiver reads, and when it is tried again. Rows 1 and 5 of docs/contract-telling.md.</summary>
public sealed class TellingTests
{
    static Order Order(string? insteadOf = null) => new("N-1", "BOX-S", 3, 100, DateTimeOffset.UnixEpoch, insteadOf);

    static string Body(Verdict verdict, string? insteadOf = null) => Encoding.UTF8.GetString(Outbox.Body("north", "north-web", Order(insteadOf), verdict));

    [Fact]
    public void A_telling_says_the_verdict_of_the_order()
    {
        Assert.Equal("""{"type":"order.decided","shop":"north","feed":"north-web","order":"N-1","verdict":"accepted"}""", Body(new Verdict(Verdict.Accepted, null)));
        Assert.Equal("""{"type":"order.decided","shop":"north","feed":"north-web","order":"N-1","verdict":"sold_out"}""", Body(new Verdict(Verdict.SoldOut, null)));
        Assert.Equal("""{"type":"order.decided","shop":"north","feed":"north-web","order":"N-1","verdict":"not_enough","offered":2,"instead_of":"N-0"}""", Body(new Verdict(Verdict.NotEnough, 2), "N-0"));
    }

    [Fact]
    public void The_longest_telling_fits_into_the_table()
    {
        var code = new string('A', 40);
        var order = new Order(code, code, 999, 1, DateTimeOffset.UnixEpoch, code);
        Assert.InRange(Outbox.Body(code, code, order, new Verdict(Verdict.NotEnough, 998)).Length, 1, 2048);
    }

    [Fact]
    public void Eight_tries_take_more_than_half_a_day_and_no_wait_is_over_six_hours()
    {
        var settings = new WorkerSettings();
        var waits = Enumerable.Range(1, settings.TellAttempts - 1).Select(settings.TellDelayAfter).ToList();
        Assert.Equal(8, settings.TellAttempts);
        Assert.Equal(TimeSpan.FromSeconds(30), waits[0]);
        Assert.Equal(waits.Order(), waits);
        Assert.Equal(TimeSpan.FromHours(6), waits.Max());
        Assert.InRange(waits.Sum(wait => wait.TotalHours), 12, 24);
    }

    [Fact]
    public void A_sender_keeps_its_telling_for_longer_than_a_try_may_take()
    {
        var settings = new WorkerSettings();
        Assert.Equal(TimeSpan.FromSeconds(10), settings.TellTimeout);
        Assert.True(settings.TellLease >= settings.TellTimeout * 2);
    }

    static WorkerSettings Read(string name, string value) => WorkerSettings.Read(new ConfigurationBuilder().AddInMemoryCollection([new(name, value)]).Build());

    [Fact]
    public void The_settings_of_telling_are_read()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(700), Read("PLATFORM_TELL_TIMEOUT_MS", "700").TellTimeout);
        Assert.Equal(3, Read("PLATFORM_TELL_ATTEMPTS", "3").TellAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(40), Read("PLATFORM_TELL_FIRST_DELAY_MS", "40").TellFirstDelay);
    }

    [Theory]
    [InlineData("10001")]
    [InlineData("0")]
    [InlineData("soon")]
    public void A_try_may_not_take_longer_than_ten_seconds(string value) => Assert.Throws<InvalidOperationException>(() => Read("PLATFORM_TELL_TIMEOUT_MS", value));

    [Fact]
    public void A_telling_without_a_receiver_waits_as_long_as_all_the_tries_of_another()
    {
        var settings = new WorkerSettings();
        Assert.Equal(TimeSpan.FromTicks(Enumerable.Range(1, settings.TellAttempts - 1).Sum(attempt => settings.TellDelayAfter(attempt).Ticks)), settings.TellPatience);
        Assert.InRange(settings.TellPatience.TotalHours, 14, 16);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.TellLook);
    }

    [Fact]
    public void Even_with_one_try_nothing_is_set_aside_before_another_worker_could_have_sent_it()
    {
        var settings = new WorkerSettings { TellAttempts = 1 };
        Assert.Equal(settings.TellLease + settings.TellLook, settings.TellPatience);
    }

    sealed class Said<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));
    }

    sealed class Hands : TimeProvider
    {
        public long Ticks { get; set; } = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Ticks;

        public void Move(TimeSpan by) => Ticks += by.Ticks;
    }

    [Fact]
    public async Task A_yes_to_whether_tellings_can_be_written_is_asked_again_after_a_while_and_at_once_after_a_doubt()
    {
        var (asked, answer, time, said) = (0, (string?)null, new Hands(), new Said<Teller>());
        var settings = new WorkerSettings();
        using var courier = new Courier(TimeSpan.FromSeconds(1), thisMachine: false);
        var teller = new Teller(null!, courier, null!, settings, said)
        {
            Clock = time,
            Ask = () =>
            {
                asked++;
                return Task.FromResult(answer);
            },
        };
        Assert.True(await teller.ReadyAsync());
        Assert.True(await teller.ReadyAsync());
        Assert.Equal(1, asked);

        // The right is taken back. Seen at the next look.
        answer = "42501";
        time.Move(settings.TellLook);
        Assert.False(await teller.ReadyAsync());
        Assert.Equal(2, asked);
        // A no is asked again after a short while, and given again it is said again only after the long one.
        time.Move(settings.TroubleDelay);
        Assert.False(await teller.ReadyAsync());
        Assert.Equal(3, asked);
        Assert.Single(said.Lines);

        answer = null;
        time.Move(settings.TroubleDelay);
        Assert.True(await teller.ReadyAsync());
        time.Move(settings.TellLook);
        Assert.True(await teller.ReadyAsync());
        Assert.Equal(1, said.Lines.Count(line => line == "tellings can be written now"));

        // After an error that says something is missing, it is asked at once.
        answer = "42P01";
        teller.Doubt();
        Assert.False(await teller.ReadyAsync());
        Assert.Equal(6, asked);
    }

    [Fact]
    public async Task A_look_that_fails_for_a_while_is_said_once_and_once_when_it_works_again()
    {
        var (looks, said) = (0, new Said<EventWorker>());
        var settings = new WorkerSettings { TellLook = TimeSpan.FromMilliseconds(10), TroubleDelay = TimeSpan.FromMilliseconds(10) };
        var watch = new TellingWatch(null!, null, settings, new Said<TellingWatch>())
        {
            Look = _ => ++looks is >= 2 and <= 5 ? Task.FromException(new NpgsqlException("away")) : Task.CompletedTask,
        };
        using var worker = new EventWorker(null!, null!, new Ledger(), settings, said, watch: watch) { Work = _ => Task.FromResult(false) };
        await worker.StartAsync(CancellationToken.None);
        var end = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref looks) < 9 && DateTime.UtcNow < end)
            await Task.Delay(10);
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["the look at the tellings failed", "the look at the tellings works again"], said.Lines);
    }
}
