using System.Text.Json;
using Platform.Data;

namespace Platform.Api;

/// <summary>
/// The newest runs, for the page "live". Anybody may ask, so the answer is the same for everybody, small, and made at most once
/// in five seconds whatever the number of questions: a flood of questions reaches the database twelve times a minute.
/// </summary>
sealed partial class LiveFeed(Live live, string repository, IReadOnlySet<string> origins, TimeProvider clock)
{
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    // A reading that failed is kept a little too, so that a flood does not become a flood of the database and of the log.
    static readonly TimeSpan Failed = TimeSpan.FromSeconds(3);

    static readonly JsonSerializerOptions Written = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    readonly Lock _lock = new();
    // The answer that is being read or was read last. Everybody who asks at the same moment waits for the same reading.
    Task<Snapshot>? _current;

    public async Task AnswerAsync(HttpContext context, ILogger<LiveFeed> log)
    {
        var response = context.Response;
        // Only the site may read it in a browser. Without its origin the answer is the same, without the permission.
        var origin = context.Request.Headers.Origin.ToString();
        if (origins.Contains(origin))
            response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.Vary = "Origin";
        response.Headers.XContentTypeOptions = "nosniff";

        var (text, problem, first) = await NewestAsync();
        if (text is null)
        {
            if (first)
                NotRead(log, problem);
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            response.Headers.RetryAfter = "10";
            response.Headers.CacheControl = "no-store";
            return;
        }

        response.Headers.CacheControl = "public, max-age=5";
        response.ContentType = "application/json";
        await response.Body.WriteAsync(text, context.RequestAborted);
    }

    /// <summary>The answer, or why there is none, and whether this question was the one that started the reading.</summary>
    async Task<(byte[]? Text, Exception? Problem, bool First)> NewestAsync()
    {
        Task<Snapshot> reading;
        var first = false;
        lock (_lock)
        {
            // A reading that failed is not kept: the next question tries again.
            if (_current is null || (_current.IsCompleted && (!_current.IsCompletedSuccessfully || clock.GetElapsedTime(_current.Result.At) >= (_current.Result.Text is null ? Failed : Fresh))))
            {
                _current = ReadAsync();
                first = true;
            }

            reading = _current;
        }

        var snapshot = await reading;
        return (snapshot.Text, snapshot.Problem, first);
    }

    // Not cancelled when one of those who wait goes away: the others still want it. The database ends what takes too long.
    async Task<Snapshot> ReadAsync()
    {
        try
        {
            var runs = await live.NewestAsync(repository, CancellationToken.None);
            var text = JsonSerializer.SerializeToUtf8Bytes(new { Repository = repository, ReadAt = clock.GetUtcNow().UtcDateTime, Runs = runs }, Written);
            return new Snapshot(text, clock.GetTimestamp(), null);
        }
        catch (Exception problem) when (problem is not OperationCanceledException)
        {
            // Any reason, also a table that is not there yet: the page is told to ask again, and the reason is said once.
            return new Snapshot(null, clock.GetTimestamp(), problem);
        }
    }

    /// <summary>What was read, or why nothing was: said once in the log for each reading, not for each question.</summary>
    sealed record Snapshot(byte[]? Text, long At, Exception? Problem);

    [LoggerMessage(LogLevel.Error, "the newest runs could not be read")]
    static partial void NotRead(ILogger log, Exception? problem);
}
