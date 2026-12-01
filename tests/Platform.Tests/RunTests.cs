using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Platform.Core;
using Xunit;

namespace Platform.Tests;

/// <summary>What is read of GitHub's "workflow_run" events, and what is not. Without a database.</summary>
public class RunTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    static Run? Read(JsonNode body) => Run.Read(Encoding.UTF8.GetBytes(body.ToJsonString()), Now);

    static string Refused(JsonNode body) => Assert.Throws<UnreadableException>(() => Run.Read(Encoding.UTF8.GetBytes(body.ToJsonString()), Now)).Message;

    static JsonNode Change(Action<JsonNode> change)
    {
        var body = GitHubEvents.Run();
        change(body);
        return body;
    }

    [Fact]
    public void A_run_that_is_over()
    {
        var run = Read(GitHubEvents.Run(status: "completed", conclusion: "failure", attempt: 2))!;
        Assert.Equal(new Run("oplf-svg/cloud-labs", 46147271160, 2, "nightly-destroy", "schedule", "completed", "failure",
            DateTimeOffset.Parse("2026-12-01T02:17:41Z", CultureInfo.InvariantCulture), DateTimeOffset.Parse("2026-12-01T02:17:44Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-12-01T02:21:09Z", CultureInfo.InvariantCulture)), run);
    }

    [Fact]
    public void A_run_that_has_not_started()
    {
        var run = Read(Change(body => body["workflow_run"]!["run_started_at"] = null))!;
        Assert.Equal("in_progress", run.Status);
        Assert.Null(run.StartedAt);
        Assert.Null(run.Conclusion);
    }

    [Fact]
    public void GitHub_s_ping_changes_nothing() =>
        Assert.Null(Read(JsonNode.Parse("""{"zen":"Design for failure.","hook_id":1,"hook":{"type":"Repository"},"repository":{"full_name":"oplf-svg/cloud-labs"}}""")!));

    [Fact]
    public void All_that_is_not_known_is_passed_over()
    {
        var body = Change(body =>
        {
            body["sender"] = JsonNode.Parse("""{"login":"someone","html_url":"https://example.com/<script>"}""");
            body["workflow_run"]!["head_commit"] = JsonNode.Parse("""{"message":"anything at all\n‮","author":{"name":"x"}}""");
        });
        Assert.Equal("nightly-destroy", Read(body)!.Workflow);
    }

    [Theory]
    [InlineData("workflow_run.status", "unknown", "status")]
    [InlineData("workflow_run.status", "Completed", "status")]
    [InlineData("workflow_run.conclusion", "great", "conclusion")]
    [InlineData("workflow_run.id", "1", "id")]
    [InlineData("workflow_run.id", 0, "id")]
    [InlineData("workflow_run.id", -5, "id")]
    [InlineData("workflow_run.run_attempt", 0, "run_attempt")]
    [InlineData("workflow_run.run_attempt", 1001, "run_attempt")]
    [InlineData("workflow_run.event", "Schedule", "event")]
    [InlineData("workflow_run.event", "push;", "event")]
    [InlineData("workflow_run.name", "", "name")]
    [InlineData("workflow_run.name", " nightly", "name")]
    [InlineData("workflow_run.name", "night\u0007ly", "name")]
    [InlineData("workflow_run.name", "night‮ly", "name")]
    [InlineData("workflow_run.name", "night​ly", "name")]
    [InlineData("workflow_run.created_at", "2026-12-01T02:17:41+01:00", "created_at")]
    [InlineData("workflow_run.created_at", "2026-12-01 02:17:41", "created_at")]
    [InlineData("workflow_run.updated_at", "yesterday", "updated_at")]
    [InlineData("repository.full_name", "cloud-labs", "repository")]
    [InlineData("repository.full_name", "oplf-svg/cloud labs", "repository")]
    [InlineData("repository.full_name", "a/b/c", "repository")]
    public void A_field_in_another_form_is_refused(string path, object value, string field)
    {
        var body = Change(body =>
        {
            var parts = path.Split('.');
            body[parts[0]]![parts[1]] = value switch
            {
                string text => JsonValue.Create(text),
                int number => JsonValue.Create(number),
                _ => throw new ArgumentException(path),
            };
        });
        Assert.Equal($"missing or wrong: {field}", Refused(body));
    }

    [Fact]
    public void A_run_of_a_fork_is_marked()
    {
        Assert.False(Read(GitHubEvents.Run())!.FromFork);
        Assert.True(Read(GitHubEvents.Run(fork: "someone/cloud-labs"))!.FromFork);
        Assert.True(Read(Change(body => body["workflow_run"]!.AsObject().Remove("head_repository")))!.FromFork);
        Assert.True(Read(Change(body => body["workflow_run"]!["head_repository"] = null))!.FromFork);
    }

    [Fact]
    public void A_moment_more_than_an_hour_ahead_is_refused()
    {
        Assert.NotNull(Read(Change(body => body["workflow_run"]!["updated_at"] = "2026-12-01T13:00:00Z")));
        Assert.Equal("missing or wrong: updated_at", Refused(Change(body => body["workflow_run"]!["updated_at"] = "2026-12-01T13:00:01Z")));
        Assert.Equal("missing or wrong: created_at", Refused(Change(body => body["workflow_run"]!["created_at"] = "9999-12-31T23:59:59Z")));
    }

    [Fact]
    public void A_name_with_an_emoji_is_read_and_half_a_character_is_not()
    {
        Assert.Equal("deploy 🚀", Read(Change(body => body["workflow_run"]!["name"] = "deploy 🚀"))!.Workflow);
        var half = GitHubEvents.Run().ToJsonString().Replace("\"name\":\"nightly-destroy\"", "\"name\":\"night\\ud83dly\"", StringComparison.Ordinal);
        // The reader of JSON refuses it already, before the name is looked at.
        Assert.Equal("not text", Assert.Throws<UnreadableException>(() => Run.Read(Encoding.UTF8.GetBytes(half), Now)).Message);
    }

    [Fact]
    public void A_name_of_100_characters_is_read_and_one_of_101_is_not()
    {
        Assert.Equal(100, Read(Change(body => body["workflow_run"]!["name"] = new string('n', 100)))!.Workflow.Length);
        Assert.Equal("missing or wrong: name", Refused(Change(body => body["workflow_run"]!["name"] = new string('n', 101))));
    }

    [Fact]
    public void Over_means_with_an_end_and_not_over_means_without()
    {
        Assert.Equal("missing or wrong: conclusion", Refused(GitHubEvents.Run(status: "completed", conclusion: null)));
        Assert.Equal("missing or wrong: conclusion", Refused(GitHubEvents.Run(status: "in_progress", conclusion: "success")));
    }

    [Fact]
    public void What_is_missing_is_refused()
    {
        foreach (var field in new[] { "id", "run_attempt", "name", "event", "status", "created_at", "updated_at", "run_started_at", "conclusion" })
            Assert.StartsWith("missing or wrong", Refused(Change(body => body["workflow_run"]!.AsObject().Remove(field))), StringComparison.Ordinal);
        Assert.Equal("not a run of a workflow", Refused(Change(body => body.AsObject().Remove("repository"))));
        Assert.Equal("not a run of a workflow", Refused(Change(body => body.AsObject().Remove("workflow_run"))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("\"workflow_run\"")]
    [InlineData("""{"workflow_run":1,"repository":{}}""")]
    [InlineData("""{"zen":"x"}""")]
    [InlineData("""{"type":"order.placed","order":"N-1","sku":"BOX-S","quantity":1,"cents":1,"placed_at":"2026-11-24T10:00:00Z"}""")]
    public void What_is_no_run_is_refused(string text) =>
        Assert.Throws<UnreadableException>(() => Run.Read(Encoding.UTF8.GetBytes(text), Now));

    [Fact]
    public void A_name_that_stands_twice_is_refused()
    {
        var text = GitHubEvents.Run().ToJsonString().Replace("\"status\":", "\"status\":\"queued\",\"status\":", StringComparison.Ordinal);
        Assert.Equal("not JSON, or a name in it stands twice", Assert.Throws<UnreadableException>(() => Run.Read(Encoding.UTF8.GetBytes(text), Now)).Message);
    }

    [Fact]
    public void Text_that_is_not_UTF8_is_refused() =>
        Assert.Throws<UnreadableException>(() => Run.Read(Encoding.UTF8.GetBytes(GitHubEvents.Run().ToJsonString()).Concat(new byte[] { 0xff }).ToArray(), Now));
}
