using Npgsql;
using NpgsqlTypes;
using Platform.Core;

namespace Platform.Data;

/// <summary>The effect of an event.</summary>
public sealed class Ledger
{
    /// <summary>The unique key that keeps an order from counting twice, whatever the inbox does.</summary>
    public const string SafetyNet = "orders_once";

    readonly string _effect = Sql.Read("effect.sql");
    // Read when it is first needed, so that a worker without GitHub feeds does not depend on it.
    readonly Lazy<string> _run = new(() => Sql.Read("run.sql"));

    /// <summary>The effect of what an event says, in the transaction of its mark.</summary>
    public Task ApplyAsync(Claim claim, IEvent what, NpgsqlConnection connection, NpgsqlTransaction transaction) => what switch
    {
        Order order => ApplyAsync(claim, order, connection, transaction),
        Run run => ApplyAsync(claim, run, connection, transaction),
        Ping => Task.CompletedTask,
        _ => throw new InvalidOperationException("An event of a kind that has no effect."),
    };

    async Task ApplyAsync(Claim claim, Order order, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(_effect, connection, transaction);
        Add("shop", NpgsqlDbType.Text, claim.Shop);
        Add("feed", NpgsqlDbType.Text, claim.Feed);
        Add("event_id", NpgsqlDbType.Text, claim.EventId);
        Add("number", NpgsqlDbType.Text, order.Number);
        Add("sku", NpgsqlDbType.Text, order.Sku);
        Add("quantity", NpgsqlDbType.Integer, order.Quantity);
        Add("cents", NpgsqlDbType.Bigint, order.Cents);
        Add("placed_at", NpgsqlDbType.TimestampTz, order.PlacedAt);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("effect.sql did not change exactly one total.");

        void Add(string name, NpgsqlDbType type, object value) =>
            command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
    }

    /// <summary>What a delivery of GitHub says about a run. Always counted, and the rest only if it is newer than what is there.</summary>
    async Task ApplyAsync(Claim claim, Run run, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(_run.Value, connection, transaction);
        Add("repository", NpgsqlDbType.Text, run.Repository);
        Add("run_id", NpgsqlDbType.Bigint, run.Id);
        Add("attempt", NpgsqlDbType.Integer, run.Attempt);
        Add("workflow", NpgsqlDbType.Text, run.Workflow);
        Add("event", NpgsqlDbType.Text, run.Event);
        Add("status", NpgsqlDbType.Text, run.Status);
        Add("conclusion", NpgsqlDbType.Text, (object?)run.Conclusion ?? DBNull.Value);
        Add("created_at", NpgsqlDbType.TimestampTz, run.CreatedAt);
        Add("started_at", NpgsqlDbType.TimestampTz, (object?)run.StartedAt ?? DBNull.Value);
        Add("updated_at", NpgsqlDbType.TimestampTz, run.UpdatedAt);
        Add("feed", NpgsqlDbType.Text, claim.Feed);
        Add("event_id", NpgsqlDbType.Text, claim.EventId);
        Add("from_fork", NpgsqlDbType.Boolean, run.FromFork);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("run.sql did not change exactly one run.");

        void Add(string name, NpgsqlDbType type, object value) =>
            command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
    }
}
