using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using Platform.Core;
using Platform.Data;
using static Platform.Api.Log;

namespace Platform.Api;

public static partial class Api
{
    public static WebApplication Build(string[] args, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Logging.ClearProviders().AddJsonConsole().AddFilter("Microsoft", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = Limits.BodyBytes;
            server.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            server.Limits.MaxRequestHeaderCount = 40;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            // A body that trickles in holds its memory for long: at least 4 KB a second after the first 5 seconds, so the
            // largest one is in or cut off after about a minute.
            server.Limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 4096, gracePeriod: TimeSpan.FromSeconds(5));
        });

        var source = Database.Open(name => builder.Configuration[name], "api");
        builder.Services.AddSingleton(source);
        var feeds = FeedFile.Read(Setting("PLATFORM_FEEDS"));
        builder.Services.AddSingleton(feeds);
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.Services.AddSingleton<Inbox>();
        builder.Services.AddSingleton<Refusals>();
        builder.Services.AddSingleton<Receiver>();
        // The page "live" of the site reads the newest runs of one repository. Without that setting there is no such address.
        var live = builder.Configuration["PLATFORM_LIVE_REPOSITORY"] is { Length: > 0 } repository
            ? !System.Text.RegularExpressions.Regex.IsMatch(repository, @"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\z")
                ? throw new InvalidOperationException("PLATFORM_LIVE_REPOSITORY has to be owner/name, as GitHub writes it.")
                : new LiveFeed(new Live(source), repository, Origins(Setting("PLATFORM_LIVE_ORIGINS")), clock ?? TimeProvider.System)
            : null;

        // With PLATFORM_WORKER=inside the API also makes the effect of the events, so one small container is enough. The worker
        // has its own pool, under its own name, and the same settings as the worker on its own.
        var inside = builder.Configuration["PLATFORM_WORKER"] switch
        {
            null or "" => false,
            "inside" => true,
            _ => throw new InvalidOperationException("PLATFORM_WORKER has to be \"inside\" or not set."),
        };
        Inbox? work = null;
        if (inside)
        {
            var settings = WorkerSettings.Read(builder.Configuration);
            var receivers = Receivers.FromSetting(name => builder.Configuration[name]);
            // Here the feeds are known, so a receiver for a feed that does not exist is seen at once.
            if (receivers is not null && receivers.Feeds.Any(name => feeds.Find(name).Name.Length == 0))
                throw new InvalidOperationException("PLATFORM_RECEIVERS names a feed that is not in the file with the feeds.");
            // Its own pool. Each loop holds one connection at a time, so it needs no more than one for each and one to spare;
            // Maximum Pool Size of PLATFORM_DATABASE is then the API's alone. Each receiver has a loop too.
            var most = (int)Math.Min(settings.Loops + (receivers?.Feeds.Count ?? 0) + 1L, 100);
            var pool = Database.Open(name => name == "PLATFORM_DATABASE" && builder.Configuration[name] is { Length: > 0 } connection
                ? Smaller(new NpgsqlConnectionStringBuilder(connection), most)
                : builder.Configuration[name], "worker");
            work = new Inbox(pool);
            builder.Services.AddHostedService(services => new EventWorker(pool, work, new Ledger(receivers), settings, services.GetRequiredService<ILogger<EventWorker>>(),
                teller: Teller.For(receivers, pool, settings, services.GetRequiredService<ILogger<Teller>>()),
                watch: new TellingWatch(pool, receivers, settings, services.GetRequiredService<ILogger<TellingWatch>>())));
        }

        // Asked to stop, the server ends first and takes nothing new; then the worker finishes its events. Both together in
        // this time, which is shorter than the 30 seconds that platforms wait before they kill.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = StopTime);

        var app = builder.Build();
        // Made now, so that a setting, a feed or a statement that is missing stops the start and not the first event.
        var inbox = app.Services.GetRequiredService<Inbox>();
        inbox.ReadyToStore();
        work?.ReadyToWork();
        var receiver = app.Services.GetRequiredService<Receiver>();
        app.MapPost("/hooks/{feed}", receiver.ReceiveAsync);
        if (live is not null)
            app.MapGet("/live.json", live.AnswerAsync);
        app.MapGet("/health/live", () => Results.Ok());
        var ready = new Readiness(inbox.AskAsync, problem => NotReady(app.Logger, problem), app.Services.GetRequiredService<TimeProvider>());
        app.MapGet("/health/ready", async () => await ready.AskAsync() ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        return app;

        // Only whole origins of the site, each exactly as a browser sends it.
        static IReadOnlySet<string> Origins(string text)
        {
            var origins = text.Split(',', StringSplitOptions.TrimEntries);
            foreach (var origin in origins)
            {
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.GetLeftPart(UriPartial.Authority) != origin)
                    throw new InvalidOperationException("PLATFORM_LIVE_ORIGINS has to be origins of the form https://host, separated by commas.");
            }

            return origins.ToHashSet(StringComparer.Ordinal);
        }

        string Setting(string name) =>
            builder.Configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");
    }

    static string Smaller(NpgsqlConnectionStringBuilder connection, int most)
    {
        (connection.MinPoolSize, connection.MaxPoolSize) = (Math.Min(connection.MinPoolSize, most), most);
        return connection.ConnectionString;
    }

    /// <summary>How long the API may take to stop, with its worker if it has one.</summary>
    public static readonly TimeSpan StopTime = TimeSpan.FromSeconds(25);

    /// <summary>
    /// 0 when it was asked to stop and finished. 1 when its worker broke or could not finish in time: that must not look as if
    /// all was well, and the platform starts it again.
    /// </summary>
    public static int ExitCode(EventWorker? worker) => worker is not null && worker.ExecuteTask is not { IsCompletedSuccessfully: true } ? 1 : 0;

    /// <summary>
    /// Runs the app and gives its exit code. A worker that breaks while the server is still starting stops the start, and then
    /// the host does not end, it throws that its start was cancelled. That is the same worker that broke, so it ends with 1 too,
    /// not with a crash whose number differs from machine to machine.
    /// </summary>
    public static async Task<int> RunAsync(WebApplication app)
    {
        // Found before it runs, because running ends with the app disposed.
        var worker = Worker(app);
        try
        {
            await app.RunAsync();
        }
        catch (OperationCanceledException) when (worker?.ExecuteTask is { IsCompleted: true, IsCompletedSuccessfully: false })
        {
        }

        return ExitCode(worker);
    }

    /// <summary>The worker inside, if there is one. Asked for before the app runs: running ends with the app disposed.</summary>
    public static EventWorker? Worker(WebApplication app) => app.Services.GetServices<IHostedService>().OfType<EventWorker>().SingleOrDefault();
}
