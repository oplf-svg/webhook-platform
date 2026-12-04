using Platform.Core;

namespace Platform.Receiving;

/// <summary>What became of a delivery: new, or the same body was already here.</summary>
public enum Taken
{
    New,
    Already,
}

/// <summary>
/// One delivery that was signed by GitHub, as it is kept: under the SHA-256 of its body, because GitHub signs only the body.
/// It is a run, GitHub's ping (neither), or something set aside with a reason.
/// </summary>
public sealed record Arrival(string Fingerprint, DateTimeOffset At, Run? Run, string? Aside);

/// <summary>One run as the page "live" gets it, the same fields in every cloud.</summary>
public sealed record LiveRun(
    long Run, int Attempt, string Workflow, string Event, string Status, string? Conclusion, DateTime CreatedAt, DateTime? StartedAt, DateTime UpdatedAt);

/// <summary>Where the deliveries and the runs are kept. Anything it throws is trouble that is worth trying again.</summary>
public interface IStore
{
    /// <summary>Keeps a delivery once, and moves its run forward if it says something newer. Each new delivery is counted once.</summary>
    Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel);

    /// <summary>The 50 newest runs that the repository started itself, newest first.</summary>
    Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel);
}

/// <summary>The order in which the news of one run counts: a later attempt, a later moment, at the same moment the end after the start.</summary>
public static class Rank
{
    /// <summary>
    /// The same order as the tuple in db/run.sql, as one string that compares character by character: four digits of the attempt
    /// (at most 1000), the moment to the second in one fixed form, then 1 if it is over and 1 if it is in progress.
    /// </summary>
    public static string Of(Run run) =>
        $"{run.Attempt:D4}|{run.UpdatedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}|{(run.Status == "completed" ? 1 : 0)}{(run.Status == "in_progress" ? 1 : 0)}";

    /// <summary>Where the run stands among the newest: the moment it was made, then its number, both of fixed width.</summary>
    public static string Shown(Run run) => $"{run.CreatedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}|{run.Id:D20}";
}
