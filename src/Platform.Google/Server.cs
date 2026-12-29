using System.Buffers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Google;

/// <summary>
/// The receiver on Cloud Run: an HTTP server that hands each request to the receiver as it came, and its answer back as it is. The
/// secret is read from Secret Manager at the first request, and again at most once in ten seconds while that fails; until then
/// GitHub gets "not stored" and the page what it gets when nothing could be read. Firestore is asked only after GitHub's signature is
/// right (the receiver does that).
/// </summary>
public static class Server
{
    /// <summary>Cloud Run gives a stopping copy ten seconds before it kills it.</summary>
    public static readonly TimeSpan StopTime = TimeSpan.FromSeconds(8);

    /// <summary>The server, with the receiver that <paramref name="make"/> makes once it is needed.</summary>
    public static WebApplication Build(Settings settings, Func<Task<Receiver>> make, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        // Only the receiver's own lines, one JSON object each, which Cloud Run's log reads with their severity.
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.ListenAnyIP(settings.Port);
            server.AddServerHeader = false;
            // Read here up to one byte more than may come, so that the receiver itself can say "too large".
            server.Limits.MaxRequestBodySize = null;
            server.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            server.Limits.MaxRequestHeaderCount = 40;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            // A body has to come at 4 KB a second after its first 5 seconds, as for the API.
            server.Limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 4096, gracePeriod: TimeSpan.FromSeconds(5));
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = StopTime);
        var app = builder.Build();
        var ready = new Ready(make, clock ?? TimeProvider.System);
        app.Run(context => AnswerAsync(context, ready));
        // Cloud Run tells a copy before it takes it away, and then no request comes that would say the refusals that are left.
        app.Lifetime.ApplicationStopped.Register(() => ready.Made?.SayRefused(all: true));
        return app;
    }

    static async Task AnswerAsync(HttpContext context, Ready ready)
    {
        var request = await ReadAsync(context.Request, context.RequestAborted);
        Answer answer;
        if (await ready.GetAsync() is { } receiver)
            answer = await receiver.AnswerAsync(request, context.RequestAborted);
        else
            // The page gets the same as when the store does not answer; GitHub gets "not stored", as then.
            answer = request.Path == "/live.json" ? Receiver.NotRead() : Answer.Result(503, "not stored", ("retry-after", "10"));

        var response = context.Response;
        response.StatusCode = answer.Status;
        // "connection: close" among them makes Kestrel close the connection after the answer. So does a body that was longer than may
        // come, whatever the answer: the rest of it is not read.
        foreach (var (name, value) in answer.Headers)
            response.Headers[name] = value;
        if (request.Body.Length > Limits.BodyBytes)
            response.Headers.Connection = "close";

        response.ContentLength = answer.Body.Length;
        await response.Body.WriteAsync(answer.Body, context.RequestAborted);
    }

    /// <summary>The request as the receiver takes it: the path as it was sent, the header names in small letters, a header that came twice as one value with commas, and at most one byte more of the body than may come.</summary>
    internal static async Task<Request> ReadAsync(HttpRequest request, CancellationToken cancel)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in request.Headers)
            headers[name.ToLowerInvariant()] = string.Join(',', values.ToArray());

        var body = new ArrayBufferWriter<byte>();
        var most = Limits.BodyBytes + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while (body.WrittenCount < most && (read = await request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, most - body.WrittenCount)), cancel)) > 0)
                body.Write(buffer.AsSpan(0, read));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // The path as it came, without what follows a "?": the receiver knows only whole paths.
        var path = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget is { } raw ? raw.Split('?', 2)[0] : request.Path.Value ?? "";
        return new Request(request.Method, path, headers, body.WrittenSpan.ToArray());
    }

    /// <summary>The receiver once it could be made, and null while it could not: tried again at most once in ten seconds.</summary>
    sealed class Ready(Func<Task<Receiver>> make, TimeProvider clock)
    {
        static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
        readonly Lock _lock = new();
        Task<Receiver>? _receiver;
        long _failedAt;

        /// <summary>The receiver, if it has been made.</summary>
        public Receiver? Made => _receiver is { IsCompletedSuccessfully: true } made ? made.Result : null;

        public async Task<Receiver?> GetAsync()
        {
            Task<Receiver> made;
            var first = false;
            lock (_lock)
            {
                if (_receiver is { IsFaulted: true } or { IsCanceled: true } && clock.GetElapsedTime(_failedAt) >= Pause)
                    _receiver = null;
                if (_receiver is null)
                {
                    _receiver = MakeAsync();
                    first = true;
                }

                made = _receiver;
            }

            try
            {
                return await made;
            }
            catch (Exception problem)
            {
                // Without its secret it can take nothing. Said once for each try, with what kind of trouble it was and nothing of the
                // values.
                if (first)
                    await Console.Out.WriteLineAsync($$"""{"severity":"ERROR","message":"not ready ({{problem.GetType().Name}})"}""");
                return null;
            }
        }

        async Task<Receiver> MakeAsync()
        {
            try
            {
                return await make();
            }
            catch
            {
                lock (_lock)
                    _failedAt = clock.GetTimestamp();
                throw;
            }
        }
    }
}
