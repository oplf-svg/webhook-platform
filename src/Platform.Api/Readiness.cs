using Npgsql;

namespace Platform.Api;

/// <summary>
/// Whether the database answers, for /health/ready. All who ask while a question is open wait for that one, and its answer is
/// kept for a moment. The longest time until a lost database is noticed grows by no more than that moment. A question that has
/// no answer in time is a no and is cancelled, and no other is asked before it has ended.
/// </summary>
public sealed class Readiness(Func<CancellationToken, Task> ask, Action<Exception> notReady, TimeProvider clock)
{
    static readonly TimeSpan Yes = TimeSpan.FromSeconds(5);

    // Shorter, so that a database that is back is soon noticed.
    static readonly TimeSpan No = TimeSpan.FromSeconds(2);

    // Longer than the three seconds that are too few for a sign-in to Azure (Database.cs).
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    readonly Lock _lock = new();
    // The question that is on its way or was answered last.
    Task<(bool Ready, long At)>? _current;
    // The work of a question that got no answer in time, until it has ended.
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

        return (await question).Ready;
    }

    // It belongs to nobody who waits, so none of them can cancel it for the others. Only Longest does: then it is a no at once,
    // and the question is cancelled without waiting for that.
    async Task<(bool Ready, long At)> QuestionAsync()
    {
        var over = new CancellationTokenSource();
        Task? work = null;
        try
        {
            work = ask(over.Token);
            await work.WaitAsync(Longest, clock);
            return (true, clock.GetTimestamp());
        }
        catch (Exception problem) when (problem is NpgsqlException or TimeoutException)
        {
            // Said once for each question, not for each one who asked.
            notReady(problem);
            // Unless it is the work's own failure that was just said, the work has more to tell: now or later.
            if (work is not null && !ReferenceEquals(problem, work.Exception?.InnerException))
                _ending = EndAsync(work, over);
            return (false, clock.GetTimestamp());
        }
    }

    // What fails after the no is said too, also if cancelling is what made it fail.
    async Task EndAsync(Task work, CancellationTokenSource over)
    {
        var cancelling = over.CancelAsync();
        await Task.WhenAny(work);
        if (work.Exception is { } late)
            notReady(late.GetBaseException());

        await Task.WhenAny(cancelling);
        if (cancelling.Exception is { } failed)
            notReady(failed.GetBaseException());

        over.Dispose();
    }
}
