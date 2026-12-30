using Npgsql;

namespace Platform.Api;

/// <summary>
/// Whether the database answers, for /health/ready. One question is on its way at a time, all who ask then wait for it, and
/// its answer is kept for a moment. The longest time until a lost database is noticed grows by no more than that moment.
/// </summary>
public sealed class Readiness(Func<Task> ask, Action<Exception> notReady, TimeProvider clock)
{
    static readonly TimeSpan Yes = TimeSpan.FromSeconds(5);

    // Shorter, so that a database that is back is soon noticed.
    static readonly TimeSpan No = TimeSpan.FromSeconds(2);

    readonly Lock _lock = new();
    // The question that is on its way or was answered last.
    Task<(bool Ready, long At)>? _current;

    public async Task<bool> AskAsync()
    {
        Task<(bool Ready, long At)> question;
        lock (_lock)
        {
            // What ended without an answer is not kept: the next one asks again.
            if (_current is null || (_current.IsCompleted && (!_current.IsCompletedSuccessfully || clock.GetElapsedTime(_current.Result.At) >= (_current.Result.Ready ? Yes : No))))
                _current = QuestionAsync();

            question = _current;
        }

        return (await question).Ready;
    }

    // It belongs to nobody who waits, so none of them can cancel it for the others. The limits in Database.cs end what takes too long.
    async Task<(bool Ready, long At)> QuestionAsync()
    {
        try
        {
            await ask();
            return (true, clock.GetTimestamp());
        }
        catch (Exception problem) when (problem is NpgsqlException or TimeoutException)
        {
            // Said once for each question, not for each one who asked.
            notReady(problem);
            return (false, clock.GetTimestamp());
        }
    }
}
