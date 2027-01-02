using Npgsql;
using Platform.Core;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// What the tables show while a transaction names a shop, and while it names none. See db/006_shops.sql.
///
/// Most other tests sign in as a superuser, whom row-level security never holds. Here each question is asked as a role that it
/// does hold: the app's, with the app's rights, or one that owns the table.
/// </summary>
public sealed class ShopsTableTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    readonly string _app = $"shops_app_{Guid.NewGuid():N}";
    readonly string _owner = $"shops_owner_{Guid.NewGuid():N}";
    NpgsqlDataSource _source = null!;

    public async ValueTask InitializeAsync()
    {
        await database.RunAsync("truncate orders, totals, stock, outbox");
        foreach (var shop in new[] { "north", "south" })
        {
            await database.RunAsync(Row("orders", shop));
            await database.RunAsync(Row("totals", shop));
            await database.RunAsync(Row("stock", shop));
            await database.RunAsync(Row("outbox", shop));
        }

        await database.RunAsync($"create role {_owner} nologin nosuperuser nobypassrls");
        await database.RunAsync($"grant usage, create on schema public to {_owner}");
        await database.RunAsync($"create role {_app} login password 'for-this-test' nosuperuser nobypassrls");
        await database.RunAsync($"grant usage on schema public to {_app}");
        foreach (var (table, rights) in Roles.OfTheApp)
            await database.RunAsync($"grant {rights} on {table} to {_app}");
        _source = Database.OpenWithPassword(new NpgsqlConnectionStringBuilder(database.Connection) { Username = _app, Password = "for-this-test" }.ConnectionString, "test");
    }

    public async ValueTask DisposeAsync()
    {
        await _source.DisposeAsync();
        foreach (var role in new[] { _app, _owner })
        {
            await database.RunAsync($"drop owned by {role}");
            await database.RunAsync($"drop role {role}");
        }
    }

    static string Row(string table, string shop) => table switch
    {
        "orders" => $"insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at) values ('{shop}', 'N-1', '{shop}-web', 'e1', 'BOX-S', 1, 1, now())",
        "totals" => $"insert into totals values ('{shop}', 1, 1)",
        "stock" => $"insert into stock values ('{shop}', 'BOX-S', 5)",
        _ => $"insert into outbox (feed, shop, event_id, number, body) values ('{shop}-web', '{shop}', 'e1', 'N-1', '\\x7b7d')",
    };

    static async Task<int> RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync();
    }

    static async Task<string> ShopsAsync(NpgsqlConnection connection, string table)
    {
        await using var command = new NpgsqlCommand($"select coalesce(string_agg(shop, ' ' order by shop), '') from {table}", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    static Task<int> NameAsync(NpgsqlConnection connection, string shop) => RunAsync(connection, $"select set_config('platform.shop', '{shop}', true)");

    static async Task RefusedAsync(NpgsqlConnection connection, string sql)
    {
        await RunAsync(connection, "savepoint before");
        var problem = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(connection, sql));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, problem.SqlState);
        // Because of the row's shop, and not for a right that is missing.
        Assert.Contains("row-level security", problem.MessageText, StringComparison.Ordinal);
        await RunAsync(connection, "rollback to savepoint before");
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("totals")]
    [InlineData("stock")]
    [InlineData("outbox")]
    public async Task While_a_shop_is_named_even_the_owner_of_a_table_reaches_only_its_rows(string table)
    {
        await using var connection = await database.Outside.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"alter table {table} owner to {_owner}; set local role {_owner}");
        Assert.Equal("north south", await ShopsAsync(connection, table));
        await NameAsync(connection, "north");
        Assert.Equal("north", await ShopsAsync(connection, table));
        Assert.Equal(0, await RunAsync(connection, $"update {table} set shop = shop where shop = 'south'"));
        Assert.Equal(0, await RunAsync(connection, $"delete from {table} where shop = 'south'"));
        await RefusedAsync(connection, Row(table, "west"));
        await RefusedAsync(connection, $"update {table} set shop = 'west'");
        // Its own rows are its own.
        Assert.Equal(1, await RunAsync(connection, $"update {table} set shop = shop"));
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("totals")]
    [InlineData("stock")]
    [InlineData("outbox")]
    public async Task While_a_shop_is_named_the_app_sees_only_its_rows(string table)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await NameAsync(connection, "north");
        Assert.Equal("north", await ShopsAsync(connection, table));
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("totals")]
    [InlineData("stock")]
    [InlineData("outbox")]
    public async Task After_a_transaction_that_named_a_shop_the_same_connection_sees_all_again(string table)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await NameAsync(connection, "north");
            await transaction.CommitAsync();
        }

        Assert.Equal("north south", await ShopsAsync(connection, table));
    }

    [Fact]
    public async Task The_statements_of_an_order_work_for_the_named_shop_and_for_no_other()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await NameAsync(connection, "north");
        var ledger = new Ledger();
        var order = new Order("N-2", "BOX-S", 2, 300, DateTimeOffset.UnixEpoch);
        var north = new Claim("north-web", "e2", "north", [], 1, Guid.NewGuid());
        var verdict = await ledger.ReserveAsync(north, order, connection, transaction);
        Assert.Equal(Verdict.Accepted, verdict?.Says);
        await ledger.WriteAsync(north, order, verdict!, connection, transaction);
        // The stock of another shop is not there to be taken, although the statement names that shop.
        var south = new Claim("south-web", "e2", "south", [], 1, Guid.NewGuid());
        Assert.Null(await ledger.ReserveAsync(south, order, connection, transaction));
        var problem = await Assert.ThrowsAsync<PostgresException>(() => ledger.WriteAsync(south, order, verdict!, connection, transaction));
        Assert.Contains("row-level security", problem.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_statements_of_an_order_run_as_before_when_no_shop_is_named()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var ledger = new Ledger();
        foreach (var shop in new[] { "north", "south" })
        {
            var claim = new Claim($"{shop}-web", "e2", shop, [], 1, Guid.NewGuid());
            var order = new Order("N-2", "BOX-S", 2, 300, DateTimeOffset.UnixEpoch);
            var verdict = await ledger.ReserveAsync(claim, order, connection, transaction);
            Assert.Equal(Verdict.Accepted, verdict?.Says);
            await ledger.WriteAsync(claim, order, verdict!, connection, transaction);
            await ledger.WriteAsync(claim, order with { Number = "N-3" }, new Verdict(Verdict.SoldOut, null), connection, transaction);
        }

        Assert.Equal(2, await RunAsync(connection, "update totals set orders = orders"));
    }
}
