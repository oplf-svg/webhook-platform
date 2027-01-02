using System.Text.RegularExpressions;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>The program "roles": who signs in where, and with which token. Without a database.</summary>
public sealed partial class RolesTests : IDisposable
{
    const string Admin = "11111111-1111-4111-8111-111111111111";
    const string Migration = "22222222-2222-4222-8222-222222222222";
    const string MigrationObject = "33333333-3333-4333-8333-333333333333";
    const string AppObject = "44444444-4444-4444-8444-444444444444";
    const string LookObject = "55555555-5555-4555-8555-555555555555";
    readonly string _root = Path.Combine(Path.GetTempPath(), $"roles-{Guid.NewGuid():N}.pem");

    public void Dispose() => File.Delete(_root);

    static Func<string, string?> Settings(string connection = "Host=psql-live.postgres.database.azure.com;Username=id-live-migrate;Database=platform;SSL Mode=VerifyFull", params (string Name, string? Value)[] changed)
    {
        var settings = new Dictionary<string, string?>
        {
            ["PLATFORM_DATABASE"] = connection,
            ["PLATFORM_DATABASE_IDENTITY"] = Migration,
            ["PLATFORM_ROLES_ADMIN"] = "id-live-admin",
            ["PLATFORM_ROLES_ADMIN_IDENTITY"] = Admin,
            ["PLATFORM_ROLES_MIGRATION_OBJECT_ID"] = MigrationObject,
            ["PLATFORM_ROLES_APP"] = "id-live-app",
            ["PLATFORM_ROLES_APP_OBJECT_ID"] = AppObject,
            ["IDENTITY_ENDPOINT"] = "http://localhost:42356/msi/token",
            ["IDENTITY_HEADER"] = "header-that-proves-it",
        };
        foreach (var (name, value) in changed)
            settings[name] = value;
        return name => settings.GetValueOrDefault(name);
    }

    [Fact]
    public void Each_part_signs_in_as_its_own_identity_where_it_has_to()
    {
        var plan = Roles.Plan.Read(Settings());
        var (adminInPostgres, adminInDatabase, migration) = plan.Parts(Settings());
        foreach (var (part, user, database, client) in new[]
                 {
                     (adminInPostgres, "id-live-admin", "postgres", Admin),
                     (adminInDatabase, "id-live-admin", "platform", Admin),
                     (migration, "id-live-migrate", "platform", Migration),
                 })
        {
            var connection = new NpgsqlConnectionStringBuilder(part("PLATFORM_DATABASE"));
            Assert.Equal((user, database, "psql-live.postgres.database.azure.com", SslMode.VerifyFull), (connection.Username, connection.Database, connection.Host, connection.SslMode));
            Assert.Equal(client, part("PLATFORM_DATABASE_IDENTITY"));
            Assert.Equal("entra", part("PLATFORM_DATABASE_SIGN_IN"));
            Assert.Equal("header-that-proves-it", part("IDENTITY_HEADER"));
        }
    }

    [Theory]
    [InlineData("PLATFORM_DATABASE_SIGN_IN", "password", "only with identities")]
    [InlineData("PLATFORM_ROLES_ADMIN", null, "PLATFORM_ROLES_ADMIN has to be")]
    [InlineData("PLATFORM_ROLES_ADMIN", "id-live-admin\"; drop table inbox; --", "PLATFORM_ROLES_ADMIN has to be")]
    [InlineData("PLATFORM_ROLES_ADMIN", "id-live-migrate", "three roles")]
    [InlineData("PLATFORM_ROLES_APP", "id-live-admin", "three roles")]
    [InlineData("PLATFORM_ROLES_APP", "ID-LIVE-APP", "PLATFORM_ROLES_APP has to be")]
    [InlineData("PLATFORM_ROLES_APP", "pg_read_all_data", "PLATFORM_ROLES_APP has to be")]
    [InlineData("PLATFORM_ROLES_APP", "azure_pg_admin", "PLATFORM_ROLES_APP has to be")]
    [InlineData("PLATFORM_ROLES_APP", "public", "PLATFORM_ROLES_APP has to be")]
    [InlineData("PLATFORM_ROLES_APP", "", "PLATFORM_ROLES_APP has to be")]
    [InlineData("PLATFORM_ROLES_ADMIN_IDENTITY", Migration, "three identities")]
    [InlineData("PLATFORM_ROLES_APP_OBJECT_ID", MigrationObject, "three identities")]
    [InlineData("PLATFORM_ROLES_ADMIN_IDENTITY", "admin", "GUID")]
    [InlineData("PLATFORM_ROLES_MIGRATION_OBJECT_ID", null, "GUID")]
    [InlineData("PLATFORM_DATABASE_IDENTITY", null, "GUID")]
    [InlineData("PLATFORM_DATABASE", null, "PLATFORM_DATABASE is not set")]
    [InlineData("PLATFORM_DATABASE", "Host=psql-live.postgres.database.azure.com;Username=id-live-migrate;SSL Mode=VerifyFull", "the Database of PLATFORM_DATABASE")]
    [InlineData("PLATFORM_DATABASE", "Host=psql-live.postgres.database.azure.com;Username=id-live-migrate;Database=postgres;SSL Mode=VerifyFull", "the platform's own")]
    [InlineData("PLATFORM_DATABASE", "Host=psql-live.postgres.database.azure.com;Database=platform;SSL Mode=VerifyFull", "the Username of PLATFORM_DATABASE")]
    public void Settings_in_another_form_stop_it(string name, string? value, string said) =>
        Assert.Contains(said, Assert.Throws<InvalidOperationException>(() => Roles.Plan.Read(Settings(changed: (name, value)))).Message, StringComparison.Ordinal);

    [Fact]
    public void Without_its_settings_there_is_no_look()
    {
        var plan = Roles.Plan.Read(Settings());
        Assert.Equal((null, null), (plan.Look, plan.LookObject));
    }

    [Fact]
    public void With_both_settings_the_look_is_a_role_of_its_own()
    {
        var plan = Roles.Plan.Read(Settings(changed: [("PLATFORM_ROLES_LOOK", "live-look"), ("PLATFORM_ROLES_LOOK_OBJECT_ID", LookObject)]));
        Assert.Equal(("live-look", LookObject), (plan.Look, plan.LookObject));
    }

    [Theory]
    [InlineData("live-look", null, "come together")]
    [InlineData(null, LookObject, "come together")]
    [InlineData("id-live-app", LookObject, "a role of its own")]
    [InlineData("id-live-admin", LookObject, "a role of its own")]
    [InlineData("live-look", AppObject, "an identity of its own")]
    [InlineData("live-look", MigrationObject, "an identity of its own")]
    [InlineData("pg_read_all_data", LookObject, "PLATFORM_ROLES_LOOK has to be")]
    [InlineData("live-look\"; drop table inbox; --", LookObject, "PLATFORM_ROLES_LOOK has to be")]
    [InlineData("live-look", "look", "GUID")]
    public void A_look_in_another_form_stops_it(string? look, string? id, string said) =>
        Assert.Contains(said, Assert.Throws<InvalidOperationException>(() =>
            Roles.Plan.Read(Settings(changed: [("PLATFORM_ROLES_LOOK", look), ("PLATFORM_ROLES_LOOK_OBJECT_ID", id)]))).Message, StringComparison.Ordinal);

    [Fact]
    public void The_look_reads_only_columns_that_are_there_and_never_an_order()
    {
        var columns = new Dictionary<string, HashSet<string>>();
        var assembly = typeof(Roles).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(name => FileOfTheMigration().IsMatch(name)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            foreach (Match table in TableWithColumns().Matches(reader.ReadToEnd()))
                columns[table.Groups[1].Value] = [.. ColumnName().Matches(table.Groups[2].Value).Select(column => column.Groups[1].Value)];
        }

        Assert.Equal(["inbox", "runs"], Roles.OfTheLook.Select(right => right.Table));
        foreach (var (table, wanted) in Roles.OfTheLook)
            Assert.All(wanted.Split(", "), column => Assert.Contains(column, columns[table]));
    }

    [Fact]
    public void The_look_s_columns_are_these_and_no_more()
    {
        // Written out: a column that is added to the list has to be added here too, by somebody who looks at it.
        Assert.Equal([("inbox", "feed, state, body"), ("runs", "repository, run_id, attempt, status, seen")], Roles.OfTheLook);
    }

    [Fact]
    public async Task The_first_sign_in_is_the_administrator_s_in_postgres_with_its_own_token()
    {
        using var server = new SignInTests.Beginning(_root);
        var asked = new List<string>();
        var platform = new SignInTests.Platform(request =>
        {
            var client = Regex.Match(request.RequestUri!.Query, "client_id=([0-9a-f-]+)").Groups[1].Value;
            asked.Add(client);
            return SignInTests.Answer(SignInTests.Json(SignInTests.Token(client == Admin ? "adminsecret" : "othersecret")));
        });
        var connection = $"Host=127.0.0.1;Port={server.Port};Username=id-live-migrate;Database=platform;SSL Mode=VerifyFull;Root Certificate={_root};Pooling=false";
        var problem = await Assert.ThrowsAnyAsync<Exception>(() => Roles.RunAsync(Settings(connection), platform, SignInTests.Here, CancellationToken.None));
        var (user, password) = await server.NextAsync();
        Assert.Equal(("id-live-admin", SignInTests.Token("adminsecret")), (user, password));
        Assert.Equal("postgres", Assert.Single(server.Databases));
        Assert.Equal([Admin], asked);
        // The stand-in refuses it, and the token is not in what is said about that.
        Assert.DoesNotContain("adminsecret", problem.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_app_may_do_something_with_each_table_of_the_migrations_and_never_delete()
    {
        var tables = new HashSet<string>();
        var assembly = typeof(Roles).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(name => FileOfTheMigration().IsMatch(name)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            foreach (Match table in CreateTable().Matches(reader.ReadToEnd()))
                tables.Add(table.Groups[1].Value);
        }

        Assert.NotEmpty(tables);
        Assert.Equal(tables.Order(), Roles.OfTheApp.Select(right => right.Table).Order());
        Assert.All(Roles.OfTheApp, right => Assert.DoesNotContain("delete", right.Rights, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Roles.OfTheApp, right => right.Table == "schema_files");
    }

    [Fact]
    public void Of_the_stock_the_app_changes_the_pieces_and_nothing_else()
    {
        // Written out, as the look's columns are.
        Assert.Equal("select, update (pieces)", Roles.OfTheApp.Single(right => right.Table == "stock").Rights);
    }

    [Fact]
    public void Of_a_telling_the_app_changes_how_far_it_is_and_nothing_else()
    {
        Assert.Equal("select, insert (feed, shop, event_id, number, body), update (state, attempts, due_at, token, reason, told_at, aside_at)", Roles.OfTheApp.Single(right => right.Table == "outbox").Rights);
    }

    [GeneratedRegex(@"^\d{3}_\w+\.sql\z")]
    private static partial Regex FileOfTheMigration();

    [GeneratedRegex(@"create table (\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"create table (\w+) \((.*?)\n\);", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableWithColumns();

    [GeneratedRegex(@"(?m)^  ([a-z_]+) ")]
    private static partial Regex ColumnName();
}

/// <summary>Both parts on a real PostgreSQL, with a stand-in for Azure's function that makes Entra roles, and passwords instead of tokens.</summary>
public sealed class RolesDatabaseTests : IAsyncLifetime
{
    readonly string _end = Guid.NewGuid().ToString("N")[..10];
    Roles.Plan _plan = null!;
    NpgsqlConnectionStringBuilder _admin = null!;

    string Postgres => $"roles_pg_{_end}";

    static string Server => Environment.GetEnvironmentVariable("PLATFORM_TEST_DATABASE") is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException("PLATFORM_TEST_DATABASE is not set. Start the tests with .github/scripts/tests.sh.");

    public async ValueTask InitializeAsync()
    {
        _admin = new NpgsqlConnectionStringBuilder(Server);
        // With '-' as Azure's names have, so that they work only in quotes.
        _plan = new Roles.Plan(Server, $"roles-{_end}", _admin.Username!, Guid.NewGuid().ToString("D"), $"mig-{_end}", Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"), $"app-{_end}", Guid.NewGuid().ToString("D"), $"look-{_end}", Guid.NewGuid().ToString("D"));
        await AskAsync(null, $"create database {Postgres}");
        // What Azure's function does, as far as it matters here: a role that may sign in, with no other attribute.
        await AskAsync(Postgres, """
            create function pgaadauth_create_principal_with_oid(name text, id text, kind text, is_admin boolean, is_mfa boolean) returns text
            language plpgsql as $$ begin execute format('create role %I login', name); execute format('comment on role %I is %L', name, id); return 'made'; end $$
            """);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await AskAsync(null, $"drop database if exists \"{_plan.Database}\" with (force)");
        await AskAsync(null, $"drop database if exists {Postgres} with (force)");
        await AskAsync(null, $"drop role if exists \"{_plan.Migration}\"");
        await AskAsync(null, $"drop role if exists \"{_plan.App}\"");
        await AskAsync(null, $"drop role if exists \"{_plan.Look}\"");
    }

    static NpgsqlDataSource AsAdmin(string database) => Database.OpenWithPassword(new NpgsqlConnectionStringBuilder(Server) { Database = database }.ConnectionString, "test");

    NpgsqlDataSource AsMigration() =>
        Database.OpenWithPassword(new NpgsqlConnectionStringBuilder(Server) { Database = _plan.Database, Username = _plan.Migration, Password = "for-this-test" }.ConnectionString, "test");

    async Task BothAsync()
    {
        await using (var postgres = AsAdmin(Postgres))
        await using (var database = AsAdmin(_plan.Database))
            await Roles.AsAdministratorAsync(_plan, postgres, database, CancellationToken.None);
        await using var migration = AsMigration();
        await Roles.AsOwnerAsync(_plan, migration, CancellationToken.None);
    }

    [Fact]
    public async Task Before_and_after_the_migration_the_app_gets_its_rights_and_no_more()
    {
        await using (var postgres = AsAdmin(Postgres))
        await using (var database = AsAdmin(_plan.Database))
            await Roles.AsAdministratorAsync(_plan, postgres, database, CancellationToken.None);
        // The test signs in as the migration with a password; on Azure it is a token.
        await AskAsync(null, $"alter role \"{_plan.Migration}\" password 'for-this-test'");
        // Hardened as it may be one day: nobody may look into public unless given the right.
        await AskAsync(_plan.Database, "revoke usage on schema public from public");
        await using (var migration = AsMigration())
        {
            // Before the migration there are no tables, and that is no mistake.
            await Roles.AsOwnerAsync(_plan, migration, CancellationToken.None);
            // The migration makes the tables in public, so they are its own.
            await Migrator.ApplyAsync(migration, CancellationToken.None);
            await using var stray = migration.CreateCommand($"grant delete on inbox to \"{_plan.App}\"; grant select on orders, inbox to \"{_plan.Look}\"");
            await stray.ExecuteNonQueryAsync();
        }

        var attributes = await RolesAsync();
        await BothAsync();
        await BothAsync();

        foreach (var (table, rights) in Roles.OfTheApp)
        {
            // A right with columns, as "update (pieces)", is not a right on the table.
            foreach (var right in new[] { "select", "insert", "update", "delete", "truncate" })
                Assert.True(rights.Split(", ").Contains(right) == await AskAsync<bool>(_plan.Database, $"select has_table_privilege('{_plan.App}', '{table}', '{right}')"), $"{table} {right}");
            Assert.Equal(_plan.Migration, await AskAsync<string>(_plan.Database, $"select tableowner::text from pg_tables where tablename = '{table}'"));
        }

        Assert.False(await AskAsync<bool>(_plan.Database, $"select has_table_privilege('{_plan.App}', 'schema_files', 'select')"));
        Assert.False(await AskAsync<bool>(_plan.Database, $"select has_schema_privilege('{_plan.App}', 'public', 'create')"));
        Assert.True(await AskAsync<bool>(_plan.Database, $"select has_schema_privilege('{_plan.App}', 'public', 'usage')"));
        // Each role is known by its own identity's object id.
        Assert.Equal(_plan.MigrationObject, await AskAsync<string>(_plan.Database, $"select shobj_description(oid, 'pg_authid') from pg_roles where rolname = '{_plan.Migration}'"));
        Assert.Equal(_plan.AppObject, await AskAsync<string>(_plan.Database, $"select shobj_description(oid, 'pg_authid') from pg_roles where rolname = '{_plan.App}'"));
        // No role was changed.
        Assert.Equal(attributes, await RolesAsync());

        // Of the stock, the app may change the pieces of a row and nothing else. Signed in as the app, it is tried.
        foreach (var (column, may) in new[] { ("pieces", true), ("shop", false), ("sku", false) })
            Assert.True(may == await AskAsync<bool>(_plan.Database, $"select has_column_privilege('{_plan.App}', 'stock', '{column}', 'update')"), column);
        await AskAsync(_plan.Database, "insert into stock values ('north', 'BOX-S', 2)");
        await AskAsync(null, $"alter role \"{_plan.App}\" password 'for-this-test'");
        await using var app = Database.OpenWithPassword(new NpgsqlConnectionStringBuilder(Server) { Database = _plan.Database, Username = _plan.App, Password = "for-this-test" }.ConnectionString, "test");
        await using (var take = app.CreateCommand("update stock set pieces = pieces - 1 where shop = 'north' and sku = 'BOX-S' returning old.pieces - new.pieces"))
            Assert.Equal(1, await take.ExecuteScalarAsync());
        // And the statement that takes for an order needs no more than that.
        await using (var connection = await app.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var claim = new Claim("north-web", "e1", "north", [], 1, Guid.NewGuid());
            var verdict = await new Ledger().ReserveAsync(claim, new Platform.Core.Order("N-1", "BOX-S", 1, 100, DateTimeOffset.UnixEpoch), connection, transaction);
            Assert.Equal(Verdict.Accepted, verdict?.Says);
        }
        foreach (var refused in new[] { "update stock set sku = 'BOX-M'", "update stock set shop = 'south'", "insert into stock values ('north', 'BAG', 1)", "delete from stock" })
        {
            await using var command = app.CreateCommand(refused);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
        }

        // Of a telling, the app may change how far it is, and never what is told or to whom.
        await using (var tell = app.CreateCommand("insert into outbox (feed, shop, event_id, number, body) values ('north-web', 'north', 'e1', 'N-1', '\\x7b7d')"))
            Assert.Equal(1, await tell.ExecuteNonQueryAsync());
        await using (var far = app.CreateCommand("update outbox set state = 'told', told_at = now(), attempts = 1, due_at = now(), token = null, reason = null"))
            Assert.Equal(1, await far.ExecuteNonQueryAsync());
        foreach (var refused in new[] { "update outbox set body = '\\x00'", "update outbox set feed = 'south-web'", "update outbox set shop = 'south'", "update outbox set id = gen_random_uuid()", "update outbox set event_id = 'e2'", "update outbox set number = 'N-2'", "delete from outbox",
            // A telling is only ever added as waiting: never as told or set aside already.
            "insert into outbox (feed, shop, event_id, number, body, state, told_at) values ('north-web', 'north', 'e9', 'N-9', '\\x7b7d', 'told', now())",
            "insert into outbox (feed, shop, event_id, number, body, state, reason, aside_at) values ('north-web', 'north', 'e9', 'N-9', '\\x7b7d', 'aside', 'x', now())",
            "insert into outbox (feed, shop, event_id, number, body, attempts) values ('north-web', 'north', 'e9', 'N-9', '\\x7b7d', 8)" })
        {
            await using var command = app.CreateCommand(refused);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
        }

        // The look reads its columns, and nothing else: no other column, no other table, no write, nothing that was given before.
        var reads = Roles.OfTheLook.ToDictionary(right => right.Table, right => right.Columns.Split(", ").ToHashSet());
        foreach (var (table, _) in Roles.OfTheApp)
        {
            foreach (var right in new[] { "select", "insert", "update", "delete", "truncate" })
                Assert.False(await AskAsync<bool>(_plan.Database, $"select has_table_privilege('{_plan.Look}', '{table}', '{right}')"), $"{table} {right}");
            foreach (var column in await ListAsync($"select column_name::text from information_schema.columns where table_name = '{table}'"))
                Assert.True((reads.TryGetValue(table, out var allowed) && allowed.Contains(column))
                    == await AskAsync<bool>(_plan.Database, $"select has_column_privilege('{_plan.Look}', '{table}', '{column}', 'select')"), $"{table}.{column}");
        }

        Assert.False(await AskAsync<bool>(_plan.Database, $"select has_schema_privilege('{_plan.Look}', 'public', 'create')"));
        Assert.Equal(_plan.LookObject, await AskAsync<string>(_plan.Database, $"select shobj_description(oid, 'pg_authid') from pg_roles where rolname = '{_plan.Look}'"));

        // And those columns are enough for the job once: it counts as the look.
        await AskAsync(null, $"alter role \"{_plan.Look}\" password 'for-this-test'");
        await using var look = Database.OpenWithPassword(new NpgsqlConnectionStringBuilder(Server) { Database = _plan.Database, Username = _plan.Look, Password = "for-this-test" }.ConnectionString, "test");
        Assert.Equal(new OnceCount(0, 0, 0), await Once.CountAsync(look, CancellationToken.None));
        // And for the program lost: a run's number, attempt and status, of one repository.
        await AskAsync(_plan.Database, """
            insert into runs (repository, run_id, attempt, workflow, event, status, conclusion, created_at, updated_at, feed, event_id, from_fork)
            values ('oplf-svg/cloud-labs', 41, 2, 'night', 'schedule', 'completed', 'success', now(), now(), 'github-cloud-labs', 'e0', true),
                   ('oplf-svg/other', 42, 1, 'night', 'schedule', 'queued', null, now(), now(), 'github-cloud-labs', 'e1', false)
            """);
        Assert.Equal([(41L, (2, "completed"))], (await Lost.StoredAsync(look, "oplf-svg/cloud-labs", CancellationToken.None)).Select(row => (row.Key, row.Value)));
        foreach (var refused in new[] { "select workflow from runs", "select conclusion from runs", "select * from runs", "update runs set status = 'completed'", "update runs set attempt = 9", "delete from runs" })
        {
            await using var command = look.CreateCommand(refused);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
        }
    }

    Task<List<string>> RolesAsync() =>
        ListAsync($"select rolname || rolsuper || rolcreaterole || rolcreatedb || rolcanlogin || rolinherit || rolreplication || rolbypassrls || coalesce(rolconnlimit, 0) from pg_roles where rolname in ('{_plan.Migration}', '{_plan.App}', '{_plan.Look}') order by rolname");

    async Task<List<string>> ListAsync(string sql)
    {
        await using var source = AsAdmin(_plan.Database);
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows;
    }

    static async Task<T> AskAsync<T>(string database, string sql)
    {
        await using var source = AsAdmin(database);
        await using var command = source.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    async Task AskAsync(string? database, string sql)
    {
        await using var source = AsAdmin(database ?? _admin.Database ?? "postgres");
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
