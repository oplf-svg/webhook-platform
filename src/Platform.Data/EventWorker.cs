using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Core;
using static Platform.Data.Log;

namespace Platform.Data;

/// <summary>Takes events from the inbox and makes their effect, each exactly once.</summary>
public sealed partial class EventWorker(NpgsqlDataSource source, Inbox inbox, Ledger ledger, WorkerSettings settings, ILogger<EventWorker> log, TimeProvider? clock = null, Teller? teller = null, TellingWatch? watch = null) : BackgroundService
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // One for all loops.
    readonly Outage _outage = new(log, clock ?? TimeProvider.System, settings.Loops + (teller?.Feeds.Count ?? 0));
    readonly Stuck _stuck = new(log);

    /// <summary>What a loop does between two waits, instead of <see cref="WorkOnceAsync"/>. For the tests.</summary>
    internal Func<bool, Task<bool>>? Work { get; init; }

    /// <summary>How many events are remembered as having met trouble. For the tests.</summary>
    internal int Remembered => _stuck.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        // Only the first loop takes events whose last claim ended without a word, so it takes them one at a time. One of
        // them may be what killed the worker, and the others were only there. They must not go down with it again.
        var work = Enumerable.Range(0, settings.Loops).Select(number => LoopAsync(() => (Work ?? WorkOnceAsync)(number == 0), stop));
        // One loop for each receiver, beside those that work: a receiver that hangs holds up its own tellings and nothing else.
        var tell = teller?.Feeds.Select(feed => LoopAsync(() => teller.TellOnceAsync(feed), stop)) ?? [];
        // Not in the count of the loops that an outage speaks of: a look is not work.
        Task[] look = watch is null ? [] : [WatchAsync(watch, stop.Token)];
        await Task.WhenAll([.. work, .. tell, .. look]);
    }

    /// <summary>Looks now and then for what would wait in silence. Nothing that goes wrong here ends the worker.</summary>
    async Task WatchAsync(TellingWatch look, CancellationToken ending)
    {
        look.Start();
        var first = true;
        var failing = false;
        while (!ending.IsCancellationRequested)
        {
            var wait = settings.TellLook;
            try
            {
                if (teller is null || await teller.ReadyAsync())
                {
                    await look.LookOnceAsync(setAside: !first);
                    first = false;
                    if (failing)
                        LookWorks(log);
                    failing = false;
                }
                else
                    wait = settings.TroubleDelay;
            }
            catch (Exception problem) when (Trouble.Is(problem))
            {
                // Said once, and again only when it has worked in between. It asks again soon.
                if (!failing)
                    LookFailed(log, problem);
                failing = true;
                wait = settings.TroubleDelay;
            }
#pragma warning disable CA1031 // A worker without receivers must not end because of a look.
            catch (Exception problem)
#pragma warning restore CA1031
            {
                LookFailed(log, problem);
                failing = true;
            }

            await Task.Delay(wait, _clock, ending).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    async Task LoopAsync(Func<Task<bool>> once, CancellationTokenSource stop)
    {
        try
        {
            // How many tries of this loop in a row found the database away.
            var failed = 0;
            var loop = new object();
            // Asked to stop, a loop finishes the event it has and takes no other one.
            while (!stop.IsCancellationRequested)
            {
                var before = _outage.Before();
                TimeSpan wait;
                try
                {
                    var worked = await once();
                    failed = 0;
                    _outage.GotThrough(loop);
                    if (worked)
                        continue;
                    wait = settings.Pause;
                }
                catch (Exception problem) when (Trouble.Is(problem))
                {
                    // Nothing is lost: what was claimed comes back by itself when its time is over.
                    _outage.Failed(loop, before, failed == 0, problem);
                    wait = settings.DelayWhileAway(++failed);
                }

                await Task.Delay(wait, _clock, stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
        finally
        {
            // A loop that breaks takes the others with it. The process ends and says so, instead of going on with less.
            await stop.CancelAsync();
        }
    }

    /// <summary>Works on one event. Returns false if there was none.</summary>
    public async Task<bool> WorkOnceAsync(bool careful)
    {
        // With receivers and no way to write what they are to hear, no event is taken and no try is counted.
        if (teller is not null && !await teller.ReadyAsync())
            return false;

        if (careful)
        {
            foreach (var aside in await inbox.SetAsideAsync(settings.MaxAttempts))
                SetAside(log, aside.Feed, aside.EventId, aside.Attempts, aside.Reason);
        }

        var claim = await inbox.ClaimAsync(settings.Lease, settings.MaxAttempts, onlyWaiting: !careful);
        if (claim is null)
            return false;

        var troubled = _stuck.Take(claim.Feed, claim.EventId);
        Fault.At("worker.after_claim");
        try
        {
            var (kept, verdict) = await HandleAsync(claim);
            if (!kept)
                Lost(log, claim.Feed, claim.EventId, claim.Attempt);
            else if (verdict is null)
                Done(log, claim.Feed, claim.EventId, claim.Attempt);
            else
                Decided(log, claim.Feed, claim.EventId, claim.Attempt, verdict.Says);
        }
        catch (Exception problem) when (problem is UnreadableException or UndecidableException)
        {
            await GiveBackAsync(claim, problem.Message, TimeSpan.Zero, forGood: true);
        }
        catch (PostgresException problem) when (problem is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: Ledger.SafetyNet })
        {
            await GiveBackAsync(claim, "the order is already there", TimeSpan.Zero, forGood: true);
        }
        catch (Exception problem) when (Trouble.Is(problem))
        {
            Failed(log, claim.Feed, claim.EventId, claim.Attempt, problem);
            await GiveBackAsync(claim, $"trouble with the database{Code(problem)}", settings.DelayAfterTrouble(_stuck.Again(claim.Feed, claim.EventId, troubled)), forGood: false, counts: false);
        }
        catch (PostgresException problem) when (teller is not null && Teller.SaysMissing(problem))
        {
            // Asked at once: if the tellings cannot be written, that is not the event's fault and costs it no try.
            teller.Doubt();
            if (await teller.ReadyAsync())
                await StepFailedAsync(claim, problem);
            else
                await GiveBackAsync(claim, $"tellings cannot be written{Code(problem)}", settings.TroubleDelay, counts: false, forGood: false);
        }
        catch (Exception problem)
        {
            await StepFailedAsync(claim, problem);
        }

        return true;
    }

    async Task StepFailedAsync(Claim claim, Exception problem)
    {
        Failed(log, claim.Feed, claim.EventId, claim.Attempt, problem);
        await GiveBackAsync(claim, $"a step failed{Code(problem)}", settings.DelayAfter(claim.Attempt), forGood: false);
    }

    /// <summary>
    /// The mark and the effect, in one transaction. Not kept means that the claim was lost, and then nothing happened. Only an
    /// order has a verdict.
    /// </summary>
    async Task<(bool Kept, Verdict? Verdict)> HandleAsync(Claim claim)
    {
        var order = Read(claim);
        if (order is Order placed)
            Fault.At($"worker.read.{placed.Sku}");
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The mark comes first. It fails for whoever lost the claim, and it keeps the row until the end of the transaction.
        if (!await inbox.FinishAsync(claim, connection, transaction))
            return (false, null);
        Fault.At("worker.after_mark");
        var verdict = await ledger.ApplyAsync(claim, order, connection, transaction);
        Fault.At("worker.after_effect");
        // What is told is written together with what it tells: both happen, or neither.
        if (verdict is not null)
            await ledger.TellAsync(claim, (Order)order, verdict, connection, transaction);
        Fault.At("worker.after_tell");
        await transaction.CommitAsync();
        Fault.At("worker.after_commit");
        return (true, verdict);
    }

    /// <summary>
    /// An order, or what GitHub says of a run. Which of the two comes from the name of the feed, which only a feed that GitHub
    /// signs may have: so a shop cannot make a run, and GitHub cannot make an order, whatever their bodies say.
    /// </summary>
    static IEvent Read(Claim claim) =>
        claim.Feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal) ? (IEvent?)Run.Read(claim.Body, DateTimeOffset.UtcNow) ?? new Ping() : Order.Read(claim.Body);

    async Task GiveBackAsync(Claim claim, string reason, TimeSpan delay, bool forGood, bool counts = true)
    {
        var state = await inbox.GiveBackAsync(claim, reason, delay, forGood, counts, settings.MaxAttempts);
        // No longer ours: done, or with another. There is nothing to remember then.
        if (state is null)
            _stuck.Take(claim.Feed, claim.EventId);
        GivenBack(log, state == "aside" ? LogLevel.Error : LogLevel.Warning, claim.Feed, claim.EventId, claim.Attempt, state ?? "no longer ours", reason);
    }

    static string Code(Exception problem) => problem is PostgresException { SqlState: var code } ? $": {code}" : "";
}
