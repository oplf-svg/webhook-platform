using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>The program "lost" against a pretended GitHub and a pretended store. Without a database and without the internet.</summary>
public sealed class LostTests
{
    const string Repository = "oplf-svg/cloud-labs";
    const string AcceptedAt = "https://raw.githubusercontent.com/oplf-svg/cloud-labs/main/bootstrap/accepted-losses.json";

    static readonly DateTimeOffset Now = new(2027, 1, 20, 7, 12, 0, TimeSpan.Zero);

    static TimeSpan Hours(double hours) => TimeSpan.FromHours(hours);

    static TimeSpan Days(double days) => TimeSpan.FromDays(days);

    static string Moment(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    sealed record One(long Id, int Attempt, string Status, string? Conclusion, DateTimeOffset Created, DateTimeOffset Updated);

    static One Ran(long id, TimeSpan? ago = null, TimeSpan? made = null, int attempt = 1, string status = "completed", string? conclusion = "success")
    {
        var updated = Now - (ago ?? Hours(2));
        return new One(id, attempt, status, status == "completed" ? conclusion : null, made is { } before ? Now - before : updated, updated);
    }

    /// <summary>GitHub's two answers: the runs made between two days, newest first and by pages, and the accepted losses.</summary>
    sealed class GitHub(params One[] runs) : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];
        public string Accepted { get; set; } = """{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": []}}""";
        public int? Total { get; set; }
        // The count stops at what one question may give.
        public bool CapsTheCount { get; set; }
        public Func<Uri, HttpResponseMessage?> Instead { get; set; } = _ => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var at = request.RequestUri!;
            Asked.Add(at);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            if (Instead(at) is { } other)
                return Task.FromResult(other);
            if (at.Host == "raw.githubusercontent.com")
                return Task.FromResult(Answer(Accepted));
            Assert.Equal(("api.github.com", $"/repos/{Repository}/actions/runs"), (at.Host, at.AbsolutePath));
            var asked = at.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
            var days = asked["created"].Split("..").Select(day => DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var made = runs.Where(run => DateOnly.FromDateTime(run.Created.UtcDateTime) >= days[0] && DateOnly.FromDateTime(run.Created.UtcDateTime) <= days[1])
                .OrderByDescending(run => run.Created).ThenByDescending(run => run.Id).ToList();
            var page = made.Take(1000).Skip((int.Parse(asked["page"], System.Globalization.CultureInfo.InvariantCulture) - 1) * 100).Take(100);
            var listed = new JsonArray([.. page.Select(run => (JsonNode)new JsonObject
            {
                ["id"] = run.Id, ["run_attempt"] = run.Attempt, ["status"] = run.Status, ["conclusion"] = run.Conclusion,
                ["created_at"] = Moment(run.Created), ["updated_at"] = Moment(run.Updated), ["name"] = "night",
            })]);
            return Task.FromResult(Answer(new JsonObject { ["total_count"] = Total ?? (CapsTheCount ? Math.Min(made.Count, 1000) : made.Count), ["workflow_runs"] = listed }.ToJsonString()));
        }

        public static HttpResponseMessage Answer(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    static Dictionary<long, (int, string)> Store(params (long Run, int Attempt, string Status)[] rows) =>
        rows.ToDictionary(row => row.Run, row => (row.Attempt, row.Status));

    static Dictionary<long, (int, string)> Done(params long[] runs) => Store([.. runs.Select(run => (run, 1, "completed"))]);

    static async Task<(int Code, string Out, string Error, int Waited)> Run(GitHub github, IReadOnlyDictionary<long, (int, string)>? stored = null, Exception? broken = null)
    {
        using var output = new StringWriter { NewLine = "\n" };
        using var error = new StringWriter { NewLine = "\n" };
        var waited = 0;
        var code = await Lost.RunAsync(
            name => name switch { "PLATFORM_LIVE_REPOSITORY" => Repository, "PLATFORM_LOST_ACCEPTED" => AcceptedAt, _ => null },
            _ => broken is null ? Task.FromResult(stored ?? Done()) : Task.FromException<IReadOnlyDictionary<long, (int, string)>>(broken),
            output, error, github, Now, (_, _) => { waited++; return Task.CompletedTask; }, CancellationToken.None);
        return (code, output.ToString(), error.ToString(), waited);
    }

    const string Could = "Whether events were lost could not be checked: ";

    [Fact]
    public async Task All_stored_is_green_with_the_one_line()
    {
        var (code, output, error, _) = await Run(new GitHub(Ran(41), Ran(42)), Done(41, 42));
        Assert.Equal((0, "lost: runs at GitHub 2, stored 2, missing 0\n", ""), (code, output, error));
    }

    [Fact]
    public async Task A_run_that_is_not_there_is_red_and_named()
    {
        var (code, output, error, _) = await Run(new GitHub(Ran(41), Ran(43), Ran(42)), Done(41));
        Assert.Equal(1, code);
        Assert.Equal("lost: runs at GitHub 3, stored 1, missing 2\n", output);
        Assert.Equal("Events were lost. Finished runs of GitHub's that are not in the store: 42, 43.\n", error);
    }

    [Fact]
    public async Task An_empty_store_misses_every_run()
    {
        var (code, output, _, _) = await Run(new GitHub(Ran(41)), Done());
        Assert.Equal((1, "lost: runs at GitHub 1, stored 0, missing 1\n"), (code, output));
    }

    [Theory]
    [InlineData(1, "in_progress", 1)]
    [InlineData(1, "completed", 1)]
    [InlineData(2, "queued", 1)]
    [InlineData(3, "queued", 0)]
    public async Task The_attempt_and_the_end_count(int attempt, string status, int code)
    {
        var github = new GitHub(Ran(41, attempt: 2));
        Assert.Equal(code, (await Run(github, Store((41, attempt, status)))).Code);
    }

    [Fact]
    public async Task The_same_attempt_completed_is_stored()
    {
        Assert.Equal(0, (await Run(new GitHub(Ran(41, attempt: 2)), Store((41, 2, "completed")))).Code);
    }

    [Fact]
    public async Task What_has_not_finished_or_was_never_allowed_to_start_is_not_asked_for()
    {
        var github = new GitHub(Ran(41), Ran(42, status: "waiting"), Ran(43, status: "in_progress"), Ran(44, conclusion: "action_required"));
        var (code, output, _, _) = await Run(github, Done(41));
        Assert.Equal((0, "lost: runs at GitHub 1, stored 1, missing 0\n"), (code, output));
    }

    [Fact]
    public async Task Finished_between_an_hour_and_30_days_ago()
    {
        var github = new GitHub(Ran(41, Hours(1)), Ran(42, Hours(1) - TimeSpan.FromSeconds(1)), Ran(43, Days(30), made: Days(30)), Ran(44, Days(30) + TimeSpan.FromSeconds(1), made: Days(31)));
        var (_, output, error, _) = await Run(github);
        Assert.Equal("lost: runs at GitHub 2, stored 0, missing 2\n", output);
        Assert.Contains(": 41, 43.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_made_before_the_date_of_the_file_is_not_asked_for()
    {
        var since = new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var github = new GitHub(Ran(41, made: Now - since), Ran(42, made: Now - since + TimeSpan.FromSeconds(1)))
        {
            Accepted = """{"azure": {"since": "2027-01-10T00:00:00Z", "accepted": []}}""",
        };
        var (_, output, error, _) = await Run(github);
        Assert.Equal("lost: runs at GitHub 1, stored 0, missing 1\n", output);
        Assert.Contains(": 41.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_made_long_ago_that_finished_today_is_asked_for()
    {
        var long_ago = new GitHub(Ran(41, made: Days(95)), Ran(42));
        long_ago.Accepted = """{"azure": {"since": "2026-01-01T00:00:00Z", "accepted": []}}""";
        var (_, output, _, _) = await Run(long_ago, Done(42));
        Assert.Equal("lost: runs at GitHub 2, stored 1, missing 1\n", output);
        Assert.Contains($"created={Moment(Now - Days(95))[..10]}..{Moment(Now)[..10]}&", long_ago.Asked[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_accepted_loss_is_not_missing_and_a_later_attempt_is()
    {
        const string accepted = """{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 41, "attempt": 1, "why": "The receiver was off then."}]}}""";
        var (code, output, _, _) = await Run(new GitHub(Ran(41), Ran(42)) { Accepted = accepted }, Done(42));
        Assert.Equal((0, "lost: runs at GitHub 2, stored 1, missing 0, accepted 1\n"), (code, output));
        Assert.Equal(1, (await Run(new GitHub(Ran(41, attempt: 2)) { Accepted = accepted })).Code);
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{"aws": {"since": "2026-12-17T00:00:00Z", "accepted": []}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z"}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17", "accepted": []}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [], "more": 1}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 41, "why": "The receiver was off then."}]}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 41, "attempt": 1, "why": "short"}]}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 0, "attempt": 1, "why": "The receiver was off then."}]}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 41, "attempt": "1", "why": "The receiver was off then."}]}}""")]
    [InlineData("""{"azure": {"since": "2026-12-17T00:00:00Z", "accepted": [{"run": 41, "attempt": 1, "why": "The receiver was off then."}, {"run": 41, "attempt": 2, "why": "The receiver was off then."}]}}""")]
    [InlineData("""not JSON""")]
    public async Task A_file_of_accepted_losses_in_another_form_is_could_not_look(string file)
    {
        var (code, output, error, _) = await Run(new GitHub(Ran(41)) { Accepted = file }, Done(41));
        Assert.Equal((1, "", Could + "accepted-losses.json is not as it should be.\n"), (code, output, error));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 0)]
    [InlineData(HttpStatusCode.TooManyRequests, 0)]
    [InlineData(HttpStatusCode.MovedPermanently, 0)]
    [InlineData(HttpStatusCode.NotFound, 0)]
    [InlineData(HttpStatusCode.BadGateway, 2)]
    public async Task A_refusal_is_could_not_look_and_never_nothing_lost(HttpStatusCode status, int again)
    {
        var github = new GitHub(Ran(41)) { Instead = at => at.Host == "api.github.com" ? GitHub.Answer("""{"message": "secret-words"}""", status) : null };
        var (code, output, error, waited) = await Run(github, Done(41));
        Assert.Equal((1, "", again), (code, output, waited));
        Assert.StartsWith(Could + "GitHub ", error, StringComparison.Ordinal);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-words", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_network_that_fails_once_is_asked_again_and_one_that_stays_down_is_could_not_look()
    {
        var failures = 1;
        var once = new GitHub(Ran(41)) { Instead = _ => failures-- > 0 ? throw new HttpRequestException("x") : null };
        Assert.Equal(0, (await Run(once, Done(41))).Code);
        var (code, _, error, waited) = await Run(new GitHub(Ran(41)) { Instead = _ => throw new HttpRequestException("secret-words") }, Done(41));
        Assert.Equal((1, Could + "GitHub did not answer.\n", 2), (code, error, waited));
    }

    [Fact]
    public async Task An_answer_that_takes_too_long_is_could_not_look()
    {
        var (code, _, error, _) = await Run(new GitHub(Ran(41)) { Instead = _ => throw new TaskCanceledException() }, Done(41));
        Assert.Equal((1, Could + "GitHub did not answer.\n"), (code, error));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"total_count": 1, "workflow_runs": [{"id": 41}]}""")]
    [InlineData("""<html>""")]
    [InlineData("""{"total_count": 1, "workflow_runs": [{"id": 41, "run_attempt": 1, "status": "completed", "conclusion": "success", "created_at": "yesterday", "updated_at": "today"}]}""")]
    public async Task An_answer_in_another_form_is_could_not_look(string answer)
    {
        var (code, output, error, _) = await Run(new GitHub { Instead = at => at.Host == "api.github.com" ? GitHub.Answer(answer) : null });
        Assert.Equal((1, ""), (code, output));
        Assert.StartsWith(Could + "GitHub did not say its runs (", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_list_is_could_not_look()
    {
        var (code, output, error, _) = await Run(new GitHub());
        Assert.Equal((1, "", Could + "GitHub named no run at all.\n"), (code, output, error));
    }

    [Fact]
    public async Task A_partial_list_is_could_not_look()
    {
        var (code, output, error, _) = await Run(new GitHub(Ran(41)) { Total = 3 }, Done(41));
        Assert.Equal((1, "", Could + "GitHub gave 1 runs of 3.\n"), (code, output, error));
    }

    [Fact]
    public async Task A_second_page_that_is_refused_is_could_not_look()
    {
        var github = new GitHub([.. Enumerable.Range(1, 150).Select(id => Ran(id))])
        {
            Instead = at => at.Query.EndsWith("&page=2", StringComparison.Ordinal) ? GitHub.Answer("", HttpStatusCode.Forbidden) : null,
        };
        var (code, output, error, _) = await Run(github, Done());
        Assert.Equal((1, ""), (code, output));
        Assert.Contains("GitHub refused", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task All_pages_are_read_and_more_than_1000_runs_are_asked_for_in_halves()
    {
        var runs = Enumerable.Range(1, 2500).Select(id => Ran(id, Hours(2 + id % 96))).ToArray();
        var github = new GitHub(runs);
        var (code, output, _, _) = await Run(github, Done([.. runs.Select(run => run.Id)]));
        Assert.Equal((0, "lost: runs at GitHub 2500, stored 2500, missing 0\n"), (code, output));
        Assert.True(github.Asked.Count < 50, $"{github.Asked.Count}");
    }

    [Fact]
    public async Task A_count_that_stops_at_1000_does_not_hide_the_oldest_runs()
    {
        var runs = Enumerable.Range(1, 1500).Select(id => Ran(id, Hours(2 + id % 96))).ToArray();
        var (code, output, _, _) = await Run(new GitHub(runs) { CapsTheCount = true }, Done([.. runs.Select(run => run.Id)]));
        Assert.Equal((0, "lost: runs at GitHub 1500, stored 1500, missing 0\n"), (code, output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_day_with_1000_runs_or_more_is_could_not_look(bool capped)
    {
        var runs = Enumerable.Range(1, 1001).Select(id => Ran(id)).ToArray();
        var (code, output, error, _) = await Run(new GitHub(runs) { CapsTheCount = capped }, Done([.. runs.Select(run => run.Id)]));
        Assert.Equal((1, "", Could + "GitHub gives at most 1000 runs of one day, and there are that many or more.\n"), (code, output, error));
    }

    [Fact]
    public async Task Since_the_date_of_the_file_few_questions_are_asked()
    {
        var github = new GitHub([.. Enumerable.Range(1, 184).Select(id => Ran(id))]);
        await Run(github, Done([.. Enumerable.Range(1, 184).Select(id => (long)id)]));
        Assert.Equal(2, github.Asked.Count(at => at.Host == "api.github.com"));
    }

    [Fact]
    public async Task A_store_that_cannot_be_read_is_could_not_look_and_says_only_the_kind()
    {
        var (code, output, error, _) = await Run(new GitHub(Ran(41)), broken: new TimeoutException("Host=secret-words"));
        Assert.Equal((1, "", Could + "the store could not be read (TimeoutException).\n"), (code, output, error));
    }

    [Theory]
    [InlineData(null, AcceptedAt, "PLATFORM_LIVE_REPOSITORY")]
    [InlineData("oplf-svg/cloud-labs/../x", AcceptedAt, "PLATFORM_LIVE_REPOSITORY")]
    [InlineData("oplf-svg/..", AcceptedAt, "PLATFORM_LIVE_REPOSITORY")]
    [InlineData(Repository, null, "PLATFORM_LOST_ACCEPTED")]
    [InlineData(Repository, "http://raw.githubusercontent.com/a", "PLATFORM_LOST_ACCEPTED")]
    [InlineData(Repository, "https://example.com/accepted-losses.json", "PLATFORM_LOST_ACCEPTED")]
    public async Task Without_its_settings_it_does_not_start(string? repository, string? accepted, string named)
    {
        using var nothing = new StringWriter();
        var github = new GitHub();
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => Lost.RunAsync(
            name => name == "PLATFORM_LIVE_REPOSITORY" ? repository : accepted,
            _ => Task.FromResult<IReadOnlyDictionary<long, (int, string)>>(Done()), nothing, nothing, github, Now, (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Contains(named, problem.Message, StringComparison.Ordinal);
        Assert.Empty(github.Asked);
    }
}
