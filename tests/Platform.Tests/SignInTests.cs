using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>How the programs sign in to the database: with a token of their identity, or, only when asked, with a password. Without a database.</summary>
public sealed class SignInTests : IDisposable
{
    const string Client = "6f1c2a4e-0b7d-4e7a-9c55-3d2f8e1b9a10";
    const string Header = "header-that-proves-it";
    const string Endpoint = "http://localhost:42356/msi/token";
    readonly string _root = Path.Combine(Path.GetTempPath(), $"sign-in-{Guid.NewGuid():N}.pem");

    public void Dispose() => File.Delete(_root);

    static Func<string, string?> Settings(params (string Name, string Value)[] settings) =>
        name => settings.Where(setting => setting.Name == name).Select(setting => setting.Value).LastOrDefault();

    static (string, string)[] Entra(string connection = "Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyFull", params (string, string)[] more) =>
        [("PLATFORM_DATABASE", connection), ("PLATFORM_DATABASE_IDENTITY", Client), ("IDENTITY_ENDPOINT", Endpoint), ("IDENTITY_HEADER", Header), .. more];

    static string Refused(Func<string, string?> settings) =>
        Assert.Throws<InvalidOperationException>(() => Database.Open(settings, "test", new Platform(_ => Answer("{}")))).Message;

    [Fact]
    public void With_its_identity_it_needs_no_password()
    {
        using (var upper = Database.Open(Settings(Entra("Host=PSQL-Live.Postgres.Database.Azure.com;Username=id-live-app;SSL Mode=VerifyFull")), "test", new Platform(_ => Answer("{}"))))
            Assert.NotNull(upper);
        using var source = Database.Open(Settings(Entra()), "test", new Platform(_ => Answer("{}")));
        Assert.NotNull(source);
    }

    [Theory]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyFull;Password=secret-1", "has a password")]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyFull;Passfile=/tmp/x", "has a password")]
    [InlineData("Host=psql-live.postgres.database.azure.com;SSL Mode=VerifyFull", "no Username")]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app", "VerifyFull")]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=Require", "VerifyFull")]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyCA", "VerifyFull")]
    [InlineData("Host=db.example;Username=id-live-app;SSL Mode=VerifyFull", "one Azure Database")]
    [InlineData("Host=psql-live.postgres.database.azure.com,db.example;Username=id-live-app;SSL Mode=VerifyFull", "one Azure Database")]
    [InlineData("Host=.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyFull", "one Azure Database")]
    [InlineData("Host=postgres.database.azure.com.example;Username=id-live-app;SSL Mode=VerifyFull", "one Azure Database")]
    [InlineData("Host=psql-live.postgres.database.azure.com;Username=id-live-app;SSL Mode=VerifyFull;Root Certificate=/tmp/own.pem", "Root Certificate")]
    [InlineData("Host=127.0.0.1;Username=id-live-app;SSL Mode=Disable", "VerifyFull")]
    public void With_its_identity_a_connection_string_in_another_form_stops_the_start(string connection, string said)
    {
        var message = Refused(Settings(Entra(connection)));
        Assert.Contains(said, message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-1", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PLATFORM_DATABASE_SIGN_IN", "entra", null)]
    [InlineData("PLATFORM_DATABASE_SIGN_IN", "", null)]
    [InlineData("PLATFORM_DATABASE_SIGN_IN", "Password", "has to be")]
    [InlineData("PLATFORM_DATABASE_SIGN_IN", "none", "has to be")]
    [InlineData("PLATFORM_DATABASE_IDENTITY", "", "PLATFORM_DATABASE_IDENTITY is not set")]
    [InlineData("PLATFORM_DATABASE_IDENTITY", "id-live-app", "GUID")]
    [InlineData("PLATFORM_DATABASE_IDENTITY", "{6f1c2a4e-0b7d-4e7a-9c55-3d2f8e1b9a10}", "GUID")]
    [InlineData("IDENTITY_HEADER", "", "IDENTITY_HEADER is not set")]
    [InlineData("IDENTITY_ENDPOINT", "", "IDENTITY_ENDPOINT is not set")]
    [InlineData("IDENTITY_ENDPOINT", "http://169.254.169.254/metadata/identity/oauth2/token", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "https://tokens.example/msi/token", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "http://localhost.example/msi/token", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "http://localhost:42356/msi/token?resource=other", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "http://someone@localhost:42356/msi/token", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "file:///msi/token", "on this machine")]
    // .NET itself makes "loopback" into "localhost", so it is never asked of a name server.
    [InlineData("IDENTITY_ENDPOINT", "http://loopback:42356/msi/token", null)]
    [InlineData("IDENTITY_ENDPOINT", "http://localhost.:42356/msi/token", "on this machine")]
    [InlineData("IDENTITY_ENDPOINT", "http://LOCALHOST:42356/msi/token", null)]
    [InlineData("IDENTITY_ENDPOINT", "http://127.0.0.1:42356/msi/token", null)]
    [InlineData("IDENTITY_ENDPOINT", "http://[::1]:42356/msi/token", null)]
    public void Each_setting_of_the_identity_is_checked(string name, string value, string? said)
    {
        var settings = Settings(Entra(more: (name, value)));
        if (said is null)
        {
            using var source = Database.Open(settings, "test", new Platform(_ => Answer("{}")));
        }
        else
        {
            Assert.Contains(said, Refused(settings), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_password_only_when_it_is_asked_for_and_never_where_there_is_an_identity()
    {
        const string connection = "Host=127.0.0.1;Username=platform;Password=secret-1;Database=platform";
        using (var source = Database.Open(Settings(("PLATFORM_DATABASE", connection), ("PLATFORM_DATABASE_SIGN_IN", "password")), "test"))
            Assert.NotNull(source);
        Assert.Contains("has a password", Refused(Settings(("PLATFORM_DATABASE", connection))), StringComparison.Ordinal);
        var there = Refused(Settings(("PLATFORM_DATABASE", connection), ("PLATFORM_DATABASE_SIGN_IN", "password"), ("IDENTITY_ENDPOINT", Endpoint)));
        Assert.Contains("has an identity", there, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-1", there, StringComparison.Ordinal);
        Assert.Equal("PLATFORM_DATABASE is not set.", Refused(Settings(("PLATFORM_DATABASE_SIGN_IN", "password"))));
        Assert.Contains("is in Azure", Refused(Settings(("PLATFORM_DATABASE", "Host=psql-live.postgres.database.azure.com;Username=platform;Password=secret-1"), ("PLATFORM_DATABASE_SIGN_IN", "password"))), StringComparison.Ordinal);
    }

    // The token.

    [Fact]
    public async Task A_token_is_asked_for_the_database_with_the_identity_and_the_header()
    {
        var asked = new List<HttpRequestMessage>();
        using var tokens = new EntraTokens(new Uri(Endpoint), Header, Client, new Platform(request => { asked.Add(request); return Answer(Json(Token("one"))); }));
        Assert.Equal(Token("one"), await tokens.GetAsync(CancellationToken.None));
        var request = Assert.Single(asked);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"http://localhost:42356/msi/token?api-version=2019-08-01&resource=https%3A%2F%2Fossrdbms-aad.database.windows.net&client_id={Client}", request.RequestUri!.AbsoluteUri);
        Assert.Equal(Header, Assert.Single(request.Headers.GetValues("X-IDENTITY-HEADER")));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"access_token":"a.b.c"}""")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{"token":"a.b.c"}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":5}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":""}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"a.b"}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"a..c"}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"a.b.c;Host=elsewhere"}""")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"a.b.c\n"}""")]
    public async Task An_answer_without_a_token_is_no_sign_in_and_is_not_repeated(HttpStatusCode status, string body)
    {
        using var tokens = new EntraTokens(new Uri(Endpoint), Header, Client, new Platform(_ => Answer(body, status)));
        var problem = await Assert.ThrowsAsync<NotSignedInException>(() => tokens.GetAsync(CancellationToken.None).AsTask());
        Assert.DoesNotContain("a.b.c", problem.ToString(), StringComparison.Ordinal);
        // Like a database that is away: the worker tries again later, and the API says 503.
        Assert.True(Trouble.Is(problem));
    }

    [Fact]
    public async Task A_platform_that_does_not_answer_is_no_sign_in()
    {
        using var tokens = new EntraTokens(new Uri("http://127.0.0.1:1/msi/token"), Header, Client);
        Assert.True(Trouble.Is(await Assert.ThrowsAsync<NotSignedInException>(() => tokens.GetAsync(CancellationToken.None).AsTask())));
    }

    [Fact]
    public async Task A_token_that_is_too_long_is_refused()
    {
        using var tokens = new EntraTokens(new Uri(Endpoint), Header, Client, new Platform(_ => Answer(Json("a." + new string('b', 16 * 1024) + ".c"))));
        await Assert.ThrowsAsync<NotSignedInException>(() => tokens.GetAsync(CancellationToken.None).AsTask());
    }

    // The token as the password, sent to a server that speaks PostgreSQL's beginning, behind TLS that is checked.

    [Fact]
    public async Task Each_new_connection_signs_in_with_a_new_token_as_the_identity()
    {
        using var server = new Beginning(_root);
        var number = 0;
        var platform = new Platform(_ => Answer(Json(Token($"n{Interlocked.Increment(ref number)}"))));
        var connection = $"Host=127.0.0.1;Port={server.Port};Username=id-live-app;Database=platform;SSL Mode=VerifyFull;Root Certificate={_root};Pooling=false";
        await using var source = Database.Open(Settings(Entra(connection)), "test", platform, Here);
        for (var time = 1; time <= 2; time++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await source.OpenConnectionAsync());
            var (user, password) = await server.NextAsync();
            Assert.Equal("id-live-app", user);
            Assert.Equal(Token($"n{time}"), password);
        }
    }

    [Fact]
    public async Task The_token_goes_only_to_the_server_whose_name_was_checked()
    {
        using var server = new Beginning(_root, name: "other.example");
        var platform = new Platform(_ => Answer(Json(Token("one"))));
        var connection = $"Host=127.0.0.1;Port={server.Port};Username=id-live-app;Database=platform;SSL Mode=VerifyFull;Root Certificate={_root};Pooling=false";
        await using var source = Database.Open(Settings(Entra(connection)), "test", platform, Here);
        var problem = await Assert.ThrowsAnyAsync<Exception>(async () => await source.OpenConnectionAsync());
        Assert.Contains(Chain(problem), inner => inner is System.Security.Authentication.AuthenticationException);
        Assert.False(server.GotPassword);
    }

    [Fact]
    public async Task Without_a_token_the_database_is_as_good_as_away()
    {
        using var server = new Beginning(_root);
        var platform = new Platform(_ => Answer("""{"error":"no identity"}""", HttpStatusCode.BadRequest));
        var connection = $"Host=127.0.0.1;Port={server.Port};Username=id-live-app;Database=platform;SSL Mode=VerifyFull;Root Certificate={_root};Pooling=false";
        await using var source = Database.Open(Settings(Entra(connection)), "test", platform, Here);
        var problem = await Assert.ThrowsAnyAsync<Exception>(async () => await source.OpenConnectionAsync());
        // So the worker tries again later, and the API says 503 and not 500.
        Assert.True(Trouble.Is(problem), problem.ToString());
        Assert.False(server.GotPassword);
    }

    [Fact]
    public async Task The_platform_s_answer_is_not_followed_elsewhere()
    {
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        using var platform = new TcpListener(IPAddress.Loopback, 0);
        platform.Start();
        var port = ((IPEndPoint)platform.LocalEndpoint).Port;
        var answered = Task.Run(async () =>
        {
            using var client = await platform.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var asked = new byte[4096];
            _ = await stream.ReadAsync(asked);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/token\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });
        using var tokens = new EntraTokens(new Uri($"http://127.0.0.1:{port}/msi/token"), Header, Client);
        await Assert.ThrowsAsync<NotSignedInException>(() => tokens.GetAsync(CancellationToken.None).AsTask());
        await answered;
        await Task.Delay(200);
        Assert.False(elsewhere.Pending(), "the header went to the address that the answer named");
    }

    /// <summary>The stand-in server, with a root of the test's own: the only other server a token may go to.</summary>
    internal static readonly Database.Server Here = new(host => host == "127.0.0.1", OwnRoot: true);

    internal static string Token(string middle) => $"eyJ0eXAiOiJKV1QifQ.{middle}-x_y.c2lnbmF0dXJl";

    internal static string Json(string token) => $$"""{"access_token":"{{token}}","expires_on":"1764633600","resource":"https://ossrdbms-aad.database.windows.net","token_type":"Bearer"}""";

    static IEnumerable<Exception> Chain(Exception? problem)
    {
        for (; problem is not null; problem = problem.InnerException)
            yield return problem;
    }

    internal static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The platform's address for tokens, as a test wants it to answer.</summary>
    internal sealed class Platform(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    /// <summary>
    /// The beginning of PostgreSQL: TLS with a certificate for 127.0.0.1 (or another name), the start, a request for the password
    /// in plain text, and then an error. It notes who came and with which password.
    /// </summary>
    internal sealed class Beginning : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly X509Certificate2 _certificate;
        readonly System.Threading.Channels.Channel<(string User, string Password)> _came = System.Threading.Channels.Channel.CreateUnbounded<(string, string)>();
        readonly CancellationTokenSource _over = new();

        public Beginning(string root, string? name = null)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={name ?? "127.0.0.1"}", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            if (name is null)
                names.AddIpAddress(IPAddress.Loopback);
            else
                names.AddDnsName(name);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
            File.WriteAllText(root, made.ExportCertificatePem());
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public bool GotPassword => _came.Reader.TryPeek(out _);

        /// <summary>The databases that were asked for, in their order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Databases { get; } = new();

        public async Task<(string User, string Password)> NextAsync()
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await _came.Reader.ReadAsync(wait.Token);
        }

        async Task ServeAsync()
        {
            while (!_over.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_over.Token);
                }
                catch (Exception) when (_over.IsCancellationRequested)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            await TalkAsync(client.GetStream());
                        }
                        catch (Exception problem) when (problem is IOException or System.Security.Authentication.AuthenticationException)
                        {
                            // The client went, for example because the certificate is not for the name it wanted.
                        }
                    }
                });
            }
        }

        async Task TalkAsync(NetworkStream network)
        {
            var asked = await ReadExactlyAsync(network, 8);
            if (BinaryPrimitives.ReadInt32BigEndian(asked.AsSpan(4)) != 80877103)
                return;
            await network.WriteAsync("S"u8.ToArray());
            await using var tls = new SslStream(network);
            await tls.AuthenticateAsServerAsync(_certificate);
            var start = await ReadMessageAsync(tls, typed: false);
            // After the length come four bytes of the version, then names and values, each ending with a zero. The version is
            // read as part of the first name, which is never "user", so it does no harm.
            var words = Encoding.UTF8.GetString(start.AsSpan(4)).Split('\0');
            var user = words[Array.IndexOf(words, "user") + 1];
            Databases.Enqueue(words[Array.IndexOf(words, "database") + 1]);
            // AuthenticationCleartextPassword.
            await tls.WriteAsync(new byte[] { (byte)'R', 0, 0, 0, 8, 0, 0, 0, 3 });
            var password = await ReadMessageAsync(tls, typed: true);
            await _came.Writer.WriteAsync((user, Encoding.UTF8.GetString(password).TrimEnd('\0')));
            var error = Encoding.UTF8.GetBytes("SFATAL\0C28P01\0Mnot here\0\0");
            var message = new byte[5 + error.Length];
            message[0] = (byte)'E';
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), 4 + error.Length);
            error.CopyTo(message, 5);
            await tls.WriteAsync(message);
        }

        static async Task<byte[]> ReadMessageAsync(Stream stream, bool typed)
        {
            if (typed)
                await ReadExactlyAsync(stream, 1);
            var length = BinaryPrimitives.ReadInt32BigEndian(await ReadExactlyAsync(stream, 4));
            var rest = await ReadExactlyAsync(stream, length - 4);
            return typed ? rest : [.. new byte[4], .. rest];
        }

        static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes);
            return bytes;
        }

        public void Dispose()
        {
            _over.Cancel();
            _listener.Stop();
            _certificate.Dispose();
            _over.Dispose();
        }
    }
}
