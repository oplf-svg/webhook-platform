using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Lambda;

/// <summary>
/// The store in one DynamoDB table. A delivery is an item under "d#" and the SHA-256 of its body, put only if it is not there:
/// that is "once". A run is an item under "r#", the repository and its id, which moves only forward: its rank must be greater.
/// Both are written in one transaction, so a new delivery is counted in the run exactly once. The page reads the index
/// "newest", which only runs that the repository started itself are in.
/// </summary>
public sealed class Dynamo(IAmazonDynamoDB client, string table) : IStore
{
    public const string Newest = "newest";

    /// <summary>The table it keeps everything in.</summary>
    public string Table => table;
    const string Failed = "ConditionalCheckFailed";
    const int Tries = 5;

    /// <summary>
    /// GitHub sends the news of one run within moments, so two copies of the function often write the same run at once, and
    /// DynamoDB cancels one of the two. That one is tried again here, a few times, a little later each time: GitHub would not
    /// send it again. Trying again is safe, because the delivery is put only if it is not there.
    /// </summary>
    public async Task<Taken> TakeAsync(Arrival arrival, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TakeOnceAsync(arrival, cancel);
            }
            catch (TransactionCanceledException problem) when (attempt < Tries && problem.CancellationReasons?.Any(reason => reason.Code == "TransactionConflict") == true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(20, 60) * attempt), cancel);
            }
        }
    }

    async Task<Taken> TakeOnceAsync(Arrival arrival, CancellationToken cancel)
    {
        if (arrival.Run is not { } run)
        {
            try
            {
                await client.PutItemAsync(new PutItemRequest { TableName = table, Item = Delivery(arrival), ConditionExpression = "attribute_not_exists(pk)" }, cancel);
                return Taken.New;
            }
            catch (ConditionalCheckFailedException)
            {
                return Taken.Already;
            }
        }

        try
        {
            await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [PutDelivery(arrival), Forward(run)] }, cancel);
            return Taken.New;
        }
        catch (TransactionCanceledException problem) when (Reason(problem, 0) == Failed)
        {
            return Taken.Already;
        }
        catch (TransactionCanceledException problem) when (Reason(problem, 1) == Failed)
        {
            // The run knows something newer already. The delivery is still new, and is counted.
        }

        try
        {
            await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [PutDelivery(arrival), Counted(run)] }, cancel);
            return Taken.New;
        }
        catch (TransactionCanceledException problem) when (Reason(problem, 0) == Failed)
        {
            return Taken.Already;
        }
    }

    public async Task<IReadOnlyList<LiveRun>> NewestAsync(string repository, CancellationToken cancel)
    {
        var answer = await client.QueryAsync(new QueryRequest
        {
            TableName = table,
            IndexName = Newest,
            KeyConditionExpression = "shown_pk = :repository",
            ExpressionAttributeValues = new() { [":repository"] = Text(repository) },
            ScanIndexForward = false,
            Limit = 50,
        }, cancel);
        return [.. (answer.Items ?? []).Select(item => new LiveRun(
            long.Parse(item["run"].N, CultureInfo.InvariantCulture), int.Parse(item["attempt"].N, CultureInfo.InvariantCulture), item["workflow"].S, item["event"].S,
            item["status"].S, Maybe(item, "conclusion"), Moment(item["created_at"].S), Maybe(item, "started_at") is { } started ? Moment(started) : null, Moment(item["updated_at"].S)))];
    }

    static string? Reason(TransactionCanceledException problem, int index) =>
        problem.CancellationReasons is { } reasons && reasons.Count > index ? reasons[index].Code : null;

    static Dictionary<string, AttributeValue> Delivery(Arrival arrival)
    {
        var item = new Dictionary<string, AttributeValue>
        {
            ["pk"] = Text($"d#{arrival.Fingerprint}"),
            // Kept for good, as on Azure: a recorded body that came again after it was gone would count as new.
            ["received_at"] = Text(Written(arrival.At)),
        };
        if (arrival.Run is { } run)
            item["about"] = Text(Key(run));
        if (arrival.Aside is { } aside)
            item["aside"] = Text(aside);
        return item;
    }

    TransactWriteItem PutDelivery(Arrival arrival) =>
        new() { Put = new Put { TableName = table, Item = Delivery(arrival), ConditionExpression = "attribute_not_exists(pk)" } };

    /// <summary>Every field from this delivery, if it is newer than what the run has, and one more delivery counted.</summary>
    TransactWriteItem Forward(Run run)
    {
        var values = new Dictionary<string, AttributeValue>
        {
            [":repository"] = Text(run.Repository),
            [":run"] = new() { N = run.Id.ToString(CultureInfo.InvariantCulture) },
            [":attempt"] = new() { N = run.Attempt.ToString(CultureInfo.InvariantCulture) },
            [":workflow"] = Text(run.Workflow),
            [":event"] = Text(run.Event),
            [":status"] = Text(run.Status),
            [":conclusion"] = run.Conclusion is null ? new() { NULL = true } : Text(run.Conclusion),
            [":created_at"] = Text(Written(run.CreatedAt)),
            [":started_at"] = run.StartedAt is { } started ? Text(Written(started)) : new() { NULL = true },
            [":updated_at"] = Text(Written(run.UpdatedAt)),
            [":rank"] = Text(Rank.Of(run)),
            [":from_fork"] = new() { BOOL = run.FromFork },
            [":one"] = new() { N = "1" },
        };
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in new[] { "repository", "run", "attempt", "workflow", "event", "status", "conclusion", "created_at", "started_at", "updated_at", "rank", "from_fork" })
            names[$"#{field}"] = field;
        var set = string.Join(", ", names.Keys.Select(name => $"{name} = :{name[1..]}"));
        string shown;
        if (run.FromFork)
        {
            // A run of a fork's pull request is kept, and has no place among the newest: so it is never shown.
            shown = " REMOVE shown_pk, shown_sk";
        }
        else
        {
            values[":shown_pk"] = Text(run.Repository);
            values[":shown_sk"] = Text(Rank.Shown(run));
            set += ", shown_pk = :shown_pk, shown_sk = :shown_sk";
            shown = "";
        }

        return new()
        {
            Update = new Update
            {
                TableName = table,
                Key = new() { ["pk"] = Text(Key(run)) },
                UpdateExpression = $"SET {set} ADD seen :one{shown}",
                // A run without a rank, which only a hand could make, takes the next news instead of staying as it is for good.
                ConditionExpression = "attribute_not_exists(pk) OR attribute_not_exists(#rank) OR #rank < :rank",
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values,
            },
        };
    }

    /// <summary>Only one more delivery counted: the run stays as it is.</summary>
    TransactWriteItem Counted(Run run) => new()
    {
        Update = new Update
        {
            TableName = table,
            Key = new() { ["pk"] = Text(Key(run)) },
            UpdateExpression = "ADD seen :one",
            ConditionExpression = "attribute_exists(pk)",
            ExpressionAttributeValues = new() { [":one"] = new() { N = "1" } },
        },
    };

    static string Key(Run run) => $"r#{run.Repository}#{run.Id.ToString(CultureInfo.InvariantCulture)}";

    static AttributeValue Text(string text) => new() { S = text };

    static string? Maybe(Dictionary<string, AttributeValue> item, string name) => item.TryGetValue(name, out var value) && value.NULL != true ? value.S : null;

    static string Written(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    static DateTime Moment(string text) => DateTime.ParseExact(text, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
