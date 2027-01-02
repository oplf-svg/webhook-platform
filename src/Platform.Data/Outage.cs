using Microsoft.Extensions.Logging;
using Npgsql;
using static Platform.Data.Log;

namespace Platform.Data;

/// <summary>
/// What the loops of one worker say together while their tries end in trouble. Said at once: the first failure, and a kind of
/// cause (exception and SQLSTATE) that has not been said since the trouble began. Otherwise once a minute, with the cause as
/// it is then. It is over only when every loop that failed has got through since; one loop that keeps failing while the others
/// get through is said as 1 of them, for as long as it lasts.
/// </summary>
sealed partial class Outage(ILogger log, TimeProvider clock, int loops)
{
    static readonly TimeSpan Again = TimeSpan.FromMinutes(1);

    readonly Lock _lock = new();
    readonly HashSet<object> _failing = [];
    readonly HashSet<string> _said = [];
    long _last;
    int _tries;
    int _over;

    /// <summary>To be asked before a try, and given back if the try fails.</summary>
    public int Before() => Volatile.Read(ref _over);

    /// <param name="loop">Which loop it was.</param>
    /// <param name="before">What <see cref="Before"/> said when the try began.</param>
    /// <param name="first">Whether the try before this one, of the same loop, got through.</param>
    public void Failed(object loop, int before, bool first, Exception problem)
    {
        lock (_lock)
        {
            // It began before the trouble was over, and says nothing new. Only once: the next try of this loop counts.
            if (first && before != _over)
                return;
            _failing.Add(loop);
            _tries++;
            var cause = problem is PostgresException { SqlState: var code } ? $"{problem.GetType().Name}: {code}" : problem.GetType().Name;
            if (!_said.Add(cause) && clock.GetElapsedTime(_last) < Again)
                return;
            Trouble(log, problem, cause, _failing.Count, loops, _tries);
            _last = clock.GetTimestamp();
            _tries = 0;
        }
    }

    public void GotThrough(object loop)
    {
        lock (_lock)
        {
            // A loop that did not fail proves nothing: its try may have begun before the trouble.
            if (!_failing.Remove(loop) || _failing.Count > 0)
                return;
            Over(log, _tries);
            _said.Clear();
            _tries = 0;
            _over++;
        }
    }
}

// Every line of this project that [LoggerMessage] writes stands in this one declaration, and nowhere else. The generator of
// .NET 10.0 writes the declarations that hold them in another order at each build, and then two builds give other bytes.
static partial class Log
{
    [LoggerMessage(LogLevel.Information, "{Feed} {Event}: done at attempt {Attempt}")]
    internal static partial void Done(ILogger log, string feed, string @event, int attempt);

    [LoggerMessage(LogLevel.Information, "{Feed} {Event}: done at attempt {Attempt}, {Verdict}")]
    internal static partial void Decided(ILogger log, string feed, string @event, int attempt, string verdict);

    [LoggerMessage(LogLevel.Warning, "{Feed} {Event}: attempt {Attempt} lost its claim and changed nothing")]
    internal static partial void Lost(ILogger log, string feed, string @event, int attempt);

    [LoggerMessage("{Feed} {Event}: attempt {Attempt} ended as {State}: {Reason}")]
    internal static partial void GivenBack(ILogger log, LogLevel level, string feed, string @event, int attempt, string state, string reason);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: set aside after attempt {Attempt}: {Reason}")]
    internal static partial void SetAside(ILogger log, string feed, string @event, int attempt, string reason);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: attempt {Attempt} failed")]
    internal static partial void Failed(ILogger log, string feed, string @event, int attempt, Exception problem);

    [LoggerMessage(LogLevel.Error, "trouble with the database ({Cause}): {Failing} of {Loops} loops failed their last try, {Tries} tries failed since the last line")]
    internal static partial void Trouble(ILogger log, Exception problem, string cause, int failing, int loops, int tries);

    [LoggerMessage(LogLevel.Information, "the database answers again: no loop is failing, {Tries} tries failed since the last line")]
    internal static partial void Over(ILogger log, int tries);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: trouble with the database {Tries} times in a row; it waits and is not set aside")]
    internal static partial void StillStuck(ILogger log, string feed, string @event, int tries);

    [LoggerMessage(LogLevel.Information, "tells the receivers of these feeds: {Feeds}")]
    internal static partial void Telling(ILogger log, string feeds);

    [LoggerMessage(LogLevel.Information, "{Feed} {Event}: told at attempt {Attempt}")]
    internal static partial void Told(ILogger log, string feed, string @event, int attempt);

    [LoggerMessage(LogLevel.Warning, "{Feed} {Event}: not told at attempt {Attempt}, it waits: {Reason}")]
    internal static partial void NotTold(ILogger log, string feed, string @event, int attempt, string reason);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: the telling is set aside after attempt {Attempt}: {Reason}")]
    internal static partial void NotToBeTold(ILogger log, string feed, string @event, int attempt, string reason);

    [LoggerMessage(LogLevel.Warning, "{Feed} {Event}: attempt {Attempt} to tell was no longer ours")]
    internal static partial void TellingLost(ILogger log, string feed, string @event, int attempt);

    [LoggerMessage(LogLevel.Information, "no receivers are set (PLATFORM_RECEIVERS): nobody is told what was decided")]
    internal static partial void NobodyIsTold(ILogger log);

    [LoggerMessage(LogLevel.Warning, "{Feed}: {Count} tellings wait, and no receiver is named for this feed")]
    internal static partial void WaitingForNobody(ILogger log, string feed, long count);

    [LoggerMessage(LogLevel.Warning, "{Feed}: {Count} tellings are set aside and wait for a person")]
    internal static partial void SetAsideAndWaiting(ILogger log, string feed, long count);

    [LoggerMessage(LogLevel.Error, "tellings cannot be written ({Cause}): no event is taken until the table and the rights are there")]
    internal static partial void CannotTell(ILogger log, string cause);

    [LoggerMessage(LogLevel.Information, "tellings can be written now")]
    internal static partial void CanTellNow(ILogger log);

    [LoggerMessage(LogLevel.Warning, "the look at the tellings failed")]
    internal static partial void LookFailed(ILogger log, Exception problem);

    [LoggerMessage(LogLevel.Information, "the look at the tellings works again")]
    internal static partial void LookWorks(ILogger log);
}
