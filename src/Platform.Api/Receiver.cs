using Platform.Core;
using Platform.Data;

namespace Platform.Api;

/// <summary>Takes one event: check it, store it, and only then say so.</summary>
sealed partial class Receiver(Feeds feeds, Inbox inbox, Refusals refusals, TimeProvider clock, ILogger<Receiver> log)
{
    public async Task<IResult> ReceiveAsync(string feed, HttpRequest request)
    {
        // GitHub signs in its own way, and only a feed whose name says so is read that way. The name is all that decides it, not
        // the headers that came: so a shop's feed never takes GitHub's way, which has no time to check.
        if (feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal))
            return await ReceiveFromGitHubAsync(feed, request);

        var envelope = Envelope.Read(request.Headers["webhook-id"], request.Headers["webhook-timestamp"], request.Headers["webhook-signature"]);
        if (envelope is null)
            return Refuse(StatusCodes.Status400BadRequest, "malformed");
        if (request.ContentLength > Limits.BodyBytes)
            return Refuse(StatusCodes.Status413PayloadTooLarge, "too large");
        if (!envelope.IsCurrent(clock.GetUtcNow()))
            return Refuse(StatusCodes.Status401Unauthorized, "refused", "wrong time");

        var (body, problem) = await ReadAsync(request);
        if (body is null)
            return Refuse(problem, problem == StatusCodes.Status413PayloadTooLarge ? "too large" : "malformed");

        // Once more, because a body can take its time.
        if (!envelope.IsCurrent(clock.GetUtcNow()))
            return Refuse(StatusCodes.Status401Unauthorized, "refused", "wrong time");

        // The same work for a feed that does not exist, so that nobody learns which ones do.
        var known = feeds.FindStandard(feed);
        if (!Signature.IsRight(known.Secrets, envelope, body))
            return Refuse(StatusCodes.Status401Unauthorized, "refused", "wrong signature");
        return await StoreAsync(known, envelope.Id, body, request);

        IResult Refuse(int status, string result, string? reason = null)
        {
            refusals.Add(feed, reason ?? result);
            return Answer(request, status, result);
        }
    }

    /// <summary>
    /// A delivery of GitHub. There is no time in it to check, and GitHub signs only the body, not its id. So it is kept under the
    /// fingerprint of its body: a body that comes again is already here, whatever id somebody gives it, and the inbox cannot be
    /// filled with copies of one recorded delivery. Two real deliveries never have the same body: each says another state or time.
    /// </summary>
    async Task<IResult> ReceiveFromGitHubAsync(string feed, HttpRequest request)
    {
        var delivery = Delivery.Read(request.Headers["x-github-delivery"], request.Headers["x-hub-signature-256"]);
        if (delivery is null)
            return Refuse(StatusCodes.Status400BadRequest, "malformed");
        if (request.ContentLength > Limits.BodyBytes)
            return Refuse(StatusCodes.Status413PayloadTooLarge, "too large");

        var (body, problem) = await ReadAsync(request);
        if (body is null)
            return Refuse(problem, problem == StatusCodes.Status413PayloadTooLarge ? "too large" : "malformed");

        var known = feeds.FindGitHub(feed);
        if (!delivery.IsSignedBy(known.Secrets, body))
            return Refuse(StatusCodes.Status401Unauthorized, "refused", "wrong signature");
        return await StoreAsync(known, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)), body, request);

        IResult Refuse(int status, string result, string? reason = null)
        {
            refusals.Add(feed, reason ?? result);
            return Answer(request, status, result);
        }
    }

    static async Task<(byte[]? Body, int Problem)> ReadAsync(HttpRequest request)
    {
        try
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted);
            return (buffer.ToArray(), 0);
        }
        catch (BadHttpRequestException problem)
        {
            return (null, problem.StatusCode);
        }
    }

    async Task<IResult> StoreAsync(Feed known, string id, byte[] body, HttpRequest request)
    {
        // From here on it is a real event. It is stored even if whoever sent it has gone by now.
        Fault.At("api.after_verify");
        Stored stored;
        try
        {
            stored = await inbox.StoreAsync(known.Name, id, known.Shop, body);
        }
        catch (Exception problem) when (Trouble.Is(problem))
        {
            NotStored(log, known.Name, id, problem);
            request.HttpContext.Response.Headers.RetryAfter = "2";
            return Answer(StatusCodes.Status503ServiceUnavailable, "not stored");
        }

        Fault.At("api.after_store");
        // Another body under a used id is a mistake of the feed, or somebody else has its secret.
        Took(log, stored == Stored.Conflict ? LogLevel.Warning : LogLevel.Information, known.Name, id, stored);
        return stored switch
        {
            Stored.New => Answer(StatusCodes.Status202Accepted, "stored"),
            Stored.Already => Answer(StatusCodes.Status200OK, "already here"),
            _ => Answer(StatusCodes.Status409Conflict, "another body is here under this id"),
        };
    }

    static IResult Answer(int status, string result) => Results.Json(new { result }, statusCode: status);

    static IResult Answer(HttpRequest request, int status, string result)
    {
        // A body that is too large is left unread, and the server closes the connection after the answer rather than read it to
        // its end. So the answer says so: otherwise a client sends its next request on that connection and gets no answer at all.
        if (status == StatusCodes.Status413PayloadTooLarge)
            request.HttpContext.Response.Headers.Connection = "close";
        return Answer(status, result);
    }

    [LoggerMessage("{Feed} {Event}: {Stored}")]
    static partial void Took(ILogger log, LogLevel level, string feed, string @event, Stored stored);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: not stored")]
    static partial void NotStored(ILogger log, string feed, string @event, Exception problem);
}
