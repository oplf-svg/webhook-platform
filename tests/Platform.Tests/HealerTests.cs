using Platform.Healer;
using Xunit;

namespace Platform.Tests;

/// <summary>A clock that stands still until it is told to go on, or until somebody waits: then the time is over at once.</summary>
sealed class HandClock : TimeProvider
{
    DateTimeOffset _now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _now.Ticks;

    public void Go(int seconds = 1) => _now += TimeSpan.FromSeconds(seconds);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _now += dueTime;
        ThreadPool.QueueUserWorkItem(_ => callback(state));
        return new Over();
    }

    sealed class Over : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Records in memory, which can refuse.</summary>
sealed class MemoryRecords : IRecords
{
    public Dictionary<string, string> Rows { get; } = new(StringComparer.Ordinal);

    public bool Broken { get; set; }

    /// <summary>The one record that cannot be written.</summary>
    public string? Stuck { get; set; }

    public int Writes { get; private set; }

    public Task<IReadOnlyDictionary<string, string>> ReadAsync(CancellationToken cancel) =>
        Broken ? throw new IOException("broken") : Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Rows));

    public Task WriteAsync(string key, string record, CancellationToken cancel)
    {
        if (Broken || key == Stuck)
            throw new IOException("broken");
        Writes++;
        Rows[key] = record;
        return Task.CompletedTask;
    }
}

public sealed class HealerTests
{
    const int Copies = 5;

    readonly HandClock _clock = new();
    readonly Target _target = new();
    readonly MemoryRecords _records = new(), _copy = new();
    readonly List<Moment> _steps = [];
    Healer.Healer _healer;

    public HealerTests() => _healer = Make();

    Healer.Healer Make() => new(_target, _records, _copy, Copies, _clock, _steps.Add);

    /// <summary>A target that does what it is told, after as many looks as the cloud needs to follow.</summary>
    sealed class Target : ITarget
    {
        readonly Queue<string> _lag = new();
        string _answers = "1";

        public string Pointer { get; set; } = "1";

        public int Allowed { get; set; } = Copies;

        public int Lag { get; set; }

        public bool Refuses { get; set; }

        public int Repairs { get; private set; }

        public Look? Once { get; set; }

        /// <summary>So many looks after it was allowed again it still lets nobody in.</summary>
        public int Slow { get; set; }

        public bool Hangs { get; set; }

        public bool HidesTheVersion { get; set; }

        public bool HidesTheCopies { get; set; }

        public Task<Look> AskAsync(CancellationToken cancel)
        {
            if (Hangs)
                return new TaskCompletionSource<Look>().Task;
            _lag.Enqueue(Pointer);
            while (_lag.Count > Lag)
                _answers = _lag.Dequeue();
            var look = Once ?? (Allowed == 0 ? Look.Refused : _answers == "broken" ? Look.Wrong : Look.Right);
            if (look == Look.Right && Repairs > 0 && Slow > 0)
            {
                Slow--;
                look = Look.Refused;
            }

            Once = null;
            return Task.FromResult(look);
        }

        public Task<int> CopiesAsync(CancellationToken cancel) => HidesTheCopies ? throw new TimeoutException() : Task.FromResult(Allowed);

        public Task AllowAsync(int copies, CancellationToken cancel)
        {
            Repairs++;
            Allowed = Refuses ? throw new UnauthorizedAccessException() : copies;
            return Task.CompletedTask;
        }

        public Task<string> VersionAsync(CancellationToken cancel) => HidesTheVersion ? throw new TimeoutException() : Task.FromResult(Pointer);

        public Task PointAsync(string version, CancellationToken cancel)
        {
            Repairs++;
            Pointer = Refuses ? throw new UnauthorizedAccessException() : version;
            return Task.CompletedTask;
        }
    }

    async Task LookAsync(int times = 1)
    {
        for (var time = 0; time < times; time++)
        {
            _clock.Go();
            await _healer.LookAsync(CancellationToken.None);
        }
    }

    Word[] Words => [.. _steps.Select(step => step.Word)];

    [Fact]
    public async Task While_all_is_well_it_touches_nothing_and_says_nothing()
    {
        _records.Rows["a"] = "1";
        await LookAsync(60);
        Assert.Empty(_steps);
        Assert.Equal((0, 0), (_target.Repairs, _records.Writes));
    }

    [Fact]
    public async Task A_receiver_that_is_switched_off_is_switched_on_at_the_third_look()
    {
        await LookAsync(20);
        _target.Allowed = 0;
        await LookAsync(2);
        Assert.Empty(_steps);
        await LookAsync(2);
        Assert.Equal([Word.Refused, Word.SwitchedOn, Word.Answering], Words);
        Assert.Equal((Copies, "1"), (_target.Allowed, _target.Pointer));
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 12, 0, 23, TimeSpan.Zero), _steps[0].At);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(15)]
    public async Task A_broken_version_is_put_back_however_slowly_the_cloud_follows(int lag)
    {
        _target.Lag = lag;
        await LookAsync(30);
        _target.Pointer = "broken";
        await LookAsync(60);
        Assert.Equal("1", _target.Pointer);
        // Slower than its patience, it says in between that it knows no cause, and that is all. Otherwise it waits for its own repair.
        Assert.Equal([Word.Wrong, Word.PutBack, Word.Answering], Words.Where(word => word != Word.NoCause || lag < 5));
    }

    [Fact]
    public async Task Three_right_looks_are_enough_to_know_the_version_that_works()
    {
        await LookAsync(3);
        _target.Pointer = "broken";
        await LookAsync(10);
        Assert.Equal([Word.Wrong, Word.PutBack, Word.Answering], Words);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_version_that_has_not_answered_itself_is_not_taken_for_one_that_works(int before)
    {
        // The pointer has just moved to the broken version, and for two looks the one before still answers.
        _target.Lag = 2;
        await LookAsync(before);
        _target.Pointer = "broken";
        await LookAsync(before == 0 ? 0 : 12);
        if (before == 0)
        {
            _target.Once = Look.Right;
            await LookAsync(12);
        }

        _target.Pointer = "1";
        await LookAsync(12);
        _target.Pointer = "broken";
        await LookAsync(20);
        Assert.Equal("1", _target.Pointer);
        Assert.Contains(Word.PutBack, Words);
    }

    [Fact]
    public async Task Right_answers_with_a_bad_one_between_them_are_not_in_a_row()
    {
        await LookAsync(2);
        _target.Once = Look.Wrong;
        await LookAsync(2);
        _target.Pointer = "broken";
        await LookAsync(10);
        Assert.Equal([Word.Wrong, Word.NoCause], Words);
    }

    [Fact]
    public async Task After_it_was_switched_on_it_is_given_time()
    {
        await LookAsync(5);
        (_target.Allowed, _target.Slow) = (0, 4);
        await LookAsync(12);
        Assert.Equal([Word.Refused, Word.SwitchedOn, Word.Answering], Words);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_cannot_be_looked_at_does_not_hide_the_other_cause(bool version)
    {
        await LookAsync(5);
        if (version)
            (_target.HidesTheVersion, _target.Allowed) = (true, 0);
        else
            (_target.HidesTheCopies, _target.Pointer) = (true, "broken");
        await LookAsync(10);
        Assert.Equal((Copies, "1"), (_target.Allowed, _target.Pointer));
        Assert.Equal(Word.Answering, Words[^1]);
        Assert.DoesNotContain(Word.NoCause, Words);
    }

    [Fact]
    public async Task A_receiver_that_never_answers_is_an_outage_and_does_not_stop_the_healer()
    {
        _records.Rows["a"] = "1";
        await LookAsync(5);
        (_target.Hangs, _target.Pointer, _records.Rows["a"]) = (true, "broken", "changed");
        await LookAsync(4).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(("1", "1"), (_target.Pointer, _records.Rows["a"]));
        Assert.Contains(Word.Wrong, Words);
    }

    [Fact]
    public async Task Two_things_at_once_are_both_put_right()
    {
        await LookAsync(20);
        (_target.Pointer, _target.Allowed) = ("broken", 0);
        await LookAsync(30);
        Assert.Equal([Word.Refused, Word.SwitchedOn, Word.PutBack, Word.Answering], Words);
    }

    [Theory]
    [InlineData(Look.Wrong)]
    [InlineData(Look.Refused)]
    public async Task One_bad_answer_is_no_outage(Look look)
    {
        await LookAsync(20);
        for (var time = 0; time < 5; time++)
        {
            _target.Once = look;
            await LookAsync(2);
        }

        Assert.Empty(_steps);
        Assert.Equal(0, _target.Repairs);
    }

    [Fact]
    public async Task Without_a_version_that_it_saw_working_it_says_once_that_it_knows_no_cause()
    {
        _target.Pointer = "broken";
        await LookAsync(30);
        Assert.Equal([Word.Wrong, Word.NoCause], Words);
        Assert.Equal("broken", _target.Pointer);
    }

    [Fact]
    public async Task A_repair_that_the_cloud_refuses_is_said_once_and_tried_again()
    {
        await LookAsync(20);
        (_target.Allowed, _target.Refuses) = (0, true);
        await LookAsync(10);
        Assert.Equal([Word.Refused, Word.Trouble], Words);
        Assert.True(_target.Repairs > 1);
        _target.Refuses = false;
        await LookAsync(5);
        Assert.Equal([Word.Refused, Word.Trouble, Word.SwitchedOn, Word.Answering], Words);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData(null)]
    public async Task A_record_that_was_changed_or_is_gone_comes_back_as_it_was(string? damage)
    {
        (_records.Rows["a"], _records.Rows["b"]) = ("1", "2");
        await LookAsync();
        if (damage is null)
            _records.Rows.Remove("a");
        else
            _records.Rows["a"] = damage;
        await LookAsync(5);
        Assert.Equal(("1", "2"), (_records.Rows["a"], _records.Rows["b"]));
        Assert.Equal([Word.Damaged, Word.Restored], Words);
        Assert.Equal((1, 1), (_steps[0].Count, _records.Writes));
    }

    [Fact]
    public async Task One_record_that_cannot_be_written_does_not_keep_the_others_waiting()
    {
        (_records.Rows["a"], _records.Rows["b"]) = ("1", "2");
        await LookAsync();
        (_records.Rows["a"], _records.Rows["b"], _records.Rows["c"]) = ("x", "y", "3");
        (_records.Stuck, _copy.Stuck) = ("a", "c");
        await LookAsync(5);
        Assert.Equal(("x", "2"), (_records.Rows["a"], _records.Rows["b"]));
        _records.Stuck = null;
        await LookAsync(5);
        Assert.Equal("1", _records.Rows["a"]);
        Assert.Equal([(Word.Damaged, 2), (Word.Restored, 1), (Word.Restored, 1)], _steps.Where(step => step.Word != Word.Trouble).Select(step => (step.Word, step.Count)));
        Assert.Equal(2, Words.Count(word => word == Word.Trouble));
    }

    [Fact]
    public async Task A_healer_that_is_started_again_still_has_the_second_copy()
    {
        _records.Rows["a"] = "1";
        await LookAsync();
        _healer = Make();
        _records.Rows["a"] = "changed";
        await LookAsync();
        Assert.Equal(("1", "1"), (_records.Rows["a"], _copy.Rows["a"]));
    }

    [Fact]
    public async Task What_could_not_be_copied_is_copied_at_the_next_look()
    {
        await LookAsync();
        (_records.Rows["a"], _copy.Broken) = ("1", true);
        await LookAsync(3);
        Assert.Equal([Word.Trouble], Words);
        _copy.Broken = false;
        await LookAsync();
        Assert.Equal("1", _copy.Rows["a"]);
    }

    [Fact]
    public async Task Trouble_with_the_records_does_not_keep_it_from_switching_the_receiver_on()
    {
        await LookAsync(20);
        (_records.Broken, _target.Allowed) = (true, 0);
        await LookAsync(5);
        Assert.Equal(Copies, _target.Allowed);
        Assert.Contains(Word.Trouble, Words);
    }

    [Fact]
    public async Task It_ends_when_it_is_told_to_and_does_not_call_that_trouble()
    {
        using var end = new CancellationTokenSource();
        var run = new Healer.Healer(_target, _records, _copy, Copies, TimeProvider.System, _steps.Add).RunAsync(TimeSpan.FromMinutes(5), end.Token);
        await end.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(_steps);
    }

    [Fact]
    public async Task It_looks_again_and_again_until_the_time_is_over()
    {
        _target.Allowed = 0;
        await _healer.RunAsync(TimeSpan.FromSeconds(10), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal([Word.Refused, Word.SwitchedOn, Word.Answering], Words);
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 12, 0, 10, TimeSpan.Zero), _clock.GetUtcNow());
    }

    [Fact]
    public async Task It_ends_by_itself_when_the_time_is_over() =>
        await _healer.RunAsync(TimeSpan.Zero, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public void It_refers_to_nothing_that_could_tell_it_of_an_attack()
    {
        var named = typeof(Healer.Healer).Assembly.GetReferencedAssemblies().Select(one => one.Name!).ToList();
        Assert.NotEmpty(named);
        Assert.All(named, name => Assert.StartsWith("System.", name));
    }
}
