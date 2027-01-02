using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Platform.Core;

namespace Platform.Data;

/// <summary>
/// Brings one telling to one receiver, signed as Standard Webhooks says. Only the status of the answer is read: no redirect is
/// followed, nothing of the answer's text is taken, and the whole try has one time.
/// </summary>
public sealed class Courier : IDisposable
{
    const int MostAddresses = 4;

    sealed class NotPublicException() : IOException("The address is not public.");

    readonly HttpClient _client;
    readonly TimeSpan _timeout;
    readonly TimeProvider _clock;
    readonly bool _thisMachine;
    readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    readonly Func<IPAddress, int, CancellationToken, ValueTask<Stream>> _connect;

    internal Courier(TimeSpan timeout, bool thisMachine, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null, TimeProvider? clock = null,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        (_timeout, _thisMachine, _clock) = (timeout, thisMachine, clock ?? TimeProvider.System);
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _connect = connect ?? SocketAsync;
        Handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // A proxy of the environment would connect for us, and then the address below is never looked at.
            UseProxy = false,
            UseCookies = false,
            // In kilobytes. The status is all that is wanted.
            MaxResponseHeadersLength = 8,
            // Nothing of an answer's text is read, also not to save the connection.
            MaxResponseDrainSize = 0,
            ActivityHeadersPropagator = null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = ConnectAsync,
            // The token that a connection gets is not the request's, so it has this time of its own.
            ConnectTimeout = timeout,
        };
        _client = new HttpClient(Handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>For the tests.</summary>
    internal SocketsHttpHandler Handler { get; }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// Null when the receiver took it (a status of 200 to 299). Otherwise why not, in words of ours: never the address, which can
    /// hold a key, and nothing that the receiver wrote.
    /// </summary>
    public async Task<string?> SendAsync(Receiver receiver, Guid id, byte[] body)
    {
        // The time and the signature are those of this try: a careful receiver refuses an old time.
        var name = id.ToString("D");
        var time = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signatures = string.Join(' ', receiver.Secrets.Select(secret => "v1," + Convert.ToBase64String(Signature.Of(secret, name, time, body))));

        using var request = new HttpRequestMessage(HttpMethod.Post, receiver.Url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("webhook-id", name);
        request.Headers.Add("webhook-timestamp", time);
        request.Headers.Add("webhook-signature", signatures);
        request.Headers.Add("User-Agent", "webhook-platform");

        using var limit = new CancellationTokenSource(_timeout);
        try
        {
            using var answer = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            return answer.IsSuccessStatusCode ? null : $"answered {(int)answer.StatusCode}";
        }
        catch (OperationCanceledException)
        {
            return "no answer in time";
        }
        catch (HttpRequestException problem)
        {
            return problem.InnerException is NotPublicException ? "the address is not public" : $"no answer: {problem.HttpRequestError}";
        }
#pragma warning disable CA1031 // Whatever a receiver or the way to it does, it must not end the worker.
        catch (Exception problem)
#pragma warning restore CA1031
        {
            return $"the send failed: {problem.GetType().Name}";
        }
    }

    /// <summary>Looks up the name and connects to what was looked at, and to nothing else: a name can say another address next time.</summary>
    async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = await _resolve(host, cancel);
        var plain = context.InitialRequestMessage.RequestUri!.Scheme == Uri.UriSchemeHttp;
        if (addresses.Length == 0 || !addresses.All(address => plain ? _thisMachine && IPAddress.IsLoopback(address) : Receivers.IsPublic(address)))
            throw new NotPublicException();
        // One after the other, each with its share of the time, and one share left for the answer: an address that is dead must
        // not take the whole try. All of them were looked at above.
        var some = addresses.Take(MostAddresses).ToList();
        Exception? last = null;
        foreach (var address in some)
        {
            using var share = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            share.CancelAfter(_timeout / (some.Count + 1));
            try
            {
                return await _connect(address, context.DnsEndPoint.Port, share.Token);
            }
            catch (SocketException problem)
            {
                last = problem;
            }
            catch (OperationCanceledException problem) when (!cancel.IsCancellationRequested)
            {
                last = problem;
            }
        }

        throw new IOException("No address took the connection.", last);
    }

    /// <summary>A plain connection to one address.</summary>
    internal static async ValueTask<Stream> SocketAsync(IPAddress address, int port, CancellationToken cancel)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, cancel);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
