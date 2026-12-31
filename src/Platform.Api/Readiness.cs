using Npgsql;

namespace Platform.Api;

/// <summary>
/// Whether the database answers, for /health/ready. All who ask while a question is open wait for that one, and its answer is
/// kept for a moment. The longest time until a lost database is noticed grows by no more than that moment. Nobody waits long:
/// a question without an answer in time is a no to them, and goes on for a while. Then it is cancelled, and no other is asked
/// before it has ended.
/// </summary>
public sealed class Readiness(Func<CancellationToken, Task> ask, Action<Exception> notReady, TimeProvider clock)
{
    static readonly TimeSpan Yes = TimeSpan.FromSeconds(5);

    // Shorter, so that a database that is back is soon noticed.
    static readonly TimeSpan No = TimeSpan.FromSeconds(2);

    // Longer than the three seconds that are too few for a sign-in to Azure (Database.cs).
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    // After the 10 seconds that an open may take (Database.cs), so that a slow first one can finish and be used by the next.
    static readonly TimeSpan Given = TimeSpan.FromSeconds(12);

    readonly Lock _lock = new();
    // The question that is on its way or was answered last.
    Task<(bool Ready, long At)>? _current;
    // The work of a question that was cancelled, until it has ended.
    Task? _ending;

    public async Task<bool> AskAsync()
    {
        Task<(bool Ready, long At)> question;
        lock (_lock)
        {
            // What ended without an answer is not kept: the next one asks again.
            if (_current is null || (_current.IsCompleted && (!_current.IsCompletedSuccessfully || clock.GetElapsedTime(_current.Result.At) >= (_current.Result.Ready ? Yes : No))))
            {
                if (_ending is { IsCompleted: false })
                    return false;

                _current = QuestionAsync();
            }

            question = _current;
        }

        try
        {
            return (await question.WaitAsync(Longest, clock)).Ready;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // It belongs to nobody who waits, so none of them can cancel it for the others. Only Given does, without waiting for the
    // cancelling to be over.
    async Task<(bool Ready, long At)> QuestionAsync()
    {
        var over = new CancellationTokenSource();
        Task? work = null;
        var said = false;
        try
        {
            work = ask(over.Token);
            var given = work.WaitAsync(Given, clock);
            try
            {
                await given.WaitAsync(Longest, clock);
            }
            catch (TimeoutException) when (!given.IsCompleted)
            {
                notReady(new TimeoutException($"The database has not answered after {Longest.TotalSeconds} seconds."));
                said = true;
                await given;
            }

            return (true, clock.GetTimestamp());
        }
        // What fails after the callers have had their no reaches none of them, so it is a no here whatever it is.
        catch (Exception problem) when (said || problem is NpgsqlException or TimeoutException)
        {
            // Said once for each question, not for each one who asked. The work's own failure is said also after that.
            var own = work is not null && ReferenceEquals(problem, work.Exception?.InnerException);
            if (own || !said)
                notReady(problem);
            // Unless it failed by itself, the work has not ended, or has more to tell.
            if (work is not null && !own)
                _ending = EndAsync(work, over);
            return (false, clock.GetTimestamp());
        }
    }

    // What fails after the no is said too, also if cancelling is what made it fail.
    async Task EndAsync(Task work, CancellationTokenSource over)
    {
        var cancelling = over.CancelAsync();
        var ended = Task.WhenAll(work, cancelling);
        await Task.WhenAny(ended, Task.Delay(Longest, clock));
        if (!ended.IsCompleted)
            notReady(new TimeoutException("The question was cancelled and has not ended: no other is asked until it has."));

        await Task.WhenAny(work);
        if (work.Exception is { } late)
            notReady(late.GetBaseException());

        await Task.WhenAny(cancelling);
        if (cancelling.Exception is { } failed)
            notReady(failed.GetBaseException());

        over.Dispose();
    }
}
