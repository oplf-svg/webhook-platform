namespace Platform.Healer;

/// <summary>
/// Looks at the receiver about every second and puts right what is wrong. It is never told that something was done to it, or what: it
/// starts from what it sees itself. It can do three things, and nothing else: let the receiver run again, move the pointer back to
/// the version that it saw working, and write a record back as it first saw it.
/// </summary>
public sealed class Healer(ITarget target, IRecords records, IRecords copy, int copies, TimeProvider clock, Action<Moment> say)
{
    /// <summary>One bad answer is no outage. So many in a row are.</summary>
    public const int Enough = 3;

    /// <summary>
    /// So many right answers in a row, with the pointer on one version, before that version counts as the one that works. AWS moves a
    /// pointer within seconds, not at once: until then the version before still answers, and its right answers say nothing of the new
    /// one. The first version that is found so stays the one for good: nobody releases another in the middle of a round.
    /// </summary>
    public const int Steady = 3;

    /// <summary>So many looks are given to a repair before the next is tried, for the same reason.</summary>
    public const int Patience = 5;

    static readonly TimeSpan Between = TimeSpan.FromSeconds(1);

    /// <summary>No call may take longer. One that hangs would keep everything else from being looked at.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    readonly HashSet<string> _trouble = new(StringComparer.Ordinal), _damaged = new(StringComparer.Ordinal);
    Dictionary<string, string>? _known;
    string? _works, _seen;
    int _right, _bad, _wait;
    bool _down, _puzzled;

    /// <summary>Looks again and again, with a second in between, until the time is over.</summary>
    public async Task RunAsync(TimeSpan length, CancellationToken cancel)
    {
        var start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < length)
        {
            await LookAsync(cancel);
            await Task.Delay(Between, clock, cancel);
        }
    }

    /// <summary>One look at the answers and one at the records. Trouble with one call does not keep the others from being made.</summary>
    public async Task LookAsync(CancellationToken cancel)
    {
        await AnswersAsync(cancel);
        await RecordsAsync(cancel);
    }

    async Task AnswersAsync(CancellationToken cancel)
    {
        var (asked, look) = await TryAsync("ask", () => target.AskAsync(cancel), cancel);
        if (asked && look == Look.Right)
        {
            if (_down)
                Say(Word.Answering, 1);
            (_down, _puzzled, _bad, _wait) = (false, false, 0, 0);
            if (_works is null)
                await LearnAsync(cancel);
            return;
        }

        _right = 0;
        _bad++;
        if (_bad < Enough)
            return;
        if (!_down)
            Say(asked && look == Look.Refused ? Word.Refused : Word.Wrong, _bad);
        _down = true;
        if (_wait > 0)
        {
            _wait--;
            return;
        }

        // Whatever the answer looked like, both causes are looked for, also when one of them cannot be looked at: one can hide the other.
        var (allowed, on) = await TryAsync("copies", () => SwitchOnAsync(cancel), cancel);
        if (on)
        {
            Say(Word.SwitchedOn, 1);
            _wait = Patience;
            return;
        }

        var (pointed, back) = await TryAsync("pointer", () => PutBackAsync(cancel), cancel);
        if (back)
        {
            Say(Word.PutBack, 1);
            _wait = Patience;
        }
        else if (allowed && pointed && !_puzzled)
        {
            Say(Word.NoCause, 1);
            _puzzled = true;
        }
    }

    async Task LearnAsync(CancellationToken cancel)
    {
        var (told, version) = await TryAsync("version", () => target.VersionAsync(cancel), cancel);
        if (!told)
            return;
        _right = version == _seen ? _right + 1 : 1;
        _seen = version;
        if (_right >= Steady)
            _works = version;
    }

    async Task<bool> SwitchOnAsync(CancellationToken cancel)
    {
        if (await target.CopiesAsync(cancel) >= copies)
            return false;
        await target.AllowAsync(copies, cancel);
        return true;
    }

    async Task<bool> PutBackAsync(CancellationToken cancel)
    {
        if (_works is not { } works || await target.VersionAsync(cancel) == works)
            return false;
        await target.PointAsync(works, cancel);
        return true;
    }

    async Task RecordsAsync(CancellationToken cancel)
    {
        // The second copy is older than this healer if it was started again in the middle of a round.
        if (_known is null)
        {
            var (read, rows) = await TryAsync("second copy", () => copy.ReadAsync(cancel), cancel);
            if (!read)
                return;
            _known = new(rows!, StringComparer.Ordinal);
        }

        var (seen, now) = await TryAsync("records", () => records.ReadAsync(cancel), cancel);
        if (!seen)
            return;

        // First what was damaged, so that nothing keeps it waiting. Each message is final, so a record that is not as it was first
        // seen, or is gone, was damaged.
        var damaged = _known.Where(one => now!.GetValueOrDefault(one.Key) != one.Value).ToList();
        if (damaged.Count(one => _damaged.Add(one.Key)) is > 0 and var fresh)
            Say(Word.Damaged, fresh);
        var restored = 0;
        foreach (var (key, record) in damaged)
        {
            if (!await WriteAsync(records, key, record, cancel))
                continue;
            _damaged.Remove(key);
            restored++;
        }

        if (restored > 0)
            Say(Word.Restored, restored);
        Tell("restore", restored == damaged.Count);

        var copied = true;
        foreach (var (key, record) in now!.Where(one => !_known.ContainsKey(one.Key)))
        {
            if (await WriteAsync(copy, key, record, cancel))
                _known[key] = record;
            else
                copied = false;
        }

        Tell("copy", copied);
    }

    /// <summary>Whether it was written. One that was not does not keep the others waiting, and is tried again at the next look.</summary>
    async Task<bool> WriteAsync(IRecords to, string key, string record, CancellationToken cancel)
    {
        try
        {
            await to.WriteAsync(key, record, cancel).WaitAsync(Longest, clock, cancel);
            return true;
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Makes one call. Trouble with it is said once, until the same call works again, and it is tried again at the next look.</summary>
    async Task<(bool Done, T? Result)> TryAsync<T>(string what, Func<Task<T>> call, CancellationToken cancel)
    {
        try
        {
            var result = await call().WaitAsync(Longest, clock, cancel);
            Tell(what, true);
            return (true, result);
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            Tell(what, false);
            return (false, default);
        }
    }

    void Tell(string what, bool well)
    {
        if (well)
            _trouble.Remove(what);
        else if (_trouble.Add(what))
            Say(Word.Trouble, 1);
    }

    void Say(Word word, int count) => say(new Moment(clock.GetUtcNow(), word, count));
}
