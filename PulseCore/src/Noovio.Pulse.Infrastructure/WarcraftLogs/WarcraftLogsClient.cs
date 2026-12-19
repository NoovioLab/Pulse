using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Noovio.Pulse.Infrastructure.WarcraftLogs;

/// <summary>
/// Client de l'API v2 de Warcraft Logs (GraphQL, https://www.warcraftlogs.com/api/v2/client), jeton client credentials.
/// Chaque requête passe par <see cref="WarcraftLogsBudget"/> et redemande <c>rateLimitData</c> dans le même document,
/// pour suivre le quota sans requête supplémentaire.
/// </summary>
public sealed class WarcraftLogsClient(
    HttpClient http,
    WarcraftLogsBudget budget,
    IOptions<WarcraftLogsOptions> options,
    TimeProvider time,
    ILogger<WarcraftLogsClient> logger)
{
    private const string RateLimitFields = "limitPerHour pointsSpentThisHour pointsResetIn databaseLimitPerHour databasePointsSpentThisHour";

    private readonly WarcraftLogsOptions _options = options.Value;

    /// <summary>
    /// Exécute <paramref name="query"/> (une requête sans le mot-clé <c>query</c> ni accolades externes, ex. « worldData { … } »)
    /// et rend son champ <c>data</c>. <paramref name="kind"/> nomme la sorte de requête, pour en apprendre le coût.
    /// </summary>
    public async Task<JsonElement> QueryAsync(string kind, string query, object? variables, string? variableDeclarations, CancellationToken ct)
    {
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException("WarcraftLogs:ClientId / WarcraftLogs:ClientSecret manquants.");
        }

        using var _ = await budget.EnterAsync(ct);
        var document = $"query{(variableDeclarations is null ? "" : $"({variableDeclarations})")} {{ {query} rateLimitData {{ {RateLimitFields} currentRequest }} }}";

        for (var attempt = 1; ; attempt++)
        {
            await WaitForBudgetAsync(budget.CostOf(kind), ct);
            var (status, retryAfter, data) = await PostAsync(document, variables, kind, ct);
            if (status != HttpStatusCode.TooManyRequests)
            {
                return data;
            }

            // Le quota a été entamé ailleurs (un autre client du compte) : on attend sa remise à zéro, une fois.
            logger.LogWarning("429 Warcraft Logs sur {Kind}, attente de la remise à zéro du quota", kind);
            budget.Exhausted(retryAfter);
            if (attempt == 2)
            {
                throw new HttpRequestException("Quota Warcraft Logs épuisé.", null, HttpStatusCode.TooManyRequests);
            }
        }
    }

    /// <summary>Attend que <paramref name="cost"/> tienne dans la part autorisée, en relisant le quota quand il le faut.</summary>
    private async Task WaitForBudgetAsync(WarcraftLogsCost cost, CancellationToken ct)
    {
        while (true)
        {
            if (budget.NeedsProbe)
            {
                await ProbeAsync(ct);
            }

            var wait = budget.WaitFor(cost);
            if (wait <= TimeSpan.Zero)
            {
                return;
            }

            budget.WaitingUntilUtc = time.GetUtcNow() + wait;
            try
            {
                await Task.Delay(wait, time, ct);
            }
            finally
            {
                budget.WaitingUntilUtc = null;
            }
            budget.Expire();
        }
    }

    /// <summary>Lit l'état du quota seul (le coût minimal d'une requête, un point).</summary>
    private async Task ProbeAsync(CancellationToken ct)
    {
        var (status, retryAfter, _) = await PostAsync($"query {{ rateLimitData {{ {RateLimitFields} }} }}", null, kind: null, ct);
        if (status == HttpStatusCode.TooManyRequests)
        {
            budget.Exhausted(retryAfter);
        }
    }

    private async Task<(HttpStatusCode Status, TimeSpan? RetryAfter, JsonElement Data)> PostAsync(string document, object? variables, string? kind, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v2/client")
        {
            Content = JsonContent.Create(new { query = document, variables })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return (response.StatusCode, response.Headers.RetryAfter?.Delta, default);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // Jeton révoqué ou expiré avant l'heure : redemandé à la prochaine requête.
            budget.AccessToken = null;
        }

        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("rateLimitData", out var rateLimit) && rateLimit.ValueKind == JsonValueKind.Object)
        {
            budget.Record(rateLimit, kind);
        }

        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var messages = string.Join(" | ", errors.EnumerateArray().Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : e.ToString()));
            throw new InvalidOperationException($"Warcraft Logs ({kind ?? "quota"}) : {messages}");
        }

        return (response.StatusCode, null, data.Clone());
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (budget.AccessToken is { } token && time.GetUtcNow() < budget.AccessTokenExpiresAtUtc)
        {
            return token;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "oauth/token")
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}")));

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<TokenResponse>(ct)
                   ?? throw new InvalidOperationException("Réponse OAuth Warcraft Logs vide.");

        budget.AccessToken = body.AccessToken;
        // Marge d'une heure : le jeton n'expire pas en pleine ingestion.
        budget.AccessTokenExpiresAtUtc = time.GetUtcNow().AddSeconds(Math.Max(60, body.ExpiresIn - 3600));
        return body.AccessToken;
    }

    private sealed record TokenResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("access_token")] string AccessToken,
        [property: System.Text.Json.Serialization.JsonPropertyName("expires_in")] int ExpiresIn);
}
