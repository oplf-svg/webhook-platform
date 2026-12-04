using System.Net.Http.Headers;
using System.Text.Json;

namespace Platform.Google;

/// <summary>Who the receiver is towards Google: a token in the header of each call.</summary>
public interface ITokens
{
    Task<AuthenticationHeaderValue> HeaderAsync(CancellationToken cancel);
}

/// <summary>
/// The service account that Cloud Run gives this service, by the metadata server on the same machine: no key is kept anywhere.
/// A token is kept until five minutes before it ends. Its value is never written down.
/// </summary>
public sealed class MetadataTokens(HttpClient http, TimeProvider clock) : ITokens, IDisposable
{
    // Reached only from inside Google: the name resolves to an address on the machine itself, and only with this header does it answer.
    static readonly Uri Address = new("http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token");
    static readonly TimeSpan Early = TimeSpan.FromMinutes(5);
    readonly SemaphoreSlim _one = new(1, 1);
    // One object, so that it is read whole or not at all.
    Kept? _kept;

    public void Dispose() => _one.Dispose();

    sealed record Kept(string Token, DateTimeOffset Until);

    public async Task<AuthenticationHeaderValue> HeaderAsync(CancellationToken cancel)
    {
        if (_kept is { } kept && clock.GetUtcNow() < kept.Until)
            return new AuthenticationHeaderValue("Bearer", kept.Token);
        await _one.WaitAsync(cancel);
        try
        {
            if (_kept is { } again && clock.GetUtcNow() < again.Until)
                return new AuthenticationHeaderValue("Bearer", again.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, Address);
            request.Headers.Add("Metadata-Flavor", "Google");
            using var answer = await http.SendAsync(request, cancel);
            answer.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await answer.Content.ReadAsStreamAsync(cancel));
            var token = document.RootElement.GetProperty("access_token").GetString() is { Length: > 0 } given ? given : throw new InvalidDataException("no token");
            var seconds = document.RootElement.GetProperty("expires_in").GetInt32();
            _kept = new Kept(token, clock.GetUtcNow().AddSeconds(seconds) - Early);
            return new AuthenticationHeaderValue("Bearer", token);
        }
        finally
        {
            _one.Release();
        }
    }
}
