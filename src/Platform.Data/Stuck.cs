using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Platform.Data;

/// <summary>
/// How often in a row the database was in the way of each event, so that it waits longer each time. Counted in this process
/// only: after a new start, or in another copy, it begins again with a short wait, and nothing depends on it but the wait.
/// </summary>
public sealed partial class Stuck(ILogger log)
{
    /// <summary>So many in a row are said, once. By then an event has waited between 2.5 and 5 minutes, as the settings are.</summary>
    public const int SaidAt = 7;

    /// <summary>
    /// An entry can be left over, when another process finishes its event, or when the answer to a finished one is lost and so
    /// is the give-back. So there are never more than these: then all are forgotten, and each begins again with a short wait.
    /// </summary>
    public const int Most = 10_000;

    readonly ConcurrentDictionary<(string Feed, string EventId), int> _tries = new();

    /// <summary>How many events are remembered.</summary>
    public int Count => _tries.Count;

    /// <summary>What was counted for this event, which is then forgotten: whatever is not trouble starts over.</summary>
    public int Take(string feed, string eventId) => _tries.TryRemove((feed, eventId), out var tries) ? tries : 0;

    /// <summary>One more than <paramref name="before"/>. Returns how many that makes.</summary>
    public int Again(string feed, string eventId, int before)
    {
        var tries = before + 1;
        if (_tries.Count >= Most)
            _tries.Clear();
        _tries[(feed, eventId)] = tries;
        if (tries == SaidAt)
            StillStuck(log, feed, eventId, tries);
        return tries;
    }

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: trouble with the database {Tries} times in a row; it waits and is not set aside")]
    static partial void StillStuck(ILogger log, string feed, string @event, int tries);
}
