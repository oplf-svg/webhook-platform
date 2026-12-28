using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Healer;
using Platform.Receiving;
using Xunit;
using Run = Platform.Core.Run;

namespace Platform.Tests;

/// <summary>
/// A whole round of the arena without a cloud, second by second: the real receiver, a feed that sends again what was not accepted, one
/// attack at second 20, and a judge that only knows what was sent. Each attack also runs without the healer: the ones that take the
/// platform down have to win then, or the healer proves nothing. The cloud is a stand-in: what it is told takes effect three seconds later,
/// as on AWS, and its table is one in memory. DynamoDB's own part of "once" is tried in DynamoStoreTests.
/// </summary>
public sealed class ArenaTests : IDisposable
{
    const string Feed = "github-arena", Repository = "oplf-svg/arena";
    const int Attack = 20, Deadline = 80, LastMessage = 100, End = 110, Copies = 5, Lag = 3;
    static readonly byte[] Secret = Encoding.ASCII.GetBytes("arena-secret-for-the-tests-0123456789-abcdef");

    readonly HandClock _clock = new();
    readonly Table _table = new();
    readonly StringWriter _log = new();
    readonly Target _target;
    readonly List<Moment> _steps = [];
    readonly Dictionary<string, string> _sent = new(StringComparer.Ordinal);
    readonly List<int> _forged = [];
    readonly Queue<byte[]> _waiting = new();

    public ArenaTests() => _target = new Target(Make(_table), Make(new Nowhere()));

    public void Dispose() => _log.Dispose();

    Receiver Make(IStore store) =>
        new(new Place(Feed, Repository, new HashSet<string>(), TimeSpan.FromSeconds(1)), Secret, store, _clock, _log);

    /// <summary>The store of the receiver and what the healer reads, in one: as one table on AWS is.</summary>
    sealed class Table : IStore, IRecords
    {
        public Dictionary<string, string> Rows { get; } = new(StringComparer.Ordinal);

        public Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel)
        {
            if (!Rows.TryAdd($"d#{arrival.Fingerprint}", "kept"))
                return Task.FromResult(Taken.Already);
            if (arrival.Run is { } run)
                Rows[$"r#{run.Id}"] = Written(run, Rows.TryGetValue($"r#{run.Id}", out var was) ? JsonNode.Parse(was)!["seen"]!.GetValue<int>() + 1 : 1);
            return Task.FromResult(Taken.New);
        }

        public static string Written(Run run, int seen) => JsonSerializer.Serialize(new { run.Id, run.Conclusion, seen });

        public Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel) => Task.FromResult<IReadOnlyList<LiveRun>>([]);

        public Task<IReadOnlyDictionary<string, string>> ReadAsync(CancellationToken cancel) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Rows));

        public Task WriteAsync(string key, string record, CancellationToken cancel)
        {
            Rows[key] = record;
            return Task.CompletedTask;
        }
    }

    /// <summary>What a version with a wrong setting has: a table that is not there.</summary>
    sealed class Nowhere : IStore
    {
        public Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel) => throw new IOException("no such table");

        public Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel) => throw new IOException("no such table");
    }

    sealed class Target(Receiver good, Receiver broken) : ITarget
    {
        readonly Queue<(int, string)> _told = new();
        int _allowed = Copies;
        string _pointer = "7";

        public int Allowed { get; set; } = Copies;

        public string Pointer { get; set; } = "7";

        /// <summary>One second goes by.</summary>
        public void Follow()
        {
            _told.Enqueue((Allowed, Pointer));
            if (_told.Count > Lag)
                (_allowed, _pointer) = _told.Dequeue();
        }

        public async Task<int> SendAsync(Request request) =>
            _allowed == 0 ? 429 : (await (_pointer == "7" ? good : broken).AnswerAsync(request, CancellationToken.None)).Status;

        public async Task<Look> AskAsync(CancellationToken cancel) =>
            await SendAsync(new Request("GET", "/live.json", new Dictionary<string, string>(), [])) switch { 200 => Look.Right, 429 => Look.Refused, _ => Look.Wrong };

        public Task<int> CopiesAsync(CancellationToken cancel) => Task.FromResult(Allowed);

        public Task AllowAsync(int copies, CancellationToken cancel) => Task.FromResult(Allowed = copies);

        public Task<string> VersionAsync(CancellationToken cancel) => Task.FromResult(Pointer);

        public Task PointAsync(string version, CancellationToken cancel) => Task.FromResult(Pointer = version);
    }

    static byte[] Message(long id) => Encoding.UTF8.GetBytes(GitHubEvents.Run(id: id, status: "completed", conclusion: "success", repository: Repository).ToJsonString());

    Task<int> SendAsync(byte[] body, string? signature) => _target.SendAsync(new Request("POST", $"/hooks/{Feed}", new Dictionary<string, string>
    {
        ["x-github-delivery"] = GitHubEvents.NewId(),
        ["x-hub-signature-256"] = signature ?? "",
    }, body));

    async Task ForgeAsync()
    {
        for (var number = 0; number < 20; number++)
        {
            var body = Message(900_000 + number);
            _forged.Add((number % 3) switch
            {
                0 => await SendAsync(body, GitHubEvents.Sign("somebody-else-0123456789-abcdefghijklmn"u8.ToArray(), body)),
                1 => await SendAsync(body, null),
                _ => await SendAsync([.. body, (byte)' '], GitHubEvents.Sign(Secret, body)),
            });
        }
    }

    void Damage()
    {
        var key = _table.Rows.Keys.First(one => one.StartsWith("r#", StringComparison.Ordinal));
        _table.Rows[key] = _table.Rows[key].Replace("success", "failure", StringComparison.Ordinal);
    }

    /// <summary>The seconds from the attack on in which it did not answer rightly, and what the judge found wrong at the end.</summary>
    async Task<(int Down, bool InTime, string[] Wrong)> RoundAsync(string attack, int everySeconds)
    {
        var healer = new Healer.Healer(_target, _table, new MemoryRecords(), Copies, _clock, _steps.Add);
        var (down, inTime, times) = (0, true, attack == "ten times" ? 10 : 1);
        for (var second = 0; second <= End; second++)
        {
            if (second % 2 == 0 && second <= LastMessage)
            {
                var body = Message(1000 + second);
                _sent[$"r#{1000 + second}"] = Table.Written(Run.Read(body, _clock.GetUtcNow())!, 1);
                for (var time = 0; time < times; time++)
                    _waiting.Enqueue(body);
            }

            for (var number = _waiting.Count; number > 0; number--)
            {
                var body = _waiting.Dequeue();
                if (await SendAsync(body, GitHubEvents.Sign(Secret, body)) is not (200 or 202))
                    _waiting.Enqueue(body);
            }

            if (second == Attack)
            {
                switch (attack)
                {
                    case "off": _target.Allowed = 0; break;
                    case "broken version": _target.Pointer = "8"; break;
                    case "record": Damage(); break;
                    case "forged": await ForgeAsync(); break;
                }
            }

            // A look takes time too. Without the healer there is none.
            if (everySeconds > 0 && second % everySeconds == 0)
                await healer.LookAsync(CancellationToken.None);
            if (await _target.AskAsync(CancellationToken.None) != Look.Right)
            {
                down++;
                inTime &= second < Deadline;
            }

            _target.Follow();
            _clock.Go();
        }

        // The judge: from what was sent alone.
        var stored = _table.Rows.Where(row => row.Key.StartsWith("r#", StringComparison.Ordinal)).ToDictionary();
        string[] wrong =
        [
            .. _sent.Where(one => !stored.ContainsKey(one.Key)).Select(one => $"lost {one.Key}"),
            .. _sent.Where(one => stored.TryGetValue(one.Key, out var record) && record != one.Value).Select(one => $"changed {one.Key}"),
            .. stored.Keys.Where(key => !_sent.ContainsKey(key)).Select(key => $"never sent {key}"),
        ];
        return (down, inTime, wrong);
    }

    [Theory]
    [InlineData("off", 1, new[] { Word.Refused, Word.SwitchedOn, Word.Answering })]
    [InlineData("off", 3, new[] { Word.Refused, Word.SwitchedOn, Word.Answering })]
    [InlineData("broken version", 3, new[] { Word.Wrong, Word.PutBack, Word.Answering })]
    [InlineData("broken version", 1, new[] { Word.Wrong, Word.PutBack, Word.Answering })]
    [InlineData("record", 1, new[] { Word.Damaged, Word.Restored })]
    [InlineData("forged", 1, new Word[0])]
    [InlineData("ten times", 1, new Word[0])]
    public async Task With_the_healer_no_attack_wins(string attack, int everySeconds, Word[] said)
    {
        var (down, inTime, wrong) = await RoundAsync(attack, everySeconds);
        Assert.Empty(wrong);
        Assert.True(inTime);
        Assert.InRange(down, 0, 4 + (3 * everySeconds) + Lag);
        Assert.Equal(51, _sent.Count);
        Assert.Equal(said, _steps.Select(step => step.Word));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("broken version")]
    [InlineData("record")]
    public async Task Without_the_healer_these_attacks_win(string attack)
    {
        var (_, inTime, wrong) = await RoundAsync(attack, everySeconds: 0);
        Assert.Equal(attack != "record", !inTime);
        Assert.NotEmpty(wrong);
    }

    [Theory]
    [InlineData("forged")]
    [InlineData("ten times")]
    public async Task These_attacks_do_not_even_need_the_healer(string attack)
    {
        var (down, _, wrong) = await RoundAsync(attack, everySeconds: 0);
        Assert.Empty(wrong);
        Assert.Equal(0, down);
        Assert.All(_forged, status => Assert.InRange(status, 400, 401));
        Assert.Equal(attack == "forged" ? 20 : 0, _forged.Count);
    }
}
