using Amazon.DynamoDBv2;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Lambda;

/// <summary>
/// What Lambda's managed .NET runtime calls, as "Platform.Lambda::Platform.Lambda.Entry::HandleAsync": the event of the
/// function URL as it came, and the answer as it goes. A Stream both ways, so no serializer of Lambda's is needed. The runtime's
/// own program still needs Amazon.Lambda.Core beside this file: see the project file. The settings and the secret are read once
/// for each copy of the function, and read again only if that failed.
/// </summary>
public sealed class Entry
{
    static readonly Lock Lock = new();
    static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
    static Task<Receiver>? _receiver;
    static long _failedAt;

    // An instance method, as in every example of AWS's: the runtime makes one copy of the class and calls it.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Lambda's runtime calls it on an instance.")]
    public async Task<Stream> HandleAsync(Stream input)
    {
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer);
        Request request;
        try
        {
            request = FunctionUrl.Read(buffer.ToArray());
        }
        catch (Exception problem) when (problem is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new MemoryStream(Answer.Result(400, "malformed").Write());
        }

        Receiver receiver;
        try
        {
            receiver = await Made();
        }
        catch (Exception problem)
        {
            // Without its settings and its secret it can take nothing. Said once for each try, with what kind of trouble it was and
            // nothing of the values; tried again at most once in ten seconds.
            if (problem is not NotYet)
                await Console.Out.WriteLineAsync($$"""{"level":"error","message":"not ready ({{problem.GetType().Name}})"}""");
            // The page gets the same as when the store does not answer; GitHub gets "not stored", as then.
            var answer = request.Path == "/live.json" ? Receiver.NotRead() : Answer.Result(503, "not stored", ("retry-after", "10"));
            return new MemoryStream(answer.Write());
        }

        return new MemoryStream((await receiver.AnswerAsync(request, CancellationToken.None)).Write());
    }

    static Task<Receiver> Made()
    {
        lock (Lock)
        {
            if (_receiver is { IsFaulted: true } or { IsCanceled: true })
            {
                if (_failedAt == 0)
                    _failedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (System.Diagnostics.Stopwatch.GetElapsedTime(_failedAt) < Pause)
                    return Task.FromException<Receiver>(new NotYet());
                _receiver = null;
            }

            if (_receiver is null)
            {
                _failedAt = 0;
                _receiver = MakeAsync();
            }

            return _receiver;
        }
    }

    static async Task<Receiver> MakeAsync()
    {
        // A wrong setting or secret is a mistake of the stack: it is said by its kind, never its value, and answered with 503.
        var settings = Settings.Read(Environment.GetEnvironmentVariable);
        var region = Amazon.RegionEndpoint.GetBySystemName(settings.Region);
        // Short, so that a store that does not answer becomes 503 well within the ten seconds that GitHub waits.
        using var ssm = new AmazonSimpleSystemsManagementClient(new AmazonSimpleSystemsManagementConfig { RegionEndpoint = region, Timeout = TimeSpan.FromSeconds(3), MaxErrorRetry = 1 });
        var parameter = await ssm.GetParameterAsync(new GetParameterRequest { Name = settings.SecretParameter, WithDecryption = true });
        var secret = Feeds.ReadGitHubSecret(parameter.Parameter.Value);
        var dynamo = new AmazonDynamoDBClient(new AmazonDynamoDBConfig { RegionEndpoint = region, Timeout = TimeSpan.FromSeconds(3), MaxErrorRetry = 1 });
        return new Receiver(settings.Place, secret, new Dynamo(dynamo, settings.Table), TimeProvider.System, Console.Out);
    }

    /// <summary>The last try failed a moment ago: not tried again yet.</summary>
    sealed class NotYet : Exception;
}
