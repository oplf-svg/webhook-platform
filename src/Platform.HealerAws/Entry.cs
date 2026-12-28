using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Platform.Healer;

namespace Platform.HealerAws;

/// <summary>
/// What Lambda calls, as "Platform.HealerAws::Platform.HealerAws.Entry::HandleAsync", when a round begins: {"round": "..."}. The round's
/// name is all that it is told, and is only used to say under what name to write down what it saw. Anything else in the message
/// stops it, so nobody can give it a hint by mistake.
/// </summary>
public sealed partial class Entry
{
    internal static readonly TimeSpan OneCall = TimeSpan.FromSeconds(2);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Lambda's runtime calls it on an instance.")]
    public async Task<Stream> HandleAsync(Stream input)
    {
        var round = await RoundAsync(input);
        var settings = Settings.Read(Environment.GetEnvironmentVariable);
        var region = Amazon.RegionEndpoint.GetBySystemName(settings.Region);
        // The healer waits five seconds for a look and its repair, two calls. A library that tried again by itself could put
        // something right after the healer has given up, and nobody would know. The healer tries again at its next look.
        using var lambda = new AmazonLambdaClient(new AmazonLambdaConfig { RegionEndpoint = region, Timeout = OneCall, MaxErrorRetry = 0 });
        using var dynamo = new AmazonDynamoDBClient(new AmazonDynamoDBConfig { RegionEndpoint = region, Timeout = OneCall, MaxErrorRetry = 0 });
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        var (seen, written) = await HealAsync(settings, round, lambda, dynamo, http, TimeProvider.System, CancellationToken.None);
        return new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { seen, written }));
    }

    internal static async Task<(int Seen, int Written)> HealAsync(Settings settings, string round, IAmazonLambda lambda, IAmazonDynamoDB dynamo, HttpClient http, TimeProvider clock, CancellationToken cancel)
    {
        // Written down beside the looking, so that a slow log never keeps the healer from healing.
        var said = Channel.CreateUnbounded<Moment>(new UnboundedChannelOptions { SingleReader = true });
        var writing = WriteAsync(dynamo, settings.Moments, round, said.Reader);
        var healer = new Healer.Healer(
            new LambdaTarget(lambda, http, settings.Function, settings.Alias, settings.Address),
            new DynamoRecords(dynamo, settings.Records), new DynamoRecords(dynamo, settings.Copy), settings.Copies, clock, moment => said.Writer.TryWrite(moment));
        try
        {
            await healer.RunAsync(settings.Length, cancel);
        }
        finally
        {
            said.Writer.Complete();
        }

        return await writing;
    }

    /// <summary>Each moment once and for good, numbered, so that one that is missing shows.</summary>
    static async Task<(int Seen, int Written)> WriteAsync(IAmazonDynamoDB dynamo, string table, string round, ChannelReader<Moment> said)
    {
        var (number, written) = (0, 0);
        await foreach (var moment in said.ReadAllAsync())
        {
            number++;
            try
            {
                await dynamo.PutItemAsync(new PutItemRequest
                {
                    TableName = table,
                    ConditionExpression = "attribute_not_exists(pk)",
                    Item = new()
                    {
                        ["pk"] = new() { S = round },
                        ["number"] = new() { N = number.ToString(CultureInfo.InvariantCulture) },
                        ["at"] = new() { S = moment.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) },
                        ["word"] = new() { S = moment.Word.ToString() },
                        ["count"] = new() { N = moment.Count.ToString(CultureInfo.InvariantCulture) },
                    },
                });
                written++;
            }
            catch (ConditionalCheckFailedException)
            {
                await Console.Out.WriteLineAsync($$"""{"level":"error","message":"moment {{number}} was there already"}""");
            }
            catch (Exception problem)
            {
                // Whatever it was: one moment that is lost must not take the others with it.
                await Console.Out.WriteLineAsync($$"""{"level":"error","message":"moment {{number}} was not written ({{problem.GetType().Name}})"}""");
            }
        }

        return (number, written);
    }

    internal static async Task<string> RoundAsync(Stream input)
    {
        using var json = await JsonDocument.ParseAsync(input);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.EnumerateObject().ToList() is [{ Name: "round", Value.ValueKind: JsonValueKind.String } only]
            && RoundForm().IsMatch(only.Value.GetString()!)
            ? only.Value.GetString()!
            : throw new ArgumentException("The message has to be {\"round\": \"...\"} and nothing else.", nameof(input));
    }

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}-[a-z0-9]{6}\z")]
    private static partial Regex RoundForm();
}
