using System.Text.RegularExpressions;
using Npgsql;

namespace Platform.Data;

/// <summary>
/// The program "roles": what Azure Database for PostgreSQL needs before and after each migrate, when it takes Microsoft Entra
/// tokens only. Two parts, each signed in with a token of its own identity:
/// <list type="number">
/// <item>As the server's Entra administrator, in the database postgres, where Azure's functions for Entra roles are: the roles of
/// the migration and of the app, each named as its identity and known by its object id; the database; and in it, the right of
/// the migration to make tables, so that they are its own.</item>
/// <item>As the migration, in the database, whose tables it owns: what the app may do with them, and nothing else. Rights that
/// somebody else gave are not taken back: only the migration's own.</item>
/// </list>
/// A third role is made only when the settings name it: the look's, which a deploy's look signs in as, to count from the tables
/// whether each delivery was worked on once. It may read the few columns of <see cref="OfTheLook"/>, and nothing else.
/// It can be run again at any time. It changes no role's attributes and makes no password, and it says no token.
/// </summary>
public static partial class Roles
{
    /// <summary>
    /// What the app (the API and the worker, one identity, one role) may do with each table of db/*.sql. Never delete, and the
    /// migration's own schema_files not at all. A table that a migration brings needs a line here: a test says so.
    /// </summary>
    public static readonly IReadOnlyList<(string Table, string Rights)> OfTheApp =
    [
        ("inbox", "select, insert, update"),
        ("conflicts", "select, insert, update"),
        ("runs", "select, insert, update"),
        ("totals", "select, insert, update"),
        ("orders", "select, insert"),
        // Which items there are is not for the app to say, only how many are left.
        ("stock", "select, update (pieces)"),
        // What is to be told, and to whom, is written once, and always as waiting. Only how far the sending is may change.
        ("outbox", "select, insert (feed, shop, event_id, number, body), update (state, attempts, due_at, token, reason, told_at, aside_at)"),
    ];

    /// <summary>
    /// The columns that the look may read, and nothing more: no table of orders, no row of its own, never a write. The programs
    /// once (db/once.sql) and lost (db/lost.sql) sign in as this role.
    /// </summary>
    public static readonly IReadOnlyList<(string Table, string Columns)> OfTheLook =
    [
        ("inbox", "feed, state, body"),
        ("runs", "repository, run_id, attempt, status, seen"),
    ];

    /// <summary>Who signs in where, as the settings say. The look's role only when both its settings are there.</summary>
    public sealed record Plan(string Server, string Database, string Admin, string AdminClient, string Migration, string MigrationClient, string MigrationObject, string App, string AppObject,
        string? Look = null, string? LookObject = null)
    {
        public static Plan Read(Func<string, string?> setting)
        {
            if (setting("PLATFORM_DATABASE_SIGN_IN") is { Length: > 0 } way && way != "entra")
                throw new InvalidOperationException("roles signs in only with identities: PLATFORM_DATABASE_SIGN_IN has to be \"entra\" or not set.");
            var connection = new NpgsqlConnectionStringBuilder(Required(setting, "PLATFORM_DATABASE"));
            var plan = new Plan(
                connection.ConnectionString,
                Name(connection.Database, "the Database of PLATFORM_DATABASE"),
                Name(setting("PLATFORM_ROLES_ADMIN"), "PLATFORM_ROLES_ADMIN"),
                Id(setting("PLATFORM_ROLES_ADMIN_IDENTITY"), "PLATFORM_ROLES_ADMIN_IDENTITY"),
                Name(connection.Username, "the Username of PLATFORM_DATABASE"),
                Id(setting("PLATFORM_DATABASE_IDENTITY"), "PLATFORM_DATABASE_IDENTITY"),
                Id(setting("PLATFORM_ROLES_MIGRATION_OBJECT_ID"), "PLATFORM_ROLES_MIGRATION_OBJECT_ID"),
                Name(setting("PLATFORM_ROLES_APP"), "PLATFORM_ROLES_APP"),
                Id(setting("PLATFORM_ROLES_APP_OBJECT_ID"), "PLATFORM_ROLES_APP_OBJECT_ID"));
            if (new[] { plan.Admin, plan.Migration, plan.App }.Distinct(StringComparer.Ordinal).Count() != 3)
                throw new InvalidOperationException("The administrator, the migration and the app have to be three roles.");
            if (plan.AdminClient == plan.MigrationClient || plan.MigrationObject == plan.AppObject)
                throw new InvalidOperationException("The administrator, the migration and the app have to be three identities.");
            var (look, lookObject) = (setting("PLATFORM_ROLES_LOOK"), setting("PLATFORM_ROLES_LOOK_OBJECT_ID"));
            if (string.IsNullOrEmpty(look) != string.IsNullOrEmpty(lookObject))
                throw new InvalidOperationException("PLATFORM_ROLES_LOOK and PLATFORM_ROLES_LOOK_OBJECT_ID come together, or neither.");
            if (!string.IsNullOrEmpty(look))
            {
                plan = plan with { Look = Name(look, "PLATFORM_ROLES_LOOK"), LookObject = Id(lookObject, "PLATFORM_ROLES_LOOK_OBJECT_ID") };
                if (plan.Look == plan.Admin || plan.Look == plan.Migration || plan.Look == plan.App)
                    throw new InvalidOperationException("The look has to be a role of its own.");
                if (plan.LookObject == plan.MigrationObject || plan.LookObject == plan.AppObject)
                    throw new InvalidOperationException("The look has to be an identity of its own.");
            }
            if (plan.Database is "postgres" or "template0" or "template1" or "azure_maintenance" or "azure_sys")
                throw new InvalidOperationException("The Database of PLATFORM_DATABASE has to be the platform's own.");
            return plan;
        }

        /// <summary>The settings of one part: the same server, this user in this database, with a token of this identity.</summary>
        public Func<string, string?> As(Func<string, string?> setting, string user, string database, string client)
        {
            var connection = new NpgsqlConnectionStringBuilder(Server) { Username = user, Database = database }.ConnectionString;
            return name => name switch
            {
                "PLATFORM_DATABASE" => connection,
                "PLATFORM_DATABASE_IDENTITY" => client,
                "PLATFORM_DATABASE_SIGN_IN" => "entra",
                _ => setting(name),
            };
        }

        /// <summary>The three sign-ins, in their order: the administrator in postgres and in the database, then the migration.</summary>
        public (Func<string, string?> AdminInPostgres, Func<string, string?> AdminInDatabase, Func<string, string?> Migration) Parts(Func<string, string?> setting) =>
            (As(setting, Admin, "postgres", AdminClient), As(setting, Admin, Database, AdminClient), As(setting, Migration, Database, MigrationClient));
    }

    /// <summary>Runs both parts, each with a token of its own identity.</summary>
    public static Task RunAsync(Func<string, string?> setting, CancellationToken cancel) => RunAsync(setting, null, Database.Server.Azure, cancel);

    internal static async Task RunAsync(Func<string, string?> setting, HttpMessageHandler? identity, Database.Server server, CancellationToken cancel)
    {
        var plan = Plan.Read(setting);
        var (adminInPostgres, adminInDatabase, migration) = plan.Parts(setting);
        await using (var postgres = Database.Open(adminInPostgres, "roles", identity, server))
        await using (var database = Database.Open(adminInDatabase, "roles", identity, server))
            await AsAdministratorAsync(plan, postgres, database, cancel);
        await using (var owner = Database.Open(migration, "roles", identity, server))
            await AsOwnerAsync(plan, owner, cancel);
    }

    /// <summary>The first part. <paramref name="postgres"/> is signed in to the database postgres, <paramref name="database"/> to the platform's.</summary>
    public static async Task AsAdministratorAsync(Plan plan, NpgsqlDataSource postgres, NpgsqlDataSource database, CancellationToken cancel)
    {
        var made = new List<(string Role, string Id)> { (plan.Migration, plan.MigrationObject), (plan.App, plan.AppObject) };
        if (plan.Look is { } look)
            made.Add((look, plan.LookObject!));
        foreach (var (role, id) in made)
        {
            await using var principal = postgres.CreateCommand(
                "select from pgaadauth_create_principal_with_oid($1, $2, 'service', false, false) where not exists (select from pg_roles where rolname = $1)");
            principal.Parameters.Add(new() { Value = role });
            principal.Parameters.Add(new() { Value = id });
            await principal.ExecuteNonQueryAsync(cancel);
        }

        await using (var known = postgres.CreateCommand("select exists (select from pg_database where datname = $1)"))
        {
            known.Parameters.Add(new() { Value = plan.Database });
            if (await known.ExecuteScalarAsync(cancel) is not true)
            {
                // Making a database can take longer than the few seconds that each statement of the platform may have.
                await using var connection = await postgres.OpenConnectionAsync(cancel);
                await using (var unlimited = new NpgsqlCommand("set statement_timeout = 0; set lock_timeout = 0; set transaction_timeout = 0", connection))
                    await unlimited.ExecuteNonQueryAsync(cancel);
                await using var create = new NpgsqlCommand($"create database {Quoted(plan.Database)}", connection) { CommandTimeout = 300 };
                await create.ExecuteNonQueryAsync(cancel);
                // The connection goes back to the pool: it must not keep the time without limit.
                await using var limited = new NpgsqlCommand("reset statement_timeout; reset lock_timeout; reset transaction_timeout", connection);
                await limited.ExecuteNonQueryAsync(cancel);
            }
        }

        // Since PostgreSQL 15 only the database's owner may make tables in public. The migration may, so its tables are its own.
        // The app may only look into it. Only the owner of the schema can give that, so not the migration: its grant would do
        // nothing but warn, and nobody hears a warning.
        var usage = plan.Look is { } reader ? $"; grant usage on schema public to {Quoted(reader)}" : "";
        await using var right = database.CreateCommand($"grant usage, create on schema public to {Quoted(plan.Migration)}; grant usage on schema public to {Quoted(plan.App)}{usage}");
        await right.ExecuteNonQueryAsync(cancel);
    }

    /// <summary>The second part, signed in as the migration to the platform's database: what the app may do, and nothing more.</summary>
    public static async Task AsOwnerAsync(Plan plan, NpgsqlDataSource owner, CancellationToken cancel)
    {
        await using var connection = await owner.OpenConnectionAsync(cancel);
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        var app = Quoted(plan.App);
        // Nothing that the migration gave before is left over.
        await Run($"revoke all on all tables in schema public from {app}");
        foreach (var (table, rights) in OfTheApp)
        {
            await using var there = new NpgsqlCommand("select to_regclass('public.' || $1) is not null", connection, transaction);
            there.Parameters.Add(new() { Value = table });
            if (await there.ExecuteScalarAsync(cancel) is true)
                await Run($"grant {rights} on public.{Quoted(table)} to {app}");
        }

        if (plan.Look is { } look)
        {
            // The same for the look: nothing left over, then reading these columns only. Revoking a table's rights takes its
            // columns' rights too.
            await Run($"revoke all on all tables in schema public from {Quoted(look)}");
            foreach (var (table, columns) in OfTheLook)
            {
                await using var there = new NpgsqlCommand("select to_regclass('public.' || $1) is not null", connection, transaction);
                there.Parameters.Add(new() { Value = table });
                if (await there.ExecuteScalarAsync(cancel) is true)
                    await Run($"grant select ({columns}) on public.{Quoted(table)} to {Quoted(look)}");
            }
        }

        await transaction.CommitAsync(cancel);

        async Task Run(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancel);
        }
    }

    /// <summary>A name that was checked to be one, in quotes, so that it is taken as it is written.</summary>
    static string Quoted(string name) => NameForm().IsMatch(name) ? $"\"{name}\"" : throw new InvalidOperationException("Not a name that can be written into SQL.");

    static string Name(string? value, string what) =>
        value is { Length: > 0 } && NameForm().IsMatch(value) && !value.StartsWith("pg_", StringComparison.Ordinal) && !value.StartsWith("azure", StringComparison.Ordinal) && value != "public"
            ? value
            : throw new InvalidOperationException($"{what} has to be a name of small letters, digits, '-' and '_', at most 63, and not one of PostgreSQL's or Azure's own.");

    static string Id(string? value, string what) =>
        Guid.TryParseExact(value, "D", out var id) ? id.ToString("D") : throw new InvalidOperationException($"{what} has to be a GUID.");

    static string Required(Func<string, string?> setting, string name) =>
        setting(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    [GeneratedRegex(@"^[a-z0-9_-]{1,63}\z")]
    private static partial Regex NameForm();
}
