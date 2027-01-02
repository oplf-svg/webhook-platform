using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Platform.Core;
using Platform.Data;

namespace Platform.Tests;

/// <summary>What a stand-in receiver got with one request.</summary>
public sealed record Heard(string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>A receiver on this machine that keeps what it hears and answers as it is told: it can also say nothing, or never end.</summary>
public sealed class StandIn : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _over = new();
    readonly Task _accepting;

    public ConcurrentQueue<Heard> Heard { get; } = new();

    /// <summary>What is written back. Null says nothing and keeps the line open.</summary>
    public string? Answer { get; set; } = Says(200);

    /// <summary>Whether the answer's text goes on for ever.</summary>
    public bool Endless { get; set; }

    long _taken;

    /// <summary>How many bytes of an endless text the other side took.</summary>
    public long Taken => Interlocked.Read(ref _taken);

    public StandIn()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Url => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}/told");

    public static string Says(int status, string more = "") => $"HTTP/1.1 {status} X\r\nContent-Length: 0\r\nConnection: close\r\n{more}\r\n";

    async Task AcceptAsync()
    {
        var open = new List<Task>();
        try
        {
            while (true)
                open.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_over.Token)));
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(open);
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        using var mine = client;
        try
        {
            var stream = client.GetStream();
            var read = new List<byte>();
            var buffer = new byte[4096];
            int end;
            while ((end = read.ToArray().AsSpan().IndexOf("\r\n\r\n"u8)) < 0)
            {
                var count = await stream.ReadAsync(buffer, _over.Token);
                if (count == 0)
                    return;
                read.AddRange(buffer.AsSpan(0, count));
            }

            var lines = Encoding.ASCII.GetString([.. read], 0, end).Split("\r\n");
            var headers = lines.Skip(1).Select(line => line.Split(':', 2)).ToDictionary(part => part[0], part => part[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var length = int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture);
            while (read.Count < end + 4 + length)
            {
                var count = await stream.ReadAsync(buffer, _over.Token);
                if (count == 0)
                    return;
                read.AddRange(buffer.AsSpan(0, count));
            }

            Heard.Enqueue(new Heard(lines[0].Split(' ')[1], headers, [.. read.Skip(end + 4).Take(length)]));
            if (Answer is not { } answer)
            {
                await Task.Delay(Timeout.Infinite, _over.Token);
                return;
            }

            if (!Endless)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), _over.Token);
                return;
            }

            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 1000000000000\r\n\r\n"u8.ToArray(), _over.Token);
            while (true)
            {
                await stream.WriteAsync(buffer, _over.Token);
                Interlocked.Add(ref _taken, buffer.Length);
            }
        }
        catch (Exception problem) when (problem is IOException or OperationCanceledException or SocketException)
        {
            // The other side hung up, or the test is over.
        }
    }

    bool _ended;

    public async ValueTask DisposeAsync()
    {
        // A test may end it before the class does.
        if (_ended)
            return;
        _ended = true;
        await _over.CancelAsync();
        await _accepting;
        _listener.Stop();
        _over.Dispose();
    }

    /// <summary>A file with receivers, as a worker reads it. Each gets a secret that is returned.</summary>
    internal static (Receivers Receivers, Dictionary<string, byte[]> Secrets) Named(params (string Feed, string Url)[] receivers)
    {
        var secrets = receivers.ToDictionary(one => one.Feed, _ => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
            {
                receivers = receivers.Select(one => new { feed = one.Feed, url = one.Url, secrets = new[] { "whsec_" + Convert.ToBase64String(secrets[one.Feed]) } }),
            }));
            return (Data.Receivers.Read(path, thisMachine: true), secrets);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Whether the signature of what was heard was made with this secret.</summary>
    public static bool IsSigned(Heard heard, byte[] secret) =>
        Signature.IsRight([secret], new Envelope(heard.Headers["webhook-id"], heard.Headers["webhook-timestamp"], heard.Headers["webhook-signature"]), heard.Body);
}
