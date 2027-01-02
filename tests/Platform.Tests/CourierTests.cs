using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Platform.Data;
using Xunit;

namespace Platform.Tests;

/// <summary>One try to tell one receiver, against a receiver inside the test. Rows 3, 4, 8 and 9 of docs/contract-telling.md.</summary>
public sealed class CourierTests : IAsyncLifetime
{
    /// <summary>A send that has lost its own time limit has to fail its test, not stand still.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    readonly StandIn _there = new();
    readonly Guid _id = Guid.NewGuid();
    readonly byte[] _body = """{"type":"order.decided"}"""u8.ToArray();
    readonly Courier _courier = new(TimeSpan.FromSeconds(2), thisMachine: true);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _courier.Dispose();
        await _there.DisposeAsync();
    }

    static (Receiver Receiver, byte[] Secret) To(string url)
    {
        var (receivers, secrets) = StandIn.Named(("north-web", url));
        return (receivers.Of("north-web"), secrets["north-web"]);
    }

    [Fact]
    public async Task What_is_told_arrives_signed_with_the_receivers_secret_and_the_time_of_the_try()
    {
        var (receiver, secret) = To(_there.Url);
        Assert.Null(await _courier.SendAsync(receiver, _id, _body).WaitAsync(Patience));
        var heard = Assert.Single(_there.Heard);
        Assert.Equal("/told", heard.Path);
        Assert.Equal(_id.ToString("D"), heard.Headers["webhook-id"]);
        Assert.Equal("application/json", heard.Headers["Content-Type"]);
        Assert.Equal(_body, heard.Body);
        Assert.True(StandIn.IsSigned(heard, secret));
        Assert.InRange(long.Parse(heard.Headers["webhook-timestamp"], CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), -5, 5);
        Assert.False(heard.Headers.ContainsKey("traceparent"));
    }

    [Fact]
    public async Task Each_try_has_its_own_time_and_signature_and_the_same_id_and_body()
    {
        var clock = new SteppingClock();
        using var courier = new Courier(TimeSpan.FromSeconds(2), thisMachine: true, clock: clock);
        var (receiver, secret) = To(_there.Url);
        Assert.Null(await courier.SendAsync(receiver, _id, _body).WaitAsync(Patience));
        Assert.Null(await courier.SendAsync(receiver, _id, _body).WaitAsync(Patience));
        var heard = _there.Heard.ToArray();
        Assert.Equal(heard[0].Headers["webhook-id"], heard[1].Headers["webhook-id"]);
        Assert.Equal(heard[0].Body, heard[1].Body);
        Assert.NotEqual(heard[0].Headers["webhook-timestamp"], heard[1].Headers["webhook-timestamp"]);
        Assert.All(heard, one => Assert.True(StandIn.IsSigned(one, secret)));
    }

    sealed class SteppingClock : TimeProvider
    {
        long _seconds = 1_790_000_000;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(_seconds += 60);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    [InlineData(204)]
    public async Task A_status_of_success_is_a_yes(int status)
    {
        _there.Answer = StandIn.Says(status);
        Assert.Null(await _courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(401)]
    [InlineData(410)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Any_other_status_is_a_no_and_no_redirect_is_followed(int status)
    {
        await using var elsewhere = new StandIn();
        _there.Answer = StandIn.Says(status, $"Location: {elsewhere.Url}\r\n");
        Assert.Equal($"answered {status}", await _courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience));
        Assert.Empty(elsewhere.Heard);
    }

    [Fact]
    public async Task A_receiver_that_says_nothing_is_left_after_the_time()
    {
        _there.Answer = null;
        var clock = Stopwatch.StartNew();
        Assert.Equal("no answer in time", await _courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience));
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.5, 6);
    }

    [Fact]
    public async Task An_answer_without_end_is_not_read()
    {
        _there.Endless = true;
        var clock = Stopwatch.StartNew();
        Assert.Null(await _courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience));
        Assert.True(clock.Elapsed.TotalSeconds < 1.5);
        // What was taken is what stood in the buffers on the way, and then the line was dropped.
        await Task.Delay(500);
        var taken = _there.Taken;
        await Task.Delay(500);
        Assert.Equal(taken, _there.Taken);
        Assert.True(taken < 64 * 1024 * 1024);
    }

    [Fact]
    public async Task Headers_without_end_are_not_taken()
    {
        _there.Answer = "HTTP/1.1 200 OK\r\n" + string.Concat(Enumerable.Repeat($"More: {new string('x', 1000)}\r\n", 20)) + "Content-Length: 0\r\n\r\n";
        Assert.StartsWith("no answer:", await _courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nobody_there_is_a_no_and_not_a_crash()
    {
        var url = _there.Url;
        await _there.DisposeAsync();
        Assert.StartsWith("no ", await _courier.SendAsync(To(url).Receiver, _id, _body).WaitAsync(Patience), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("93.184.216.34", "10.0.0.5")]
    public async Task A_name_that_says_a_private_address_is_not_connected_to(params string[] said)
    {
        // The name passes when the file is read. Only at the try is it looked up.
        var (receivers, _) = StandIn.Named(("north-web", $"https://shop.example:{_there.Port}/told"));
        using var courier = new Courier(TimeSpan.FromSeconds(2), thisMachine: true, (_, _) => Task.FromResult(said.Select(IPAddress.Parse).ToArray()));
        Assert.Equal("the address is not public", await courier.SendAsync(receivers.Of("north-web"), _id, _body).WaitAsync(Patience));
        Assert.Empty(_there.Heard);
    }

    /// <summary>The first address takes a connection and never answers, and the second is the receiver.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dead_first_address_does_not_take_the_whole_try(bool refuses)
    {
        var tried = new List<IPAddress>();
        using var courier = new Courier(TimeSpan.FromSeconds(3), thisMachine: true,
            resolve: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("127.0.0.2"), IPAddress.Loopback]),
            connect: async (address, port, cancel) =>
            {
                tried.Add(address);
                if (!address.Equals(IPAddress.Loopback))
                {
                    if (refuses)
                        throw new SocketException((int)SocketError.ConnectionRefused);
                    await Task.Delay(Timeout.Infinite, cancel);
                }

                return await Courier.SocketAsync(address, port, cancel);
            });
        var clock = Stopwatch.StartNew();
        Assert.Null(await courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience));
        Assert.Equal([IPAddress.Parse("127.0.0.2"), IPAddress.Loopback], tried);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 2.5);
        Assert.Single(_there.Heard);
    }

    [Fact]
    public async Task Of_many_addresses_four_are_tried()
    {
        var tried = 0;
        using var courier = new Courier(TimeSpan.FromSeconds(3), thisMachine: true,
            resolve: (_, _) => Task.FromResult(Enumerable.Range(1, 9).Select(number => IPAddress.Parse($"127.0.0.{number}")).ToArray()),
            connect: (_, _, _) =>
            {
                tried++;
                throw new SocketException((int)SocketError.ConnectionRefused);
            });
        Assert.StartsWith("no answer:", await courier.SendAsync(To(_there.Url).Receiver, _id, _body).WaitAsync(Patience), StringComparison.Ordinal);
        Assert.Equal(4, tried);
    }

    [Fact]
    public void Nothing_stands_between_and_nothing_is_kept_or_passed_on()
    {
        // A proxy would connect for us, and then the address would never be looked at. Asked of the client's own handler: the
        // proxy of the environment is read once for a whole process, so it cannot be tried here.
        Assert.False(_courier.Handler.UseProxy);
        Assert.False(_courier.Handler.AllowAutoRedirect);
        Assert.False(_courier.Handler.UseCookies);
        Assert.Equal(0, _courier.Handler.MaxResponseDrainSize);
        Assert.Null(_courier.Handler.ActivityHeadersPropagator);
        Assert.Null(_courier.Handler.Credentials);
        Assert.Null(_courier.Handler.SslOptions.RemoteCertificateValidationCallback);
    }
}
