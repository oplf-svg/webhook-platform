using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Core;
using static Platform.Data.Log;

namespace Platform.Data;

/// <summary>
/// Sends what is to be told, at least once. Each receiver has a loop of its own in the worker, so one that is slow or away
/// holds up only itself. No connection to the database and no transaction is held while a receiver is asked.
/// </summary>
public sealed partial class Teller(Outbox outbox, Courier courier, Receivers receivers, WorkerSettings settings, ILogger<Teller> log)
{
    public IReadOnlyCollection<string> Feeds => receivers.Feeds;

    readonly Lock _lock = new();
    Task<bool>? _ready;
    long _asked;
    long _said;

    /// <summary>What the database is asked, and the time. The tests put their own here.</summary>
    internal Func<Task<string?>>? Ask { get; init; }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Whether an error says that a table, a column or a right is not there.</summary>
    internal static bool SaysMissing(PostgresException problem) =>
        problem.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InsufficientPrivilege;

    /// <summary>
    /// Whether tellings can be written and sent. While it is no, no event is to be taken: an order that is decided could not be
    /// told. A no is asked again after a short while. A yes is asked again now and then, because a right can be taken back, by
    /// an older image that makes the roles for instance.
    /// </summary>
    public Task<bool> ReadyAsync()
    {
        lock (_lock)
        {
            if (_ready is null || _ready.IsFaulted
                || _ready is { IsCompletedSuccessfully: true } && Clock.GetElapsedTime(_asked) >= (_ready.Result ? settings.TellLook : settings.TroubleDelay))
                _ready = AskAsync();
            return _ready;
        }
    }

    /// <summary>After an error that says something is missing: the next question goes to the database.</summary>
    public void Doubt()
    {
        lock (_lock)
        {
            if (_ready is { IsCompleted: true })
                _ready = null;
        }
    }

    async Task<bool> AskAsync()
    {
        _asked = Clock.GetTimestamp();
        var why = await (Ask ?? outbox.WhyNotReadyAsync)();
        if (why is null)
        {
            if (_said != 0)
                CanTellNow(log);
            _said = 0;
            return true;
        }

        if (_said == 0 || Clock.GetElapsedTime(_said) >= settings.TellLook)
        {
            CannotTell(log, why);
            _said = Clock.GetTimestamp();
        }

        return false;
    }

    /// <summary>With the setting PLATFORM_RECEIVERS, and null without it: then nothing of the telling is there.</summary>
    public static Teller? For(Receivers? receivers, NpgsqlDataSource source, WorkerSettings settings, ILogger<Teller> log)
    {
        if (receivers is null)
            return null;
        var outbox = new Outbox(source);
        outbox.ReadyToTell();
        Telling(log, string.Join(", ", receivers.Feeds.Order(StringComparer.Ordinal)));
        return new Teller(outbox, new Courier(settings.TellTimeout, receivers.AllowsThisMachine), receivers, settings, log);
    }

    /// <summary>Sends one telling of the feed. Returns false if none was due.</summary>
    public async Task<bool> TellOnceAsync(string feed)
    {
        if (!await ReadyAsync())
            return false;
        try
        {
            return await SendOneAsync(feed);
        }
        catch (PostgresException problem) when (SaysMissing(problem))
        {
            // Asked at once. If all is there after all, this is something else, and must not pass in silence.
            Doubt();
            if (await ReadyAsync())
                throw;
            return false;
        }
    }

    async Task<bool> SendOneAsync(string feed)
    {
        foreach (var aside in await outbox.SetAsideAsync(feed, settings.TellAttempts))
            NotToBeTold(log, aside.Feed, aside.EventId, aside.Attempts, aside.Reason);

        var telling = await outbox.TakeAsync(feed, settings.TellLease, settings.TellAttempts);
        if (telling is null)
            return false;
        Fault.At("teller.after_take");
        var why = await courier.SendAsync(receivers.Of(feed), telling.Id, telling.Body);
        Fault.At("teller.after_send");
        if (why is null)
        {
            if (await outbox.ToldAsync(telling))
                Told(log, feed, telling.EventId, telling.Attempt);
            else
                TellingLost(log, feed, telling.EventId, telling.Attempt);
            Fault.At("teller.after_mark");
        }
        else
        {
            var state = await outbox.AgainAsync(telling, why, settings.TellDelayAfter(telling.Attempt), settings.TellAttempts);
            Fault.At("teller.after_again");
            if (state == "aside")
                NotToBeTold(log, feed, telling.EventId, telling.Attempt, why);
            else if (state is null)
                TellingLost(log, feed, telling.EventId, telling.Attempt);
            else
                NotTold(log, feed, telling.EventId, telling.Attempt, why);
        }

        return true;
    }
}
