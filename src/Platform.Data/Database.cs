using System.Net;
using Npgsql;

namespace Platform.Data;

public static class Database
{
    // A process can stop at any moment, also while it holds rows. These make sure that the database lets go of them.
    const string Limits = "-c statement_timeout=5s -c lock_timeout=2s -c idle_in_transaction_session_timeout=5s -c transaction_timeout=10s";

    /// <summary>
    /// How the programs open the database. Unless PLATFORM_DATABASE_SIGN_IN says "password", they sign in to Azure Database
    /// for PostgreSQL with a token of their identity in Microsoft Entra: then the connection string may have no password, one
    /// server of Azure's, and nothing less than verify-full. A password is for tests and for a server outside Azure. It is
    /// refused for a server in Azure and wherever Container Apps gives the program an identity. The wall that holds in any
    /// case is the server's own: with Entra only, it takes no password at all.
    /// </summary>
    public static NpgsqlDataSource Open(Func<string, string?> setting, string name, HttpMessageHandler? identity = null) =>
        Open(setting, name, identity, Server.Azure);

    /// <summary>Which servers may get a token, and whether a root of one's own may vouch for them. Tests put a server of their own here.</summary>
    internal sealed record Server(Func<string, bool> MayHaveToken, bool OwnRoot)
    {
        const string Ending = ".postgres.database.azure.com";

        public static readonly Server Azure = new(host => host.Length > Ending.Length && host.EndsWith(Ending, StringComparison.OrdinalIgnoreCase), OwnRoot: false);
    }

    internal static NpgsqlDataSource Open(Func<string, string?> setting, string name, HttpMessageHandler? identity, Server server)
    {
        var connection = Required(setting, "PLATFORM_DATABASE");
        switch (setting("PLATFORM_DATABASE_SIGN_IN"))
        {
            case "password":
                // Read from the environment itself too, so that no word on the command line can hide that the platform gives one.
                if (!string.IsNullOrEmpty(setting("IDENTITY_ENDPOINT")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT"))
                    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CONTAINER_APP_NAME")))
                    throw new InvalidOperationException("PLATFORM_DATABASE_SIGN_IN is \"password\", but this program has an identity: here it signs in with that.");
                if (Server.Azure.MayHaveToken(new NpgsqlConnectionStringBuilder(connection).Host ?? ""))
                    throw new InvalidOperationException("PLATFORM_DATABASE_SIGN_IN is \"password\", but the database is in Azure: there it is signed in to with an identity.");
                return OpenWithPassword(connection, name);
            case null or "" or "entra":
                break;
            default:
                throw new InvalidOperationException("PLATFORM_DATABASE_SIGN_IN has to be \"entra\" (the same as not set) or \"password\".");
        }

        var builder = Builder(connection, name);
        var settings = builder.ConnectionStringBuilder;
        if (!string.IsNullOrEmpty(settings.Password) || !string.IsNullOrEmpty(settings.Passfile))
            throw new InvalidOperationException("PLATFORM_DATABASE has a password, but this program signs in with its identity, and nothing else may work.");
        if (string.IsNullOrEmpty(settings.Username))
            throw new InvalidOperationException("PLATFORM_DATABASE has no Username: it has to be the name of the identity.");
        if (settings.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("PLATFORM_DATABASE has to say SSL Mode=VerifyFull: the token is sent only to the server whose name was checked.");
        // One server, and one of Azure's: the token is good for every database server in Azure, so it goes to no other.
        if (settings.Host is not { } host || host.Contains(',', StringComparison.Ordinal) || !server.MayHaveToken(host))
            throw new InvalidOperationException("PLATFORM_DATABASE has to name one Azure Database for PostgreSQL server as its Host.");
        if (!string.IsNullOrEmpty(settings.RootCertificate) && !server.OwnRoot)
            throw new InvalidOperationException("PLATFORM_DATABASE may not name a Root Certificate: the server is vouched for by the public roots.");
        // Only a password may be asked for, which is where the token goes, and no other way of encryption than TLS.
        settings.RequireAuth = "Password";
        settings.GssEncryptionMode = GssEncryptionMode.Disable;

        // A token first, then TLS to a server elsewhere in Azure: more than the three seconds that a database beside the program
        // needs. Whatever the connection string says is replaced, as with the other limits.
        settings.Timeout = 10;
        var tokens = new EntraTokens(Endpoint(Required(setting, "IDENTITY_ENDPOINT")), Required(setting, "IDENTITY_HEADER"), ClientId(Required(setting, "PLATFORM_DATABASE_IDENTITY")), identity);
        // A new token for each new connection that is made (one from the pool is not signed in again): Microsoft's pages give
        // its life in more than one way, so none is kept.
        builder.UsePasswordProvider(_ => throw new NotSupportedException("This program opens connections only asynchronously."), (_, cancel) => tokens.GetAsync(cancel));
        return builder.Build();
    }

    /// <summary>With the password in the connection string: for tests, and for PLATFORM_DATABASE_SIGN_IN=password.</summary>
    public static NpgsqlDataSource OpenWithPassword(string connection, string name) => Builder(connection, name).Build();

    static NpgsqlDataSourceBuilder Builder(string connection, string name)
    {
        var builder = new NpgsqlDataSourceBuilder(connection);
        builder.ConnectionStringBuilder.ApplicationName = name;
        builder.ConnectionStringBuilder.Options = Limits;
        builder.ConnectionStringBuilder.Timeout = 3;
        builder.ConnectionStringBuilder.CommandTimeout = 8;
        // What takes too long is cut off and not cancelled. A commit that waits for a standby and is cancelled would be
        // answered with a yes, although the standby does not have it.
        builder.ConnectionStringBuilder.CancellationTimeout = -1;
        return builder;
    }

    /// <summary>The platform's own address for tokens is on this machine. Anything else would get the identity's secret header.</summary>
    static Uri Endpoint(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && (uri.Host == "localhost" || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address))
            ? uri
            : throw new InvalidOperationException("IDENTITY_ENDPOINT has to be an address on this machine, without a query.");

    static string ClientId(string text) =>
        Guid.TryParseExact(text, "D", out var id) ? id.ToString("D") : throw new InvalidOperationException("PLATFORM_DATABASE_IDENTITY has to be the client id of the identity, a GUID.");

    static string Required(Func<string, string?> setting, string name) =>
        setting(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");
}
