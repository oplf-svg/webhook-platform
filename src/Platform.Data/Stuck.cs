using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Platform.Data;

/// <summary>
/// How often in a row the database was in the way of each event, so that it waits longer each time. Counted in this process
/// only: after a new start, or in another copy, it begins again with a short wait, and nothing depends on it but the wait.
/// </summary>
public sealed partial class Stuck(ILogger log)
{
    /// <summary>So many in a row are said, once. By then an event has waited between 5 and 11 minutes, as the settings are.</summary>
    public const int SaidAt = 7;

    readonly ConcurrentDictionary<(string Feed, string EventId), int> _tries = new();

    /// <summary>What was counted for this event, which is then forgotten: whatever is not trouble starts over.</summary>
    public int Take(string feed, string eventId) => _tries.TryRemove((feed, eventId), out var tries) ? tries : 0;

    /// <summary>One more than <paramref name="before"/>. Returns how many that makes.</summary>
    public int Again(string feed, string eventId, int before)
    {
        var tries = before + 1;
        _tries[(feed, eventId)] = tries;
        if (tries == SaidAt)
            StillStuck(log, feed, eventId, tries);
        return tries;
    }

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: trouble with the database {Tries} times in a row; it waits and is not set aside")]
    static partial void StillStuck(ILogger log, string feed, string @event, int tries);
}
