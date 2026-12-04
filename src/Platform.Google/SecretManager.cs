using System.Text;
using System.Text.Json;

namespace Platform.Google;

/// <summary>The secret that GitHub signs with, read once from Secret Manager in this project: its newest version.</summary>
public static class SecretManager
{
    public static async Task<string> ReadAsync(HttpClient http, ITokens tokens, string project, string name, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://secretmanager.googleapis.com/v1/projects/{project}/secrets/{name}/versions/latest:access"));
        request.Headers.Authorization = await tokens.HeaderAsync(cancel);
        using var answer = await http.SendAsync(request, cancel);
        // Said by its code only: an answer of Google's could hold anything.
        if (!answer.IsSuccessStatusCode)
            throw new HttpRequestException($"Secret Manager answered {(int)answer.StatusCode}", null, answer.StatusCode);
        using var document = JsonDocument.Parse(await answer.Content.ReadAsStreamAsync(cancel));
        return Encoding.UTF8.GetString(Convert.FromBase64String(document.RootElement.GetProperty("payload").GetProperty("data").GetString() ?? ""));
    }
}
