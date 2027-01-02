using Microsoft.Extensions.Logging;
using Npgsql;
using static Platform.Data.Log;

namespace Platform.Data;

/// <summary>
/// Looks, at the start and then now and then, for what would otherwise wait or lie in silence: tellings of a feed that this
/// program has no receiver for, and tellings that are set aside. It runs also without any receiver.
/// </summary>
public sealed partial class TellingWatch(NpgsqlDataSource source, Receivers? receivers, WorkerSettings settings, ILogger<TellingWatch> log)
{
    /// <summary>Why a telling that nobody can send is set aside.</summary>
    public const string NobodyNamed = "no receiver is named for this feed";

    readonly Outbox _outbox = new(source);
    readonly string[] _known = [.. receivers?.Feeds ?? []];

    /// <summary>What a look does, instead of looking. For the tests.</summary>
    internal Func<bool, Task>? Look { get; init; }

    /// <summary>Says once what is to be said at the start.</summary>
    public void Start()
    {
        if (receivers is null)
            NobodyIsTold(log);
    }

    /// <summary>
    /// One look. With <paramref name="setAside"/> it also sets aside what nobody has touched for as long as all the tries of a
    /// telling take. The look at the start does not: after a long stop, another program may be about to send.
    /// </summary>
    public async Task LookOnceAsync(bool setAside)
    {
        if (Look is not null)
        {
            await Look(setAside);
            return;
        }

        if (!await _outbox.ThereAsync())
            return;
        if (setAside)
        {
            foreach (var aside in await _outbox.SetAsideOrphansAsync(_known, settings.TellPatience, NobodyNamed))
                NotToBeTold(log, aside.Feed, aside.EventId, aside.Attempts, aside.Reason);
        }

        foreach (var (feed, state, count) in await _outbox.CountsAsync(_known))
        {
            if (state == "aside")
                SetAsideAndWaiting(log, feed, count);
            else
                WaitingForNobody(log, feed, count);
        }
    }
}
