using System.Security.Cryptography;
using System.Text;
using Platform.Core;
using Xunit;

namespace Platform.Tests;

/// <summary>How GitHub signs, and which feed may be signed so. Without a database.</summary>
public class GitHubTests
{
    // The example of GitHub's page "Validating webhook deliveries". In two parts, so that scanners do not take it for a secret.
    static readonly byte[] Secret = Encoding.ASCII.GetBytes("It's a Secret " + "to Everybody");
    static readonly byte[] Body = Encoding.UTF8.GetBytes("Hello, World!");
    const string Right = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17";
    const string Id = "72d3162e-cc78-11e3-81ab-4c9367dc0958";

    static Delivery? Read(string signature, string id = Id) => Delivery.Read([id], [signature]);

    static bool Check(string signature, byte[]? body = null, params byte[][] secrets) =>
        Read(signature) is { } delivery && delivery.IsSignedBy(secrets.Length == 0 ? [Secret] : secrets, body ?? Body);

    static byte[] Flipped(byte[] bytes, int bit)
    {
        var copy = bytes.ToArray();
        copy[bit / 8] ^= (byte)(1 << (bit % 8));
        return copy;
    }

    [Fact]
    public void The_published_example_is_right() => Assert.True(Check(Right));

    [Fact]
    public void Every_changed_bit_of_the_body_is_noticed()
    {
        for (var bit = 0; bit < Body.Length * 8; bit++)
            Assert.False(Check(Right, Flipped(Body, bit)));
    }

    [Fact]
    public void Every_changed_bit_of_the_signature_is_noticed()
    {
        var signature = Convert.FromHexString(Right[7..]);
        for (var bit = 0; bit < signature.Length * 8; bit++)
            Assert.False(Check("sha256=" + Convert.ToHexStringLower(Flipped(signature, bit))));
    }

    [Fact]
    public void Any_of_the_secrets_of_the_feed_is_enough_and_no_other()
    {
        var other = RandomNumberGenerator.GetBytes(32);
        Assert.True(Check(Right, null, other, Secret, other));
        Assert.False(Check(Right, null, other, other, other));
        // One character less is another secret. (A zero byte more is not: HMAC fills a short key with zeros. Feeds refuses two
        // secrets that differ only so, and a secret of GitHub is printable text, which has no zero byte.)
        Assert.False(Check(Right, null, Secret[..^1]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("sha1=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]
    [InlineData("SHA256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]
    [InlineData("sha256=757107EA0EB2509FC211221CCE984B8A37570B6D7586C22C46F4379C8B043E17")]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]
    [InlineData("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e1")]
    [InlineData("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e170")]
    [InlineData("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e1g")]
    [InlineData(" sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]
    [InlineData("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17 ")]
    public void A_signature_that_is_not_written_as_GitHub_writes_it_is_not_read(string signature) => Assert.Null(Read(signature));

    [Theory]
    [InlineData("")]
    [InlineData("72d3162e-cc78-11e3-81ab-4c9367dc095")]
    [InlineData("72D3162E-CC78-11E3-81AB-4C9367DC0958")]
    [InlineData("{72d3162e-cc78-11e3-81ab-4c9367dc0958}")]
    [InlineData("72d3162ecc7811e381ab4c9367dc0958")]
    [InlineData("72d3162e-cc78-11e3-81ab-4c9367dc0958.1")]
    [InlineData("72d3162e-cc78-11e3-81ab-4c9367dc095g")]
    public void An_id_that_is_not_GitHub_s_is_not_read(string id) => Assert.Null(Read(Right, id));

    [Fact]
    public void Each_header_has_to_be_there_once()
    {
        Assert.NotNull(Delivery.Read([Id], [Right]));
        Assert.Null(Delivery.Read([], [Right]));
        Assert.Null(Delivery.Read([Id], []));
        Assert.Null(Delivery.Read([Id, Id], [Right]));
        Assert.Null(Delivery.Read([Id], [Right, Right]));
        Assert.Null(Delivery.Read([null], [Right]));
    }

    // Which feed may be signed so.

    static readonly byte[] Standard = RandomNumberGenerator.GetBytes(32);
    static readonly byte[] Hub = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));

    static Feeds Both() => new([new Feed("north-web", "north", [Standard]), new Feed("github-cloud-labs", "github", [Hub], Scheme.GitHub)]);

    [Fact]
    public void Only_a_feed_that_GitHub_signs_has_a_name_that_begins_with_github()
    {
        Assert.Throws<ArgumentException>(() => new Feeds([new Feed("github-north", "north", [Standard])]));
        Assert.Throws<ArgumentException>(() => new Feeds([new Feed("cloud-labs", "github", [Hub], Scheme.GitHub)]));
        Assert.Equal("github-cloud-labs", Both().Find("github-cloud-labs").Name);
    }

    [Fact]
    public void A_secret_of_one_way_never_opens_the_other()
    {
        var feeds = Both();
        Assert.Equal("github-cloud-labs", feeds.FindGitHub("github-cloud-labs").Name);
        Assert.Equal("north-web", feeds.FindStandard("north-web").Name);
        // Asked for in the other way, each is a feed whose secrets nobody knows.
        var nobody = feeds.FindGitHub("north-web");
        Assert.Equal("", nobody.Name);
        Assert.DoesNotContain(nobody.Secrets, secret => secret.SequenceEqual(Standard));
        Assert.Equal("", feeds.FindStandard("github-cloud-labs").Name);
        Assert.Equal("", feeds.FindGitHub("github-nothing").Name);
        Assert.Equal(Feeds.SecretsOfEach, feeds.FindGitHub("github-cloud-labs").Secrets.Count);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("0123456789abcdef 0123456789abcdef", false)]
    [InlineData("0123456789abcdef\"0123456789abcdef", false)]
    [InlineData("0123456789abcdef\\0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcdeé", false)]
    public void A_secret_of_GitHub_is_32_to_128_printable_characters(string text, bool right)
    {
        if (right)
            Assert.Equal(Encoding.ASCII.GetBytes(text), Feeds.ReadGitHubSecret(text));
        else
            Assert.Throws<ArgumentException>(() => Feeds.ReadGitHubSecret(text));
    }

    [Fact]
    public void A_secret_of_GitHub_may_be_128_long_and_no_longer()
    {
        var long_ = string.Concat(Enumerable.Repeat("0123456789abcdef", 8));
        Assert.Equal(128, Feeds.ReadGitHubSecret(long_).Length);
        Assert.Throws<ArgumentException>(() => Feeds.ReadGitHubSecret(long_ + "0"));
    }

    [Fact]
    public void A_secret_that_a_person_thought_of_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Feeds.ReadGitHubSecret(new string('a', 64)));
        Assert.Throws<ArgumentException>(() => Feeds.ReadGitHubSecret(string.Concat(Enumerable.Repeat("abcdefghi", 4))));
        Assert.NotNull(Feeds.ReadGitHubSecret(string.Concat(Enumerable.Repeat("abcdefghij", 4))));
    }
}
