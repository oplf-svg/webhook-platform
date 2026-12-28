using System.Net;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.Runtime;
using Platform.Healer;
using Platform.HealerAws;
using Xunit;

namespace Platform.Tests;

public sealed class HealerAwsTests : IDisposable
{
    const string Address = "https://abcdefghij0123456789.lambda-url.eu-west-2.on.aws";

    readonly FakeLambda _lambda = new();
    readonly FakeDynamo _dynamo = new();
    readonly FakeWeb _web = new();
    readonly HttpClient _http;

    public HealerAwsTests() => _http = new HttpClient(_web);

    public void Dispose()
    {
        _http.Dispose();
        _web.Dispose();
        _lambda.Dispose();
        _dynamo.Dispose();
    }

    static string? Setting(string name) => name switch
    {
        "ARENA_FUNCTION" => "arena-target",
        "ARENA_ALIAS" => "live",
        "ARENA_ADDRESS" => Address,
        "ARENA_RECORDS" => "arena-records",
        "ARENA_COPY" => "arena-copy",
        "ARENA_MOMENTS" => "arena-moments",
        "ARENA_COPIES" => "3",
        "ARENA_SECONDS" => "40",
        "AWS_REGION" => "eu-west-2",
        _ => null,
    };

    /// <summary>One function of AWS's, with its number of copies and its pointer.</summary>
    sealed class FakeLambda() : AmazonLambdaClient(new BasicAWSCredentials("x", "y"), new AmazonLambdaConfig { ServiceURL = "http://127.0.0.1:1" })
    {
        public int? Copies { get; set; } = 3;

        public string Version { get; set; } = "7";

        public List<string> Asked { get; } = [];

        public override Task<GetFunctionConcurrencyResponse> GetFunctionConcurrencyAsync(GetFunctionConcurrencyRequest request, CancellationToken cancellationToken = default)
        {
            Asked.Add(request.FunctionName);
            return Task.FromResult(new GetFunctionConcurrencyResponse { ReservedConcurrentExecutions = Copies });
        }

        public override Task<PutFunctionConcurrencyResponse> PutFunctionConcurrencyAsync(PutFunctionConcurrencyRequest request, CancellationToken cancellationToken = default)
        {
            Asked.Add(request.FunctionName);
            Copies = request.ReservedConcurrentExecutions;
            return Task.FromResult(new PutFunctionConcurrencyResponse());
        }

        public override Task<GetAliasResponse> GetAliasAsync(GetAliasRequest request, CancellationToken cancellationToken = default)
        {
            Asked.Add($"{request.FunctionName}:{request.Name}");
            return Task.FromResult(new GetAliasResponse { FunctionVersion = Version });
        }

        public override Task<UpdateAliasResponse> UpdateAliasAsync(UpdateAliasRequest request, CancellationToken cancellationToken = default)
        {
            Asked.Add($"{request.FunctionName}:{request.Name}");
            Version = request.FunctionVersion;
            return Task.FromResult(new UpdateAliasResponse());
        }
    }

    /// <summary>Tables that give two items at a time, as DynamoDB gives a megabyte.</summary>
    sealed class FakeDynamo() : AmazonDynamoDBClient(new BasicAWSCredentials("x", "y"), new AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:1" })
    {
        public Dictionary<string, List<Dictionary<string, AttributeValue>>> Tables { get; } = new() { ["arena-records"] = [], ["arena-copy"] = [], ["arena-moments"] = [] };

        public string? Broken { get; set; }

        public Exception? Once { get; set; }

        public bool AlwaysConsistent { get; private set; } = true;

        public override Task<ScanResponse> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
        {
            AlwaysConsistent &= request.ConsistentRead == true;
            lock (Tables)
            {
                var from = request.ExclusiveStartKey is { } key ? int.Parse(key["at"].N, System.Globalization.CultureInfo.InvariantCulture) : 0;
                var all = Tables[request.TableName];
                return Task.FromResult(new ScanResponse
                {
                    Items = [.. all.Skip(from).Take(2)],
                    LastEvaluatedKey = from + 2 < all.Count ? new() { ["at"] = new() { N = $"{from + 2}" } } : null,
                });
            }
        }

        public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken cancellationToken = default)
        {
            // A moment is written once and for good.
            Assert.Equal(request.TableName == "arena-moments" ? "attribute_not_exists(pk)" : null, request.ConditionExpression);
            if (request.TableName == "arena-moments" && Once is { } trouble)
            {
                Once = null;
                throw trouble;
            }

            if (request.TableName == Broken)
                throw new AmazonDynamoDBException("broken");
            lock (Tables)
            {
                if (request.TableName != "arena-moments")
                    Tables[request.TableName].RemoveAll(item => item["pk"].S == request.Item["pk"].S);
                Tables[request.TableName].Add(request.Item);
            }

            return Task.FromResult(new PutItemResponse());
        }
    }

    sealed class FakeWeb : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answers { get; set; } = () => Json("""{"runs":[]}""");

        public Uri? Asked { get; private set; }

        public static HttpResponseMessage Json(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked = request.RequestUri;
            return Task.FromResult(Answers());
        }
    }

    static Dictionary<string, AttributeValue> Item(string key, string conclusion = "success") => new()
    {
        ["pk"] = new() { S = key },
        ["run"] = new() { N = "46147271160" },
        ["conclusion"] = new() { S = conclusion },
        ["started_at"] = new() { NULL = true },
        ["from_fork"] = new() { BOOL = false },
    };

    LambdaTarget Target() => new(_lambda, _http, "arena-target", "live", new Uri(Address));

    [Theory]
    [InlineData(200, """{"runs":[]}""", Look.Right)]
    [InlineData(200, """{"runs":null}""", Look.Wrong)]
    [InlineData(200, "[]", Look.Wrong)]
    [InlineData(200, "hello", Look.Wrong)]
    [InlineData(204, "", Look.Wrong)]
    [InlineData(302, "", Look.Wrong)]
    [InlineData(429, "", Look.Refused)]
    [InlineData(502, "", Look.Wrong)]
    [InlineData(503, "", Look.Wrong)]
    public async Task An_answer_is_judged_as_anybody_outside_would(int status, string text, Look look)
    {
        _web.Answers = () => FakeWeb.Json(text, (HttpStatusCode)status);
        Assert.Equal(look, await Target().AskAsync(CancellationToken.None));
        Assert.Equal(new Uri($"{Address}/live.json"), _web.Asked);
    }

    [Fact]
    public async Task No_answer_at_all_is_a_wrong_one_but_an_end_from_outside_is_an_end()
    {
        _web.Answers = () => throw new HttpRequestException("no way there");
        Assert.Equal(Look.Wrong, await Target().AskAsync(CancellationToken.None));
        _web.Answers = () => throw new TaskCanceledException("too late");
        Assert.Equal(Look.Wrong, await Target().AskAsync(CancellationToken.None));
        using var end = new CancellationTokenSource();
        await end.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Target().AskAsync(end.Token));
    }

    [Fact]
    public async Task A_function_without_a_number_of_its_own_is_not_switched_off()
    {
        _lambda.Copies = null;
        Assert.Equal(int.MaxValue, await Target().CopiesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_record_comes_back_field_by_field_as_it_was_and_all_pages_are_read()
    {
        var records = new DynamoRecords(_dynamo, "arena-records");
        _dynamo.Tables["arena-records"].AddRange(Enumerable.Range(0, 5).Select(number => Item($"r#{number}")));
        var read = await records.ReadAsync(CancellationToken.None);
        Assert.Equal(5, read.Count);
        Assert.True(_dynamo.AlwaysConsistent);

        _dynamo.Tables["arena-records"].Clear();
        await records.WriteAsync("r#3", read["r#3"], CancellationToken.None);
        var item = Assert.Single(_dynamo.Tables["arena-records"]);
        Assert.Equal(("r#3", "46147271160", "success", true, false), (item["pk"].S, item["run"].N, item["conclusion"].S, item["started_at"].NULL, item["from_fork"].BOOL));
        Assert.Equal(5, item.Count);
    }

    [Fact]
    public void The_same_record_is_the_same_text_in_whatever_order_its_fields_come()
    {
        var turned = Item("a").Reverse().ToDictionary();
        Assert.Equal(DynamoRecords.Write(Item("a")), DynamoRecords.Write(turned));
        Assert.NotEqual(DynamoRecords.Write(Item("a")), DynamoRecords.Write(Item("a", "failure")));
        // A number is not the text of that number.
        Assert.NotEqual(DynamoRecords.Write(new() { ["pk"] = new() { S = "1" } }), DynamoRecords.Write(new() { ["pk"] = new() { N = "1" } }));
    }

    [Fact]
    public async Task What_it_could_not_write_back_whole_it_does_not_take()
    {
        var odd = DynamoRecords.Write(new() { ["pk"] = new() { S = "a" }, ["many"] = new() { SS = ["x"] } });
        await Assert.ThrowsAsync<NotSupportedException>(() => new DynamoRecords(_dynamo, "arena-records").WriteAsync("a", odd, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => new DynamoRecords(_dynamo, "arena-records").WriteAsync("b", DynamoRecords.Write(Item("a")), CancellationToken.None));
    }

    Task<(int Seen, int Written)> HealAsync() => Entry.HealAsync(Settings.Read(Setting), "20261228-221500-abc123", _lambda, _dynamo, _http, new HandClock(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

    string[] Words => [.. _dynamo.Tables["arena-moments"].Select(item => item["word"].S)];

    [Fact]
    public async Task A_round_on_AWS_is_healed_and_written_down()
    {
        _dynamo.Tables["arena-records"].Add(Item("r#1"));
        var asked = 0;
        _web.Answers = () =>
        {
            if (++asked == 6)
            {
                (_lambda.Copies, _lambda.Version) = (0, "8");
                _dynamo.Tables["arena-records"][0] = Item("r#1", "failure");
            }

            return _lambda.Copies == 0 ? FakeWeb.Json("", HttpStatusCode.TooManyRequests) : _lambda.Version == "8" ? FakeWeb.Json("", HttpStatusCode.ServiceUnavailable) : FakeWeb.Json("""{"runs":[]}""");
        };
        var count = await HealAsync();
        Assert.Equal((3, "7"), (_lambda.Copies, _lambda.Version));
        Assert.Equal("success", _dynamo.Tables["arena-records"][0]["conclusion"].S);
        Assert.Equal(["Damaged", "Restored", "Refused", "SwitchedOn", "PutBack", "Answering"], Words);
        Assert.Equal((6, 6), count);
        Assert.Equal(["1", "2", "3", "4", "5", "6"], _dynamo.Tables["arena-moments"].Select(item => item["number"].N));
        Assert.All(_dynamo.Tables["arena-moments"], item => Assert.Equal("20261228-221500-abc123", item["pk"].S));
        Assert.All(_lambda.Asked, name => Assert.StartsWith("arena-target", name));
    }

    [Fact]
    public async Task A_field_of_a_strange_kind_is_damage_and_keeps_no_other_record_waiting()
    {
        _dynamo.Tables["arena-records"].AddRange([Item("r#1"), Item("r#2")]);
        var asked = 0;
        _web.Answers = () =>
        {
            if (++asked == 6)
            {
                _dynamo.Tables["arena-records"][0]["conclusion"] = new() { L = [new() { S = "success" }] };
                _dynamo.Tables["arena-records"][1] = Item("r#2", "failure");
            }

            return FakeWeb.Json("""{"runs":[]}""");
        };
        await HealAsync();
        Assert.All(_dynamo.Tables["arena-records"], item => Assert.Equal("success", item["conclusion"].S));
        Assert.Equal(["Damaged", "Restored"], Words);
    }

    public static TheoryData<Exception> Troubles => [new AmazonDynamoDBException("broken"), new TimeoutException(), new AmazonUnmarshallingException("cut off", "", (Exception)null!), new HttpRequestException()];

    [Theory]
    [MemberData(nameof(Troubles), DisableDiscoveryEnumeration = true)]
    public async Task One_moment_that_is_lost_does_not_take_the_others_with_it(Exception trouble)
    {
        (_dynamo.Once, _lambda.Copies) = (trouble, 0);
        _web.Answers = () => _lambda.Copies == 0 ? FakeWeb.Json("", HttpStatusCode.TooManyRequests) : FakeWeb.Json("""{"runs":[]}""");
        Assert.Equal((3, 2), await HealAsync());
        Assert.Equal(["2", "3"], _dynamo.Tables["arena-moments"].Select(item => item["number"].N));
    }

    [Fact]
    public void A_look_and_its_repair_fit_in_what_the_healer_waits() => Assert.True(2 * Entry.OneCall < Healer.Healer.Longest);

    [Fact]
    public async Task A_log_that_cannot_be_written_does_not_keep_it_from_healing()
    {
        (_dynamo.Broken, _lambda.Copies) = ("arena-moments", 0);
        _web.Answers = () => _lambda.Copies == 0 ? FakeWeb.Json("", HttpStatusCode.TooManyRequests) : FakeWeb.Json("""{"runs":[]}""");
        Assert.Equal((3, 0), await HealAsync());
        Assert.Equal(3, _lambda.Copies);
        Assert.Empty(Words);
    }

    [Theory]
    [InlineData("""{"round":"20261228-221500-abc123","attack":"off"}""")]
    [InlineData("""{"round":"20261228-221500-off"}""")]
    [InlineData("""{"attack":"off"}""")]
    [InlineData("""{"round":7}""")]
    [InlineData("[]")]
    public async Task It_takes_the_name_of_the_round_and_no_hint(string message) =>
        await Assert.ThrowsAsync<ArgumentException>(() => Entry.RoundAsync(new MemoryStream(Encoding.UTF8.GetBytes(message))));

    [Fact]
    public async Task The_name_of_a_round_is_read() =>
        Assert.Equal("20261228-221500-abc123", await Entry.RoundAsync(new MemoryStream("""{"round":"20261228-221500-abc123"}"""u8.ToArray())));

    [Theory]
    [InlineData("ARENA_FUNCTION", "live-receiver")]
    [InlineData("ARENA_FUNCTION", null)]
    [InlineData("ARENA_RECORDS", "live")]
    [InlineData("ARENA_COPY", "arena-records")]
    [InlineData("ARENA_ADDRESS", "https://oplf.dev")]
    [InlineData("ARENA_ADDRESS", Address + "/x")]
    [InlineData("ARENA_ADDRESS", "https://abcdefghij0123456789.lambda-url.eu-west-2.on.aws.evil.example")]
    [InlineData("ARENA_COPIES", "0")]
    [InlineData("ARENA_COPIES", "11")]
    [InlineData("ARENA_SECONDS", "601")]
    [InlineData("AWS_REGION", "us-east-1")]
    public void Settings_that_point_elsewhere_stop_the_start(string name, string? value) =>
        Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => Settings.Read(asked => asked == name ? value : Setting(asked))).Message, StringComparison.Ordinal);

    [Fact]
    public void It_refers_to_the_healer_and_to_AWS_and_to_nothing_of_the_receiver()
    {
        string[] allowed = ["Platform.Healer", "AWSSDK.Core", "AWSSDK.DynamoDBv2", "AWSSDK.Lambda"];
        Assert.All(typeof(Entry).Assembly.GetReferencedAssemblies(), name => Assert.True(allowed.Contains(name.Name) || name.Name!.StartsWith("System.", StringComparison.Ordinal), name.Name));
    }
}
