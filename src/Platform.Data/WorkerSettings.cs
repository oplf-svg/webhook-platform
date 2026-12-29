using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Platform.Data;

public sealed record WorkerSettings
{
    /// <summary>How many events one process works on at the same moment.</summary>
    public int Loops { get; init; } = 4;

    /// <summary>
    /// How long an event stays with a worker that says nothing more. Longer than the 10 seconds after which the database ends
    /// any transaction, so a worker that still runs does not lose its claim.
    /// </summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait when there is nothing to do.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    public int MaxAttempts { get; init; } = 5;

    /// <summary>How long a failed event waits the first time. It doubles with each attempt.</summary>
    public TimeSpan FirstDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long an event waits at least when the database was in trouble. That is not the fault of the event.</summary>
    public TimeSpan TroubleDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long an event waits after so many tries in a row that met trouble: twice as long each time, so that one event cannot
    /// take up a loop again and again, but only up to 8 times <see cref="TroubleDelay"/>: the arrival test after a deploy waits
    /// 600 seconds, and several tries have to fit into that, or it fails and may undo the deploy. Up to twice that, and never the
    /// same, so that not all of them come back at the same moment.
    /// </summary>
    public TimeSpan DelayAfterTrouble(int tries = 1) => TroubleDelay * (1 + Chance()) * Math.Pow(2, Math.Clamp(tries, 1, 4) - 1);

    /// <summary>A number from 0 up to 1. The tests put their own here.</summary>
    internal Func<double> Chance { get; init; } = Random.Shared.NextDouble;

    /// <summary>
    /// How long a loop waits after so many tries in a row that found the database away: twice as long each time, up to the longer
    /// of <see cref="TroubleDelay"/> and two of <see cref="Pause"/>, and somewhere in the upper half of that, so that not all come
    /// back at the same moment. So it never asks more often than with nothing to do.
    /// </summary>
    public TimeSpan DelayWhileAway(int failed)
    {
        var longest = Math.Max(Pause.Ticks * 2, TroubleDelay.Ticks);
        var window = Math.Min(longest, Pause.Ticks * Math.Pow(2, Math.Clamp(failed, 1, 30)));
        return TimeSpan.FromTicks((long)(window * (0.5 + Random.Shared.NextDouble() / 2)));
    }

    public TimeSpan DelayAfter(int attempt) => FirstDelay * Math.Pow(2, Math.Clamp(attempt, 1, 12) - 1);

    public static WorkerSettings Read(IConfiguration configuration)
    {
        var normal = new WorkerSettings();
        return new WorkerSettings
        {
            Loops = (int)Number("PLATFORM_LOOPS", normal.Loops),
            Lease = TimeSpan.FromMilliseconds(Number("PLATFORM_LEASE_MS", normal.Lease.TotalMilliseconds)),
            Pause = TimeSpan.FromMilliseconds(Number("PLATFORM_PAUSE_MS", normal.Pause.TotalMilliseconds)),
            MaxAttempts = (int)Number("PLATFORM_MAX_ATTEMPTS", normal.MaxAttempts),
            FirstDelay = TimeSpan.FromMilliseconds(Number("PLATFORM_FIRST_DELAY_MS", normal.FirstDelay.TotalMilliseconds)),
            TroubleDelay = TimeSpan.FromMilliseconds(Number("PLATFORM_TROUBLE_DELAY_MS", normal.TroubleDelay.TotalMilliseconds)),
        };

        double Number(string name, double otherwise) => configuration[name] switch
        {
            null or "" => otherwise,
            var text when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 => number,
            _ => throw new InvalidOperationException($"{name} is not a whole number above 0."),
        };
    }
}
