using Npgsql;
using NpgsqlTypes;

namespace Platform.Data;

/// <summary>One run as the page "live" gets it.</summary>
public sealed record LiveRun(
    long Run, int Attempt, string Workflow, string Event, string Status, string? Conclusion, DateTime CreatedAt, DateTime? StartedAt, DateTime UpdatedAt);

/// <summary>Reads the newest runs of one repository. It only reads.</summary>
public sealed class Live(NpgsqlDataSource source)
{
    readonly string _live = Sql.Read("live.sql");

    public async Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken stop)
    {
        await using var command = source.CreateCommand(_live);
        command.Parameters.Add(new NpgsqlParameter("repository", NpgsqlDbType.Text) { Value = repository });
        await using var reader = await command.ExecuteReaderAsync(stop);
        var runs = new List<LiveRun>();
        while (await reader.ReadAsync(stop))
        {
            runs.Add(new LiveRun(
                reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetDateTime(7), reader.GetDateTime(8)));
        }

        return runs;
    }
}
