using System.Text.Json;
using Npgsql;

namespace Platform.Data;

/// <summary>
/// Fetches a token for Azure's PostgreSQL from the platform's own address for tokens, for one identity. The token is the
/// password of one connection: it is not kept, not written into a log, and not shown in any message.
/// </summary>
public sealed class EntraTokens(Uri endpoint, string header, string clientId, HttpMessageHandler? handler = null) : IDisposable
{
    public const string Resource = "https://ossrdbms-aad.database.windows.net";

    readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };

    readonly Uri _address = new($"{endpoint.AbsoluteUri}?api-version=2019-08-01&resource={Uri.EscapeDataString(Resource)}&client_id={Uri.EscapeDataString(clientId)}");

    /// <summary>A data source keeps its tokens as long as the process lives, so only tests let them go.</summary>
    public void Dispose() => _http.Dispose();

    public async ValueTask<string> GetAsync(CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _address);
        request.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", header);
        byte[] body;
        HttpResponseMessage? response = null;
        try
        {
            response = await _http.SendAsync(request, cancel);
            body = await response.Content.ReadAsByteArrayAsync(cancel);
        }
        // Also when the connection's own time ran out: that is trouble to try again, like a database that does not answer.
        catch (Exception problem) when (problem is HttpRequestException or OperationCanceledException)
        {
            response?.Dispose();
            throw new NotSignedInException("the platform gave no token", problem);
        }

        using (response)
        {
            // Its answer is not repeated: it may have a token in it.
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new NotSignedInException($"the platform gave no token, but {(int)response.StatusCode}", null);
            return Token(body) ?? throw new NotSignedInException("the platform's answer has no token in the form of one", null);
        }
    }

    /// <summary>Only three parts of letters, digits, '-' and '_', with dots between them: so nothing else can reach the server's sign-in.</summary>
    static string? Token(byte[] body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            if (answer.RootElement.ValueKind != JsonValueKind.Object
                || !answer.RootElement.TryGetProperty("access_token", out var value) || value.ValueKind != JsonValueKind.String)
                return null;
            var token = value.GetString()!;
            return token.Length is > 0 and <= 16 * 1024 && token.Split('.').Length == 3 && token.Split('.').All(part => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                ? token
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>No token for the database. Like a database that is away: worth trying again, and said as such.</summary>
public sealed class NotSignedInException(string message, Exception? inner) : NpgsqlException(message, inner);
