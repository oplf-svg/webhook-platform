using System.Net;
using System.Text.Json;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Platform.Healer;

namespace Platform.HealerAws;

/// <summary>The arena's receiver as a function on AWS: asked at its public address, and put right by its number of copies and its pointer.</summary>
public sealed class LambdaTarget(IAmazonLambda lambda, HttpClient http, string function, string alias, Uri address) : ITarget
{
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(3);

    readonly Uri _question = new(address, "/live.json");

    public async Task<Look> AskAsync(CancellationToken cancel)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        end.CancelAfter(Longest);
        try
        {
            using var answer = await http.GetAsync(_question, end.Token);
            // What AWS says for a function that may not run, or has no copy left.
            if (answer.StatusCode == HttpStatusCode.TooManyRequests)
                return Look.Refused;
            if (answer.StatusCode != HttpStatusCode.OK)
                return Look.Wrong;
            using var read = JsonDocument.Parse(await answer.Content.ReadAsByteArrayAsync(end.Token));
            return read.RootElement.ValueKind == JsonValueKind.Object && read.RootElement.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array
                ? Look.Right
                : Look.Wrong;
        }
        catch (Exception problem) when (problem is HttpRequestException or JsonException or IOException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            return Look.Wrong;
        }
    }

    public async Task<int> CopiesAsync(CancellationToken cancel) =>
        // Without a number of its own, AWS lets it run as often as the account may.
        (await lambda.GetFunctionConcurrencyAsync(new GetFunctionConcurrencyRequest { FunctionName = function }, cancel)).ReservedConcurrentExecutions ?? int.MaxValue;

    public Task AllowAsync(int copies, CancellationToken cancel) =>
        lambda.PutFunctionConcurrencyAsync(new PutFunctionConcurrencyRequest { FunctionName = function, ReservedConcurrentExecutions = copies }, cancel);

    public async Task<string> VersionAsync(CancellationToken cancel) =>
        (await lambda.GetAliasAsync(new GetAliasRequest { FunctionName = function, Name = alias }, cancel)).FunctionVersion;

    public Task PointAsync(string version, CancellationToken cancel) =>
        lambda.UpdateAliasAsync(new UpdateAliasRequest { FunctionName = function, Name = alias, FunctionVersion = version }, cancel);
}
