using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Platform.Data;

/// <summary>
/// The program "lost": whether an event of GitHub's was lost. The finished runs that GitHub lists, against the runs that are in
/// this database. `once` cannot see a delivery that never got in. A database that takes only its cloud's own addresses is asked
/// from beside it, so this program asks GitHub itself, without a token, and reads as the look's role.
///
/// The rules are those of cloud-labs, bootstrap/scripts/lost.py, and a change there belongs here too. A run is right when it is
/// here with the same attempt and as completed, or with a newer attempt. Not looked at: a run that finished less than an hour
/// ago or more than 30 days ago, one made before "since" in cloud-labs' accepted-losses.json, and one that nobody allowed to
/// start (action_required). A loss that stands in that file, up to its attempt, is not missing.
///
/// Exit code 0: nothing is missing. 1: runs are missing, or nobody could tell; the log says which. Only numbers are written.
/// </summary>
public static partial class Lost
{
    const string Raw = "https://raw.githubusercontent.com/";
    const string Cloud = "azure";
    const int Most = 1000, Page = 100, Tries = 3;

    static readonly TimeSpan Fresh = TimeSpan.FromHours(1), Window = TimeSpan.FromDays(30);
    // GitHub filters by the day a run was made. A run can be started again for 30 days and then wait 30 days for a person's yes.
    static readonly TimeSpan Back = TimeSpan.FromDays(95);
    static readonly TimeSpan Apart = TimeSpan.FromSeconds(10), OneAnswer = TimeSpan.FromSeconds(10), All = TimeSpan.FromSeconds(200);

    /// <summary>Nobody could tell. The message holds only fixed words, numbers and the names of kinds of errors.</summary>
    sealed class Untold(string message) : Exception(message);

    sealed record Listed(long Id, int Attempt, string Status, string? Conclusion, DateTimeOffset Created, DateTimeOffset Updated);

    /// <summary>The runs of one repository that are in the database (db/lost.sql).</summary>
    public static async Task<IReadOnlyDictionary<long, (int Attempt, string Status)>> StoredAsync(NpgsqlDataSource source, string repository, CancellationToken stop)
    {
        await using var command = source.CreateCommand(Sql.Read("lost.sql"));
        command.Parameters.Add(new() { Value = repository });
        await using var reader = await command.ExecuteReaderAsync(stop);
        var runs = new Dictionary<long, (int, string)>();
        while (await reader.ReadAsync(stop))
            runs.Add(reader.GetInt64(0), (reader.GetInt32(1), reader.GetString(2)));
        return runs;
    }

    /// <summary>Looks, says the numbers, and gives the exit code.</summary>
    public static async Task<int> RunAsync(Func<string, string?> setting, TextWriter output, TextWriter error, CancellationToken stop)
    {
        await using var source = Database.Open(setting, "lost");
        using var web = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.All };
        return await RunAsync(setting, cancel => StoredAsync(source, Repository(setting), cancel), output, error, web, DateTimeOffset.UtcNow, Task.Delay, stop);
    }

    internal static async Task<int> RunAsync(
        Func<string, string?> setting, Func<CancellationToken, Task<IReadOnlyDictionary<long, (int Attempt, string Status)>>> stored,
        TextWriter output, TextWriter error, HttpMessageHandler web, DateTimeOffset now, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken stop)
    {
        var repository = Repository(setting);
        var acceptedAt = setting("PLATFORM_LOST_ACCEPTED") is { } address && address.StartsWith(Raw, StringComparison.Ordinal)
            ? new Uri(address)
            : throw new InvalidOperationException($"PLATFORM_LOST_ACCEPTED has to be the address of accepted-losses.json, beginning with {Raw}.");

        // A time of its own for the whole look, so that it can still say why before the job is cut off.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(All);
        using var http = new HttpClient(web, disposeHandler: false) { Timeout = OneAnswer, MaxResponseContentBufferSize = 32 * 1024 * 1024 };
        http.DefaultRequestHeaders.Add("User-Agent", "webhook-platform-lost");
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        var asking = new Asking(http, wait, limit.Token);

        List<Listed> finished;
        Dictionary<long, int> allowed;
        IReadOnlyDictionary<long, (int Attempt, string Status)> there;
        var what = "GitHub did not say its runs";
        try
        {
            var file = await asking.GetAsync(acceptedAt);
            (var since, allowed) = Accepted(file);
            finished = await FinishedAsync(asking, repository, since, now);
            what = "the store could not be read";
            there = await stored(limit.Token);
        }
        catch (Exception problem) when (!stop.IsCancellationRequested)
        {
            var why = problem switch
            {
                Untold => problem.Message,
                OperationCanceledException when limit.IsCancellationRequested => "it took too long.",
                _ => $"{what} ({problem.GetType().Name}).",
            };
            await error.WriteLineAsync($"Whether events were lost could not be checked: {why}");
            return 1;
        }

        var absent = finished.Where(run => !(there.TryGetValue(run.Id, out var row) && (row.Attempt > run.Attempt || (row.Attempt == run.Attempt && row.Status == "completed")))).ToList();
        var missing = absent.Where(run => run.Attempt > allowed.GetValueOrDefault(run.Id)).Select(run => run.Id).Order().ToList();
        var waived = absent.Count - missing.Count;
        await output.WriteLineAsync($"lost: runs at GitHub {finished.Count}, stored {finished.Count - absent.Count}, missing {missing.Count}" + (waived > 0 ? $", accepted {waived}" : ""));
        if (missing.Count == 0)
            return 0;
        await error.WriteLineAsync($"Events were lost. Finished runs of GitHub's that are not in the store: {string.Join(", ", missing)}.");
        return 1;
    }

    static string Repository(Func<string, string?> setting) =>
        setting("PLATFORM_LIVE_REPOSITORY") is { } name && RepositoryForm().IsMatch(name)
            ? name
            : throw new InvalidOperationException("PLATFORM_LIVE_REPOSITORY has to be the repository whose runs are looked for, as owner/name.");

    /// <summary>The same question again when the network or GitHub's server failed. A refusal is not asked again.</summary>
    sealed class Asking(HttpClient http, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken stop)
    {
        public async Task<byte[]> GetAsync(Uri address)
        {
            var status = 0;
            for (var left = Tries - 1; left >= 0; left--)
            {
                try
                {
                    using var response = await http.GetAsync(address, stop);
                    if (response.StatusCode == HttpStatusCode.OK)
                        return await response.Content.ReadAsByteArrayAsync(stop);
                    status = (int)response.StatusCode;
                    if (status < 500)
                        throw new Untold($"GitHub refused the question ({status}). Without a token it answers 60 an hour for one address.");
                }
                catch (Exception problem) when (problem is HttpRequestException or OperationCanceledException && !stop.IsCancellationRequested)
                {
                    status = 0;
                }

                if (left > 0)
                    await wait(Apart, stop);
            }

            throw new Untold(status == 0 ? "GitHub did not answer." : $"GitHub did not answer, only an error ({status}).");
        }
    }

    /// <summary>The first moment that counts, and for each accepted run the last attempt whose loss is accepted.</summary>
    static (DateTimeOffset Since, Dictionary<long, int> Allowed) Accepted(byte[] file)
    {
        try
        {
            using var json = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var part = json.RootElement.GetProperty(Cloud);
            var runs = new Dictionary<long, int>();
            if (!Names(part, "accepted", "since"))
                throw new FormatException();
            foreach (var entry in part.GetProperty("accepted").EnumerateArray())
            {
                if (!Names(entry, "attempt", "run", "why") || entry.GetProperty("why").GetString()!.Trim().Length < 10)
                    throw new FormatException();
                long run = entry.GetProperty("run").GetInt64();
                var attempt = entry.GetProperty("attempt").GetInt32();
                if (run < 1 || attempt < 1)
                    throw new FormatException();
                runs.Add(run, attempt);
            }

            return (Moment(part.GetProperty("since")), runs);
        }
        catch (Exception problem) when (problem is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or NullReferenceException)
        {
            throw new Untold("accepted-losses.json is not as it should be.");
        }

        static bool Names(JsonElement element, params string[] names) => element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(names);
    }

    static DateTimeOffset Moment(JsonElement value) =>
        DateTimeOffset.ParseExact(value.GetString()!, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>The runs that have to be in the store.</summary>
    static async Task<List<Listed>> FinishedAsync(Asking asking, string repository, DateTimeOffset since, DateTimeOffset now)
    {
        var first = DateOnly.FromDateTime((since > now - Back ? since : now - Back).UtcDateTime);
        var found = await AskedAsync(asking, repository, first, DateOnly.FromDateTime(now.UtcDateTime));
        if (found.Count == 0)
            throw new Untold("GitHub named no run at all.");
        return [.. found.Values.Where(run => run.Status == "completed" && run.Conclusion != "action_required" && run.Created >= since && run.Updated >= now - Window && run.Updated <= now - Fresh)];
    }

    /// <summary>Every run made from the day <paramref name="first"/> to the day <paramref name="last"/>, as GitHub gives them.</summary>
    static async Task<Dictionary<long, Listed>> AskedAsync(Asking asking, string repository, DateOnly first, DateOnly last)
    {
        var found = new Dictionary<long, Listed>();
        int? total = null;
        for (var page = 1; page <= Most / Page; page++)
        {
            var address = string.Create(CultureInfo.InvariantCulture, $"https://api.github.com/repos/{repository}/actions/runs?created={first:yyyy-MM-dd}..{last:yyyy-MM-dd}&per_page={Page}&page={page}");
            using var json = JsonDocument.Parse(await asking.GetAsync(new Uri(address)));
            if (total is null)
            {
                total = json.RootElement.GetProperty("total_count").GetInt32();
                // GitHub gives at most 1000 runs to one question, and its count may stop there too: then nobody knows how many there are.
                if (total >= Most && first == last)
                    throw new Untold($"GitHub gives at most {Most} runs of one day, and there are that many or more.");
                if (total >= Most)
                {
                    var middle = first.AddDays((last.DayNumber - first.DayNumber) / 2);
                    var both = await AskedAsync(asking, repository, first, middle);
                    foreach (var (id, run) in await AskedAsync(asking, repository, middle.AddDays(1), last))
                        both[id] = run;
                    return both;
                }
            }

            var listed = json.RootElement.GetProperty("workflow_runs");
            foreach (var run in listed.EnumerateArray())
            {
                var id = run.GetProperty("id").GetInt64();
                found[id] = new Listed(
                    id, run.GetProperty("run_attempt").GetInt32(), run.GetProperty("status").GetString()!, run.GetProperty("conclusion").GetString(),
                    Moment(run.GetProperty("created_at")), Moment(run.GetProperty("updated_at")));
            }

            if (found.Count >= total || listed.GetArrayLength() == 0)
                break;
        }

        return found.Count >= total ? found : throw new Untold($"GitHub gave {found.Count} runs of {total}.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,39}/(?!\.{1,2}\z)[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex RepositoryForm();
}
