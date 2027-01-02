using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Platform.Core;

namespace Platform.Data;

/// <summary>Who hears what was decided about the orders of a feed, and the secrets that the telling is signed with.</summary>
public sealed record Receiver(string Feed, Uri Url, IReadOnlyList<byte[]> Secrets);

/// <summary>
/// The receivers come from one file that the setting PLATFORM_RECEIVERS names, and from nowhere else: no event can name an
/// address. Without the setting there are none, and then nothing of the telling is there.
/// </summary>
public sealed class Receivers
{
#if FAULTS
    // The tests that kill things have their receiver on this machine, which has no certificate.
    const bool ThisMachine = true;
#else
    const bool ThisMachine = false;
#endif

    static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    sealed record Entry(string Feed, string Url, IReadOnlyList<string> Secrets);

    sealed record Content(IReadOnlyList<Entry> Receivers);

    readonly FrozenDictionary<string, Receiver> _all;

    Receivers(IReadOnlyList<Receiver> all, bool thisMachine)
    {
        _all = all.ToFrozenDictionary(one => one.Feed, StringComparer.Ordinal);
        AllowsThisMachine = thisMachine;
    }

    /// <summary>Whether a plain http address on this machine is taken. Only for the tests.</summary>
    internal bool AllowsThisMachine { get; }

    public IReadOnlyCollection<string> Feeds => _all.Keys;

    public Receiver Of(string feed) => _all[feed];

    public bool Has(string feed) => _all.ContainsKey(feed);

    /// <summary>The receivers that the setting names, or null when it names none.</summary>
    public static Receivers? FromSetting(Func<string, string?> setting) =>
        setting("PLATFORM_RECEIVERS") is { Length: > 0 } path ? Read(path, ThisMachine) : null;

    /// <summary>What is wrong is said without any of the file: an address can hold a key of the receiver's.</summary>
    internal static Receivers Read(string path, bool thisMachine)
    {
        Content content;
        try
        {
            content = JsonSerializer.Deserialize<Content>(File.ReadAllBytes(path), Strict) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ArgumentException("The file with the receivers cannot be read.");
        }

        if (content.Receivers.Count == 0)
            throw new ArgumentException("There is no receiver in the file with the receivers.");
        var all = new List<Receiver>();
        foreach (var entry in content.Receivers)
        {
            if (entry.Feed.Length is 0 or > 40 || !entry.Feed.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-'))
                throw new ArgumentException("The name of a receiver's feed is not 1 to 40 of a-z, 0-9 and the hyphen.");
            if (entry.Feed.StartsWith(Core.Feeds.GitHubPrefix, StringComparison.Ordinal))
                throw new ArgumentException($"The feed {entry.Feed} is GitHub's: nothing is decided about its events, so it has no receiver.");
            if (all.Any(one => one.Feed == entry.Feed))
                throw new ArgumentException($"The feed {entry.Feed} has two receivers.");
            if (entry.Secrets.Count is 0 or > Core.Feeds.SecretsOfEach)
                throw new ArgumentException($"The receiver of {entry.Feed} needs 1 to {Core.Feeds.SecretsOfEach} secrets.");
            all.Add(new Receiver(entry.Feed, Address(entry, thisMachine), [.. entry.Secrets.Select(Core.Feeds.ReadSecret)]));
        }

        return new Receivers(all, thisMachine);
    }

    static Uri Address(Entry entry, bool thisMachine)
    {
        ArgumentException Wrong(string what) => new($"The address of the receiver of {entry.Feed} {what}.");
        if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var url) || url.Host.Length == 0)
            throw Wrong("is not an address");
        if (url.UserInfo.Length > 0 || url.Fragment.Length > 0)
            throw Wrong("has a user or a fragment");
        var host = url.Host.Trim('[', ']');
        var literal = IPAddress.TryParse(host, out var address);
        var here = host == "localhost" || (literal && IPAddress.IsLoopback(address!));
        if (url.Scheme == Uri.UriSchemeHttp && thisMachine && here)
            return url;
        if (url.Scheme != Uri.UriSchemeHttps)
            throw Wrong("does not begin with https://");
        if (here || (literal && !IsPublic(address!)))
            throw Wrong("is not a public one");
        return url;
    }

    /// <summary>
    /// Whether an address is one that anybody on the internet has. Not this machine, not a network of one's own, not where a
    /// cloud says who the program is, and of IPv6 only what is given out to the world.
    /// </summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                // Azure's own address inside a machine, which is not in any of the ranges above.
                || (b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16));
        }

        // 2000::/3 without the ranges that can stand for another address or for no address at all.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xE0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] & 0xFE) == 0x00)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00);
    }
}
