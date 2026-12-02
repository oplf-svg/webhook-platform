using Npgsql;
using Platform.Core;
using Platform.Data;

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
        });

        var source = Database.Open(name => builder.Configuration[name], "api");
        builder.Services.AddSingleton(source);
        builder.Services.AddSingleton(FeedFile.Read(Setting("PLATFORM_FEEDS")));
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

        var app = builder.Build();
        // Made now, so that a setting, a feed or a statement that is missing stops the start and not the first event.
        var inbox = app.Services.GetRequiredService<Inbox>();
        inbox.ReadyToStore();
        var receiver = app.Services.GetRequiredService<Receiver>();
        app.MapPost("/hooks/{feed}", receiver.ReceiveAsync);
        if (live is not null)
            app.MapGet("/live.json", live.AnswerAsync);
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", async () =>
        {
            try
            {
                await inbox.AskAsync();
                return Results.Ok();
            }
            catch (Exception problem) when (problem is NpgsqlException or TimeoutException)
            {
                NotReady(app.Logger, problem);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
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

    [LoggerMessage(LogLevel.Error, "not ready")]
    static partial void NotReady(ILogger log, Exception problem);
}
