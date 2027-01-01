using System.Text.Json;
using Platform.Core;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// The pipeline of event-pipeline-lab reads the same events in another language. Its examples say what each body is, and why
/// not. Both have to say the same, word for word.
/// </summary>
public sealed class BodiesTests
{
    [Fact]
    public void Both_readers_say_the_same()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "bodies.jsonl"));
        var different = new List<string>();
        foreach (var line in lines)
        {
            using var example = JsonDocument.Parse(line);
            var (name, theirs) = (example.RootElement.GetProperty("name").GetString(), example.RootElement.GetProperty("says").GetString());
            var ours = Says(example.RootElement.GetProperty("body").GetBytesFromBase64());
            if (ours != theirs)
                different.Add($"{name}: they say \"{theirs}\", we say \"{ours}\"");
        }

        Assert.Empty(different);
        // Not only a few of them, and not only orders.
        Assert.InRange(lines.Length, 99, 999);
        Assert.InRange(lines.Count(line => !line.Contains("\"says\": \"order\"", StringComparison.Ordinal)), 50, lines.Length - 10);
    }

    static string Says(byte[] body)
    {
        try
        {
            Order.Read(body);
            return "order";
        }
        catch (UnreadableException problem)
        {
            return problem.Message;
        }
    }
}
