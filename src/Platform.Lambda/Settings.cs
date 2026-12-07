using System.Text.RegularExpressions;
using Platform.Core;
using Platform.Receiving;

namespace Platform.Lambda;

/// <summary>
/// The receiver's settings, from the function's environment. Nothing in them may name another cloud: the page that may read
/// /live.json is the CloudFront site, and the store and the secret are in this account and region (the owner's rule).
/// </summary>
public sealed partial record Settings(string Table, string Feed, string SecretParameter, string Repository, IReadOnlySet<string> Origins, string Region)
{
    /// <summary>What the receiver needs of them. One reading of the store is given to everybody for five seconds.</summary>
    public Place Place => new(Feed, Repository, Origins, TimeSpan.FromSeconds(5));

    /// <summary>The name of the copy on AWS under the front door's domain, exactly as a browser sends it.</summary>
    public const string OwnName = "https://aws.oplf.dev";

    public static Settings Read(Func<string, string?> setting)
    {
        var feed = Required(setting, "PLATFORM_GITHUB_FEED");
        if (!feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal) || !FeedForm().IsMatch(feed))
            throw new InvalidOperationException($"PLATFORM_GITHUB_FEED has to be a name that begins with \"{Feeds.GitHubPrefix}\": small letters, digits and '-'.");
        var origins = Required(setting, "PLATFORM_LIVE_ORIGINS").Split(',', StringSplitOptions.TrimEntries);
        foreach (var origin in origins)
        {
            // Only whole origins of a CloudFront site, exactly as a browser sends them, the front door, and this copy's own name
            // under it. The other clouds' copies read their own receivers.
            if (origin is FrontDoor.Origin or OwnName)
                continue;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.GetLeftPart(UriPartial.Authority) != origin
                || !uri.Host.EndsWith(".cloudfront.net", StringComparison.Ordinal) || !uri.IsDefaultPort)
                throw new InvalidOperationException($"PLATFORM_LIVE_ORIGINS has to be origins of the form https://name.cloudfront.net, {FrontDoor.Origin} or {OwnName}, separated by commas.");
        }

        return new Settings(
            Checked(setting, "PLATFORM_LIVE_TABLE", TableForm(), "a DynamoDB table's name"),
            feed,
            Checked(setting, "PLATFORM_GITHUB_SECRET_PARAMETER", ParameterForm(), "an SSM parameter's name that begins with /"),
            Checked(setting, "PLATFORM_LIVE_REPOSITORY", RepositoryForm(), "owner/name, as GitHub writes it"),
            origins.ToHashSet(StringComparer.Ordinal),
            Checked(setting, "AWS_REGION", RegionForm(), "an AWS region such as eu-west-2"));
    }

    static string Checked(Func<string, string?> setting, string name, Regex form, string what) =>
        form.IsMatch(Required(setting, name)) ? setting(name)! : throw new InvalidOperationException($"{name} has to be {what}.");

    static string Required(Func<string, string?> setting, string name) =>
        setting(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    [GeneratedRegex(@"^[a-z0-9-]{8,100}\z")]
    private static partial Regex FeedForm();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{3,255}\z")]
    private static partial Regex TableForm();

    [GeneratedRegex(@"^/[A-Za-z0-9_./-]{1,1000}\z")]
    private static partial Regex ParameterForm();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepositoryForm();

    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-[0-9]\z")]
    private static partial Regex RegionForm();
}
