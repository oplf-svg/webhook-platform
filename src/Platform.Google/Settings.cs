using System.Globalization;
using System.Text.RegularExpressions;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Google;

/// <summary>
/// The receiver's settings, from Cloud Run's environment. Nothing in them may name another cloud: the page that may read /live.json
/// is the Firebase site, and the store and the secret are in this project (the owner's rule).
/// </summary>
public sealed partial record Settings(string Project, string Feed, string SecretName, string Repository, IReadOnlySet<string> Origins, int Port, string? Emulator)
{
    /// <summary>
    /// What the receiver needs of them. One reading of the store is given to everybody for ten seconds: Cloud Run takes as many
    /// requests as come, and without it a flood of questions would be a flood of Firestore's reads, each of them paid.
    /// </summary>
    public Place Place => new(Feed, Repository, Origins, TimeSpan.FromSeconds(10), "severity", LevelInCapitals: true);

    public static Settings Read(Func<string, string?> setting)
    {
        var feed = Required(setting, "PLATFORM_GITHUB_FEED");
        if (!feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal) || !FeedForm().IsMatch(feed))
            throw new InvalidOperationException($"PLATFORM_GITHUB_FEED has to be a name that begins with \"{Feeds.GitHubPrefix}\": small letters, digits and '-'.");
        var origins = Required(setting, "PLATFORM_LIVE_ORIGINS").Split(',', StringSplitOptions.TrimEntries);
        foreach (var origin in origins)
        {
            // Only whole origins of a Firebase site, exactly as a browser sends them. The other clouds' sites read their own receivers.
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.GetLeftPart(UriPartial.Authority) != origin || !uri.IsDefaultPort
                || !(uri.Host.EndsWith(".web.app", StringComparison.Ordinal) || uri.Host.EndsWith(".firebaseapp.com", StringComparison.Ordinal)))
                throw new InvalidOperationException("PLATFORM_LIVE_ORIGINS has to be origins of the form https://name.web.app or https://name.firebaseapp.com, separated by commas.");
        }

        // Cloud Run says on which port to listen. Without it, as in the image's tests, 8080.
        var port = setting("PORT") is { Length: > 0 } given ? given : "8080";
        if (!PortForm().IsMatch(port) || int.Parse(port, CultureInfo.InvariantCulture) is < 1 or > 65535)
            throw new InvalidOperationException("PORT has to be a port, 1 to 65535.");

        // Only for the tests: Firestore's emulator on this machine, which takes no token. Anywhere else it would be a store that
        // nobody checks, so any other address stops the start.
        var emulator = setting("FIRESTORE_EMULATOR_HOST") is { Length: > 0 } host ? host : null;
        if (emulator is not null && !EmulatorForm().IsMatch(emulator))
            throw new InvalidOperationException("FIRESTORE_EMULATOR_HOST has to be 127.0.0.1:port, only for the tests.");

        return new Settings(
            Checked(setting, "PLATFORM_GOOGLE_PROJECT", ProjectForm(), "a Google Cloud project's id"),
            feed,
            Checked(setting, "PLATFORM_GITHUB_SECRET_NAME", SecretForm(), "a secret's name in Secret Manager"),
            Checked(setting, "PLATFORM_LIVE_REPOSITORY", RepositoryForm(), "owner/name, as GitHub writes it"),
            origins.ToHashSet(StringComparer.Ordinal),
            int.Parse(port, CultureInfo.InvariantCulture),
            emulator);
    }

    static string Checked(Func<string, string?> setting, string name, Regex form, string what) =>
        form.IsMatch(Required(setting, name)) ? setting(name)! : throw new InvalidOperationException($"{name} has to be {what}.");

    static string Required(Func<string, string?> setting, string name) =>
        setting(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    [GeneratedRegex(@"^[a-z0-9-]{8,100}\z")]
    private static partial Regex FeedForm();

    [GeneratedRegex(@"^[a-z][a-z0-9-]{4,28}[a-z0-9]\z")]
    private static partial Regex ProjectForm();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,255}\z")]
    private static partial Regex SecretForm();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepositoryForm();

    [GeneratedRegex(@"^[0-9]{1,5}\z")]
    private static partial Regex PortForm();

    [GeneratedRegex(@"^127\.0\.0\.1:[0-9]{1,5}\z")]
    private static partial Regex EmulatorForm();
}
