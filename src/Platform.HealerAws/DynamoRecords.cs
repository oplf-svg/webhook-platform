using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Platform.Healer;

namespace Platform.HealerAws;

/// <summary>
/// A DynamoDB table with the key "pk", read as it was last written. A record is its fields in the order of their names, each with its
/// kind, so that the same record is always the same text, and the text gives back the same record.
/// </summary>
public sealed class DynamoRecords(IAmazonDynamoDB client, string table) : IRecords
{
    const string Key = "pk";
    const string Unknown = "a kind that the receiver does not write";

    public async Task<IReadOnlyDictionary<string, string>> ReadAsync(CancellationToken cancel)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, AttributeValue>? from = null;
        do
        {
            // Consistent: a reading that lags behind would look like damage.
            var page = await client.ScanAsync(new ScanRequest { TableName = table, ConsistentRead = true, ExclusiveStartKey = from }, cancel);
            foreach (var item in page.Items ?? [])
                found[item[Key].S] = Write(item);
            from = page.LastEvaluatedKey;
        }
        while (from is { Count: > 0 });

        return found;
    }

    public Task WriteAsync(string key, string record, CancellationToken cancel)
    {
        var item = Read(record);
        return item[Key].S == key
            ? client.PutItemAsync(new PutItemRequest { TableName = table, Item = item }, cancel)
            : throw new ArgumentException("The record is another's.", nameof(record));
    }

    internal static string Write(Dictionary<string, AttributeValue> item)
    {
        var written = new JsonObject();
        foreach (var (name, value) in item.OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            written[name] = value switch
            {
                { S: { } text } => new JsonObject { ["S"] = text },
                { N: { } number } => new JsonObject { ["N"] = number },
                { BOOL: { } flag } => new JsonObject { ["BOOL"] = flag },
                { NULL: true } => new JsonObject { ["NULL"] = true },
                // The receiver writes no other kind. Such a record is unlike every known one, so the known one is written back; and it
                // cannot be written itself. To stop here would leave all the others as they are.
                _ => new JsonObject { [Unknown] = true },
            };
        }

        return written.ToJsonString();
    }

    internal static Dictionary<string, AttributeValue> Read(string record)
    {
        using var json = JsonDocument.Parse(record);
        return json.RootElement.EnumerateObject().ToDictionary(field => field.Name, field =>
        {
            var one = field.Value.EnumerateObject().Single();
            return one.Name switch
            {
                "S" => new AttributeValue { S = one.Value.GetString() },
                "N" => new AttributeValue { N = one.Value.GetString() },
                "BOOL" => new AttributeValue { BOOL = one.Value.GetBoolean() },
                "NULL" => new AttributeValue { NULL = true },
                _ => throw new NotSupportedException("A field of a kind that the receiver does not write."),
            };
        }, StringComparer.Ordinal);
    }
}
