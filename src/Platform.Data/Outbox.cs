using System.Buffers;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Core;

namespace Platform.Data;

/// <summary>A telling that one sender has for a while. The token says which sender.</summary>
public sealed record Telling(Guid Id, string Feed, string EventId, byte[] Body, int Attempt, Guid Token);

/// <summary>The five statements of the tellings in db/. What they have to hold stands in docs/contract-telling.md.</summary>
public sealed class Outbox(NpgsqlDataSource source)
{
    readonly Lazy<string> _take = new(() => Sql.Read("take_telling.sql"));
    readonly Lazy<string> _told = new(() => Sql.Read("told.sql"));
    readonly Lazy<string> _again = new(() => Sql.Read("tell_again.sql"));
    readonly Lazy<string> _aside = new(() => Sql.Read("tell_aside.sql"));

    readonly Lazy<string> _ready = new(() => Sql.Read("tell_ready.sql"));
    readonly Lazy<string> _there = new(() => Sql.Read("tell_there.sql"));
    readonly Lazy<string> _counts = new(() => Sql.Read("telling_counts.sql"));
    readonly Lazy<string> _orphans = new(() => Sql.Read("tell_orphans.sql"));

    /// <summary>Reads the statements, so that a missing one stops the start and not the first telling.</summary>
    public void ReadyToTell() => _ = (_take.Value, _told.Value, _again.Value, _aside.Value, _ready.Value);

    /// <summary>What a receiver reads. Made once for each verdict, so that it is the same at each try.</summary>
    public static byte[] Body(string shop, string feed, Order order, Verdict verdict)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", "order.decided");
            json.WriteString("shop", shop);
            json.WriteString("feed", feed);
            json.WriteString("order", order.Number);
            json.WriteString("verdict", verdict.Says);
            if (verdict.Offered is { } offered)
                json.WriteNumber("offered", offered);
            if (order.InsteadOf is { } insteadOf)
                json.WriteString("instead_of", insteadOf);
            json.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>One telling of the feed that is due, for <paramref name="lease"/>, or null.</summary>
    public async Task<Telling?> TakeAsync(string feed, TimeSpan lease, int maxAttempts)
    {
        var token = Guid.NewGuid();
        await using var command = source.CreateCommand(_take.Value);
        Add(command, "feed", NpgsqlDbType.Text, feed);
        Add(command, "token", NpgsqlDbType.Uuid, token);
        Add(command, "lease", NpgsqlDbType.Interval, lease);
        Add(command, "max_attempts", NpgsqlDbType.Integer, maxAttempts);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        var telling = new Telling(reader.GetGuid(0), feed, reader.GetString(1), reader.GetFieldValue<byte[]>(2), reader.GetInt32(3), token);
        return await reader.ReadAsync() ? throw new InvalidOperationException("take_telling.sql returned more than one row.") : telling;
    }

    /// <summary>Marks it as told, if this sender still has it.</summary>
    public async Task<bool> ToldAsync(Telling telling)
    {
        await using var command = source.CreateCommand(_told.Value);
        Add(command, "id", NpgsqlDbType.Uuid, telling.Id);
        Add(command, "token", NpgsqlDbType.Uuid, telling.Token);
        return await command.ExecuteNonQueryAsync() switch
        {
            1 => true,
            0 => false,
            _ => throw new InvalidOperationException("told.sql did not change one row or none."),
        };
    }

    /// <summary>Gives it back for later, if this sender still has it. Returns its new state, or null.</summary>
    public async Task<string?> AgainAsync(Telling telling, string reason, TimeSpan delay, int maxAttempts)
    {
        await using var command = source.CreateCommand(_again.Value);
        Add(command, "id", NpgsqlDbType.Uuid, telling.Id);
        Add(command, "token", NpgsqlDbType.Uuid, telling.Token);
        Add(command, "reason", NpgsqlDbType.Text, reason);
        Add(command, "delay", NpgsqlDbType.Interval, delay);
        Add(command, "max_attempts", NpgsqlDbType.Integer, maxAttempts);
        return (string?)await command.ExecuteScalarAsync();
    }

    /// <summary>Sets aside what has no try left and no sender, and returns it, so that somebody can say so.</summary>
    public async Task<List<Aside>> SetAsideAsync(string feed, int maxAttempts)
    {
        await using var command = source.CreateCommand(_aside.Value);
        Add(command, "feed", NpgsqlDbType.Text, feed);
        Add(command, "max_attempts", NpgsqlDbType.Integer, maxAttempts);
        await using var reader = await command.ExecuteReaderAsync();
        var aside = new List<Aside>();
        while (await reader.ReadAsync())
            aside.Add(new Aside(feed, reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        return aside;
    }

    /// <summary>Why tellings cannot be written here, as PostgreSQL's code, or null when they can.</summary>
    public async Task<string?> WhyNotReadyAsync()
    {
        await using var command = source.CreateCommand(_ready.Value);
        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException problem) when (Teller.SaysMissing(problem))
        {
            return problem.SqlState;
        }
    }

    /// <summary>Whether there is a table of tellings that can be read.</summary>
    public async Task<bool> ThereAsync()
    {
        await using var command = source.CreateCommand(_there.Value);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Per feed and state, what waits for a feed that is not in <paramref name="known"/>, and what is set aside.</summary>
    public async Task<List<(string Feed, string State, long Count)>> CountsAsync(string[] known)
    {
        await using var command = source.CreateCommand(_counts.Value);
        Add(command, "known", NpgsqlDbType.Array | NpgsqlDbType.Text, known);
        await using var reader = await command.ExecuteReaderAsync();
        var counts = new List<(string, string, long)>();
        while (await reader.ReadAsync())
            counts.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return counts;
    }

    /// <summary>Sets aside what nobody here can send and nobody else has touched for <paramref name="patience"/>.</summary>
    public async Task<List<Aside>> SetAsideOrphansAsync(string[] known, TimeSpan patience, string reason)
    {
        await using var command = source.CreateCommand(_orphans.Value);
        Add(command, "known", NpgsqlDbType.Array | NpgsqlDbType.Text, known);
        Add(command, "patience", NpgsqlDbType.Interval, patience);
        Add(command, "reason", NpgsqlDbType.Text, reason);
        await using var reader = await command.ExecuteReaderAsync();
        var aside = new List<Aside>();
        while (await reader.ReadAsync())
            aside.Add(new Aside(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        return aside;
    }

    static void Add(NpgsqlCommand command, string name, NpgsqlDbType type, object value) =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
}
