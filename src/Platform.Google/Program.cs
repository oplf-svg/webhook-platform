using Platform.Core;
using Platform.Google;
using Platform.Receiving;

// The receiver on Google's Cloud Run, started as "/usr/bin/dotnet /app/google/Platform.Google.dll". A wrong setting is a mistake of the
// stack: it stops the start with exit code 2 and the name of the setting, never its value, so that the new revision never takes a
// request.
Settings settings;
try
{
    settings = Settings.Read(Environment.GetEnvironmentVariable);
}
catch (InvalidOperationException problem)
{
    await Console.Error.WriteLineAsync($$"""{"severity":"ERROR","message":{{System.Text.Json.JsonSerializer.Serialize(problem.Message)}}}""");
    return 2;
}

// Short, so that a store that does not answer becomes 503 well within the ten seconds that GitHub waits. Nothing follows a redirect.
using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(3) };
using var metadata = new MetadataTokens(http, TimeProvider.System);
ITokens tokens = settings.Emulator is null ? metadata : new EmulatorTokens();
var api = settings.Emulator is null ? Firestore.Google : new Uri($"http://{settings.Emulator}/v1/");

var app = Server.Build(settings, async () =>
{
    var secret = Feeds.ReadGitHubSecret(await SecretManager.ReadAsync(http, tokens, settings.Project, settings.SecretName, CancellationToken.None));
    return new Receiver(settings.Place, secret, new Firestore(http, api, settings.Project, tokens), TimeProvider.System, Console.Out);
});
await app.RunAsync();
return 0;
