using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Platform.Core;

/// <summary>
/// One run of a workflow, as GitHub tells it in a "workflow_run" event. Only these fields are read, each from a fixed form;
/// the rest of GitHub's long message is passed over. Whoever shows it may still not trust it as HTML.
/// </summary>
public sealed record Run(
    string Repository, long Id, int Attempt, string Workflow, string Event, string Status, string? Conclusion,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset UpdatedAt, bool FromFork = false) : IEvent
{
    static readonly FrozenSet<string> Statuses = FrozenSet.Create(StringComparer.Ordinal, "requested", "queued", "pending", "waiting", "in_progress", "completed");

    static readonly FrozenSet<string> Conclusions = FrozenSet.Create(
        StringComparer.Ordinal, "success", "failure", "neutral", "cancelled", "skipped", "timed_out", "action_required", "stale", "startup_failure");

    /// <summary>
    /// Reads the body. Returns null for GitHub's ping, which it sends once when the hook is made, and which changes nothing.
    /// The reasons never repeat anything that stood in it.
    /// </summary>
    public static Run? Read(ReadOnlyMemory<byte> body, DateTimeOffset now)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
        }
        catch (Exception problem) when (problem is JsonException or InvalidOperationException)
        {
            throw new UnreadableException("not JSON, or a name in it stands twice");
        }

        using (json)
        {
            try
            {
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new UnreadableException("not an object");
                if (!root.TryGetProperty("workflow_run", out var run))
                {
                    if (root.TryGetProperty("zen", out _) && root.TryGetProperty("hook_id", out _))
                        return null;
                    throw new UnreadableException("not a run of a workflow");
                }

                if (run.ValueKind != JsonValueKind.Object || !root.TryGetProperty("repository", out var repository) || repository.ValueKind != JsonValueKind.Object)
                    throw new UnreadableException("not a run of a workflow");
                var status = Text(run, "status");
                var conclusion = run.TryGetProperty("conclusion", out var value) && value.ValueKind == JsonValueKind.Null ? null : Text(run, "conclusion");
                if (!Statuses.Contains(status))
                    throw Wrong("status");
                if (conclusion is not null && !Conclusions.Contains(conclusion))
                    throw Wrong("conclusion");
                // A run that is over has an end, and one that is not has none.
                if ((status == "completed") != (conclusion is not null))
                    throw Wrong("conclusion");
                var name = RepositoryName(Text(repository, "full_name"));
                // A pull request from a fork runs its own workflow files, with any name it likes. It is kept, and never shown.
                var fromFork = !run.TryGetProperty("head_repository", out var head) || head.ValueKind != JsonValueKind.Object
                    || !head.TryGetProperty("full_name", out var headName) || headName.ValueKind != JsonValueKind.String || headName.GetString() != name;
                return new Run(
                    name, Whole(run, "id", 1, long.MaxValue), (int)Whole(run, "run_attempt", 1, 1000),
                    Name(Text(run, "name")), EventName(Text(run, "event")), status, conclusion,
                    Moment(run, "created_at", now), run.TryGetProperty("run_started_at", out var started) && started.ValueKind == JsonValueKind.Null ? null : Moment(run, "run_started_at", now),
                    Moment(run, "updated_at", now), fromFork);
            }
            catch (InvalidOperationException)
            {
                throw new UnreadableException("not text");
            }
        }
    }

    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Wrong(name);

    static long Whole(JsonElement element, string name, long least, long most) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= least && number <= most
            ? number
            : throw Wrong(name);

    // A moment in the future would hold a run for ever: nothing could come after it. An hour of GitHub's clock is allowed.
    static DateTimeOffset Moment(JsonElement element, string name, DateTimeOffset now) =>
        DateTimeOffset.TryParseExact(Text(element, name), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var moment)
        && moment <= now.AddHours(1)
            ? moment
            : throw Wrong(name);

    /// <summary>
    /// The name of the workflow: 1 to 100 characters, none of them a control or format character (which can hide or turn text),
    /// and no half of a character. A name with an emoji is fine.
    /// </summary>
    static string Name(string text) =>
        text.Length is > 0 and <= 100 && text.Trim() == text && text.EnumerateRunes().All(rune =>
            rune != Rune.ReplacementChar && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse))
            ? text
            : throw Wrong("name");

    static string EventName(string text) =>
        text.Length is > 0 and <= 40 && text.All(c => char.IsAsciiLetterLower(c) || c is '_') ? text : throw Wrong("event");

    static string RepositoryName(string text)
    {
        var parts = text.Split('/');
        return parts.Length == 2 && parts.All(part => part.Length is > 0 and <= 100 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            ? text
            : throw Wrong("repository");
    }

    static UnreadableException Wrong(string name) => new($"missing or wrong: {name}");
}
