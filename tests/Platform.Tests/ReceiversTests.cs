using System.Net;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>Who is told comes from one file and from nowhere else. Rows 7 and 8 of docs/contract-telling.md.</summary>
public sealed class ReceiversTests : IDisposable
{
    const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

    readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    Receivers Read(string content, bool thisMachine = false)
    {
        File.WriteAllText(_path, content);
        return Receivers.Read(_path, thisMachine);
    }

    static string One(string url, string feed = "north-web", string secrets = $"\"{Secret}\"") => $$"""{"receivers":[{"feed":"{{feed}}","url":"{{url}}","secrets":[{{secrets}}]}]}""";

    [Fact]
    public void A_feed_has_the_receiver_that_the_file_names()
    {
        var receivers = Read(One("https://shop.example/told?key=1"));
        Assert.Equal(["north-web"], receivers.Feeds);
        Assert.Equal("https://shop.example/told?key=1", receivers.Of("north-web").Url.AbsoluteUri);
        Assert.True(receivers.Has("north-web"));
        Assert.False(receivers.Has("north-app"));
        Assert.False(receivers.AllowsThisMachine);
    }

    [Fact]
    public void Without_the_setting_there_are_none() => Assert.Null(Receivers.FromSetting(_ => null));

    [Fact]
    public void An_empty_setting_is_no_setting() => Assert.Null(Receivers.FromSetting(_ => ""));

#if !FAULTS
    // A test build takes an address on this machine, for the tests that kill things.
    [Fact]
    public void A_build_that_is_meant_to_be_used_takes_no_address_on_this_machine()
    {
        File.WriteAllText(_path, One("http://127.0.0.1:1/told"));
        Assert.Throws<ArgumentException>(() => Receivers.FromSetting(_ => _path));
    }
#endif

    [Theory]
    [InlineData("http://shop.example/told")]
    [InlineData("http://127.0.0.1/told")]
    [InlineData("https://127.0.0.1/told")]
    [InlineData("https://localhost/told")]
    [InlineData("https://[::1]/told")]
    [InlineData("https://10.0.0.5/told")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://2130706433/told")]
    [InlineData("https://user:word@shop.example/told")]
    [InlineData("https://shop.example/told#part")]
    [InlineData("ftp://shop.example/told")]
    [InlineData("/told")]
    public void An_address_that_may_not_be_told_stops_the_start(string url) => Assert.Throws<ArgumentException>(() => Read(One(url)));

    [Fact]
    public void For_the_tests_only_this_machine_may_be_told_in_the_clear()
    {
        Assert.Equal(["north-web"], Read(One("http://127.0.0.1:1/told"), thisMachine: true).Feeds);
        Assert.Throws<ArgumentException>(() => Read(One("http://10.0.0.5/told"), thisMachine: true));
        Assert.Throws<ArgumentException>(() => Read(One("http://shop.example/told"), thisMachine: true));
    }

    [Theory]
    [InlineData("""{"receivers":[]}""")]
    [InlineData("""{"receivers":[{"feed":"north-web","url":"https://a.example","secrets":[]}]}""")]
    [InlineData("""{"receivers":[{"feed":"north-web","url":"https://a.example","secrets":["word"]}]}""")]
    [InlineData("""{"receivers":[{"feed":"North","url":"https://a.example","secrets":["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"]}]}""")]
    [InlineData("""{"receivers":[{"feed":"github-cloud-labs","url":"https://a.example","secrets":["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"]}]}""")]
    [InlineData("""{"receivers":[{"feed":"north-web","url":"https://a.example","secrets":["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"]},{"feed":"north-web","url":"https://b.example","secrets":["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"]}]}""")]
    [InlineData("""{"receivers":[{"feed":"north-web","url":"https://a.example","secrets":["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"],"more":1}]}""")]
    [InlineData("not json")]
    public void A_file_that_is_wrong_stops_the_start(string content) => Assert.Throws<ArgumentException>(() => Read(content));

    [Fact]
    public void What_is_wrong_is_said_without_the_address()
    {
        var problem = Assert.Throws<ArgumentException>(() => Read(One("http://shop.example/told?key=hidden-word")));
        Assert.DoesNotContain("hidden-word", problem.Message, StringComparison.Ordinal);
        Assert.Contains("north-web", problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("93.184.216.34", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("2606:2800:220:1::1", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.255.255.255", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.9.9.9", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.0.0.8", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.88.99.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:a00:1::1", false)]
    [InlineData("3fff::1", false)]
    public void Only_an_address_that_anybody_has_is_public(string address, bool is_) => Assert.Equal(is_, Receivers.IsPublic(IPAddress.Parse(address)));
}
