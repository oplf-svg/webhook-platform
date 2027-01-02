using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Data;

var builder = Host.CreateEmptyApplicationBuilder(null);
builder.Configuration.AddEnvironmentVariables();
builder.Logging.AddJsonConsole().AddFilter("Microsoft", LogLevel.Warning);
// Asked first, so that even wrong words are not taken without it.
if (builder.Configuration["PLATFORM_DATABASE"] is not { Length: > 0 })
    throw new InvalidOperationException("PLATFORM_DATABASE is not set.");
string? Setting(string name) => builder.Configuration[name];

switch (args)
{
    case ["migrate"]:
        await using (var source = Database.Open(Setting, "migrate"))
            await Migrator.ApplyAsync(source, CancellationToken.None);
        return 0;

    case ["roles"]:
        await Roles.RunAsync(Setting, CancellationToken.None);
        await Console.Out.WriteLineAsync("The roles are made.");
        return 0;

    case ["once"]:
        // As the look, which may read only what the count needs. Red when `once` does not hold, and when there was nothing to count.
        await using (var source = Database.Open(Setting, "once"))
        {
            var count = await Once.CountAsync(source, CancellationToken.None);
            await Console.Out.WriteLineAsync($"once: {count}");
            if (count.Holds)
                return 0;
            await Console.Error.WriteLineAsync(count is { Runs: 0, Mismatches: 0 } ? $"once was not checked, there is no run: {count}." : $"once does not hold: {count}.");
            return 1;
        }

    case ["lost"]:
        // As the look too. Red when a finished run of GitHub's is not in the database, and when nobody could tell.
        return await Lost.RunAsync(Setting, Console.Out, Console.Error, CancellationToken.None);

    case []:
        var pool = Database.Open(Setting, "worker");
        var settings = WorkerSettings.Read(builder.Configuration);
        var receivers = Receivers.FromSetting(Setting);
        builder.Services.AddSingleton(pool);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<Inbox>();
        builder.Services.AddSingleton(new Ledger(receivers));
        // Without receivers there is no teller, and the worker is as it was before there was one.
        if (receivers is not null)
            builder.Services.AddSingleton(services => Teller.For(receivers, pool, settings, services.GetRequiredService<ILogger<Teller>>())!);
        // Also without receivers: what is left from when there were some must not wait in silence.
        builder.Services.AddSingleton(services => new TellingWatch(pool, receivers, settings, services.GetRequiredService<ILogger<TellingWatch>>()));
        builder.Services.AddHostedService<EventWorker>();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));
        var host = builder.Build();
        host.Services.GetRequiredService<Inbox>().ReadyToWork();
        var worker = host.Services.GetServices<IHostedService>().OfType<EventWorker>().Single();
        await host.RunAsync();
        // A worker that broke, or that could not finish what it had, must not look as if all was well.
        return worker.ExecuteTask is { IsCompletedSuccessfully: true } ? 0 : 1;

    default:
        await Console.Error.WriteLineAsync("There are five ways to start this: with \"migrate\", with \"roles\", with \"once\", with \"lost\", or with nothing.");
        return 2;
}
