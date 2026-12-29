using Npgsql;

namespace Platform.Data;

/// <summary>Three numbers of the claim `once`: runs, runs whose seen is the number of their done deliveries, mismatches.</summary>
public sealed record OnceCount(long Runs, long Equal, long Mismatches)
{
    /// <summary>Not without a run: a count that checked nothing must not look like one that holds.</summary>
    public bool Holds => Runs > 0 && Mismatches == 0;

    /// <summary>Only the numbers: the job's log says nothing of a run or a delivery.</summary>
    public override string ToString() => $"runs checked {Runs}, seen==stored {Equal}, mismatches {Mismatches}";
}

/// <summary>Counts `once` (db/once.sql). It only reads, in one statement, so all three numbers are of one moment.</summary>
public static class Once
{
    public static async Task<OnceCount> CountAsync(NpgsqlDataSource source, CancellationToken stop)
    {
        await using var command = source.CreateCommand(Sql.Read("once.sql"));
        await using var reader = await command.ExecuteReaderAsync(stop);
        if (!await reader.ReadAsync(stop))
            throw new InvalidOperationException("db/once.sql gave no row.");
        return new OnceCount(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }
}
