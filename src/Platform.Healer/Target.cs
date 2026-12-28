namespace Platform.Healer;

/// <summary>What came back when the receiver was asked, as anybody outside sees it.</summary>
public enum Look
{
    /// <summary>It answered, and as it should.</summary>
    Right,

    /// <summary>It answered wrongly, or not in time.</summary>
    Wrong,

    /// <summary>The cloud let nobody in to it.</summary>
    Refused,
}

/// <summary>The receiver that is watched, and the two things about it that may be put right.</summary>
public interface ITarget
{
    /// <summary>Asks it once, from outside. No answer in time, or none at all, is <see cref="Look.Wrong"/>.</summary>
    Task<Look> AskAsync(CancellationToken cancel);

    /// <summary>How many copies of it may run at once. None means that it is switched off.</summary>
    Task<int> CopiesAsync(CancellationToken cancel);

    Task AllowAsync(int copies, CancellationToken cancel);

    /// <summary>The version that the pointer names.</summary>
    Task<string> VersionAsync(CancellationToken cancel);

    Task PointAsync(string version, CancellationToken cancel);
}

/// <summary>
/// Records by their key, each as one text that is the same as long as the record is. Reading has to give what was written last: a
/// reading that lags behind would look like damage.
/// </summary>
public interface IRecords
{
    Task<IReadOnlyDictionary<string, string>> ReadAsync(CancellationToken cancel);

    Task WriteAsync(string key, string record, CancellationToken cancel);
}

/// <summary>What the healer saw or did. Fixed words, so that nothing from outside can reach the page through them.</summary>
public enum Word
{
    Refused,
    Wrong,
    SwitchedOn,
    PutBack,
    Answering,
    NoCause,
    Damaged,
    Restored,
    Trouble,
}

/// <summary>One thing seen or done, and when. Count: how many looks or records it is about.</summary>
public sealed record Moment(DateTimeOffset At, Word Word, int Count);
