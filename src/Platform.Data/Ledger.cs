using Npgsql;
using NpgsqlTypes;
using Platform.Core;

namespace Platform.Data;

/// <summary>What was decided about an order. It never changes. An offer is how many pieces were there when it was refused.</summary>
public sealed record Verdict(string Says, int? Offered)
{
    public const string Accepted = "accepted";
    public const string NotEnough = "not_enough";
    public const string SoldOut = "sold_out";
}

/// <summary>
/// The effect of an event, in the transaction of its mark: an order is decided and written down, a run is written down. What the
/// statements of an order have to hold stands in docs/contract-stock.md.
/// </summary>
public sealed class Ledger(Receivers? receivers = null)
{
    /// <summary>The unique key that keeps an order from counting twice, whatever the inbox does.</summary>
    public const string SafetyNet = "orders_once";

    readonly string _wasOffered = Sql.Read("was_offered.sql");
    readonly string _reserve = Sql.Read("reserve.sql");
    readonly string _effect = Sql.Read("effect.sql");
    readonly string _refuse = Sql.Read("refuse.sql");
    // Read when it is first needed, so that a worker without GitHub feeds does not depend on it.
    readonly Lazy<string> _run = new(() => Sql.Read("run.sql"));
    // The same: a worker without receivers needs no table for them.
    readonly Lazy<string> _tell = new(() => Sql.Read("tell.sql"));

    /// <summary>
    /// Writes what is to be told about a verdict, in the transaction of that verdict. Without receivers nothing is written. A
    /// feed that no receiver is named for is written too: another program can have one, and if none has, the look says it.
    /// </summary>
    public async Task TellAsync(Claim claim, Order order, Verdict verdict, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if (receivers is null)
            return;
        await using var command = new NpgsqlCommand(_tell.Value, connection, transaction);
        Text(command, "feed", claim.Feed);
        Text(command, "shop", claim.Shop);
        Text(command, "event_id", claim.EventId);
        Text(command, "number", order.Number);
        Add(command, "body", NpgsqlDbType.Bytea, Outbox.Body(claim.Shop, claim.Feed, order, verdict));
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("tell.sql did not write exactly one telling.");
    }

    /// <summary>The effect of what an event says, in the transaction of its mark. Only an order has a verdict.</summary>
    public async Task<Verdict?> ApplyAsync(Claim claim, IEvent what, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        switch (what)
        {
            case Order order:
                return await DecideAsync(claim, order, connection, transaction);
            case Run run:
                await ApplyAsync(claim, run, connection, transaction);
                return null;
            case Ping:
                return null;
            default:
                throw new InvalidOperationException("An event of a kind that has no effect.");
        }
    }

    async Task<Verdict> DecideAsync(Claim claim, Order order, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if (order.InsteadOf is not null && !await WasOfferedAsync(claim, order, connection, transaction))
            throw new UndecidableException("it answers an offer that was not made");
        // Always the item before the total, so that two workers never wait for each other in a circle.
        var verdict = await ReserveAsync(claim, order, connection, transaction) ?? throw new UndecidableException("nobody knows the item");
        Fault.At("worker.after_reserve");
        await WriteAsync(claim, order, verdict, connection, transaction);
        return verdict;
    }

    /// <summary>Whether the order that this one answers was refused with an offer, on the same channel and for the same item.</summary>
    public async Task<bool> WasOfferedAsync(Claim claim, Order order, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(_wasOffered, connection, transaction);
        Text(command, "shop", claim.Shop);
        Text(command, "feed", claim.Feed);
        Text(command, "instead_of", order.InsteadOf);
        Text(command, "sku", order.Sku);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Takes the pieces, or says why not. Returns null if nobody knows the item.</summary>
    public async Task<Verdict?> ReserveAsync(Claim claim, Order order, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(_reserve, connection, transaction);
        Text(command, "shop", claim.Shop);
        Text(command, "sku", order.Sku);
        Add(command, "quantity", NpgsqlDbType.Integer, order.Quantity);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        var verdict = new Verdict(reader.GetString(0), await reader.IsDBNullAsync(1) ? null : reader.GetInt32(1));
        if (await reader.ReadAsync())
            throw new InvalidOperationException("reserve.sql returned more than one row.");
        // Never guess what somebody will be told.
        return verdict.Says switch
        {
            Verdict.Accepted or Verdict.SoldOut when verdict.Offered is null => verdict,
            Verdict.NotEnough when verdict.Offered >= 1 && verdict.Offered < order.Quantity => verdict,
            _ => throw new InvalidOperationException("reserve.sql did not say what it decided."),
        };
    }

    /// <summary>Writes the order down, with what was decided. Only an accepted one is in the total of its shop.</summary>
    public async Task WriteAsync(Claim claim, Order order, Verdict verdict, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var accepted = verdict.Says == Verdict.Accepted;
        await using var command = new NpgsqlCommand(accepted ? _effect : _refuse, connection, transaction);
        Text(command, "shop", claim.Shop);
        Text(command, "feed", claim.Feed);
        Text(command, "event_id", claim.EventId);
        Text(command, "number", order.Number);
        Text(command, "sku", order.Sku);
        Add(command, "quantity", NpgsqlDbType.Integer, order.Quantity);
        Add(command, "cents", NpgsqlDbType.Bigint, order.Cents);
        Add(command, "placed_at", NpgsqlDbType.TimestampTz, order.PlacedAt);
        Text(command, "instead_of", order.InsteadOf);
        if (!accepted)
        {
            Text(command, "verdict", verdict.Says);
            Add(command, "offered", NpgsqlDbType.Integer, verdict.Offered);
        }

        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException($"{(accepted ? "effect.sql did not change exactly one total" : "refuse.sql did not write exactly one order")}.");
    }

    static void Text(NpgsqlCommand command, string name, string? value) => Add(command, name, NpgsqlDbType.Text, value);

    static void Add(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });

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
