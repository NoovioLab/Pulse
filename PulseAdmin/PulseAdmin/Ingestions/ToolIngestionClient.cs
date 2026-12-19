using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace PulseAdmin.Ingestions;

/// <summary>
/// Où trouver l'API admin des outils : section <c>Ingestions</c>. La clé est <c>Admin__ApiKey</c> de PulseMetrics
/// (recopiée par <c>deploy/setup-server.sh</c>).
/// </summary>
public sealed class IngestionsOptions
{
    public const string SectionName = "Ingestions";

    /// <summary>Racine de PulseMetrics : chaque outil vit sous son préfixe (/front, /life, /burst).</summary>
    public string BaseUrl { get; set; } = "https://pulsemetrics.fr";

    public string ApiKey { get; set; } = "";

    /// <summary>Préfixes des outils suivis, dans l'ordre d'affichage.</summary>
    public string[] Tools { get; set; } = ["front", "life", "burst"];

    public bool IsConfigured => ApiKey.Length >= 16;
}

/// <summary>État d'un outil, ou la raison pour laquelle il n'a pas pu être lu.</summary>
public sealed record ToolReading(string Tool, ToolStatus? Status, string? Error);

/// <summary>Réponse d'un ordre (lancer une ingestion) : succès et message de l'outil.</summary>
public sealed record ToolActionResult(bool Accepted, string Message);

/// <summary>
/// Client de l'API admin de Front, Life et Burst (<c>/{outil}/api/admin/ingestion</c>), authentifié par la clé d'admin.
/// Le BattleTag connecté accompagne chaque ordre (<c>X-Admin-Requester</c>) : il apparaît dans l'historique des demandes.
/// </summary>
public sealed class ToolIngestionClient(HttpClient http, IOptions<IngestionsOptions> options, ILogger<ToolIngestionClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IngestionsOptions _options = options.Value;

    public IReadOnlyList<string> Tools => _options.Tools;

    public bool IsConfigured => _options.IsConfigured;

    /// <summary>Les outils lus en parallèle : un outil injoignable n'empêche pas d'afficher les autres.</summary>
    public async Task<IReadOnlyList<ToolReading>> GetAllAsync(CancellationToken ct) =>
        await Task.WhenAll(_options.Tools.Select(tool => GetAsync(tool, ct)));

    public async Task<ToolReading> GetAsync(string tool, CancellationToken ct)
    {
        try
        {
            using var request = Request(HttpMethod.Get, tool, "api/admin/ingestion", requester: null);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return new ToolReading(tool, null, "clé d'admin refusée (Ingestions:ApiKey ≠ Admin:ApiKey de PulseMetrics)");
            }

            response.EnsureSuccessStatusCode();
            return new ToolReading(tool, await response.Content.ReadFromJsonAsync<ToolStatus>(Json, ct), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "État des ingestions de {Tool} illisible", tool);
            return new ToolReading(tool, null, ex.Message);
        }
    }

    /// <summary>Lance l'ingestion Mythique+ (<paramref name="raid"/> faux) ou raid de l'outil.</summary>
    public async Task<ToolActionResult> RequestAsync(string tool, bool raid, string requester, CancellationToken ct)
    {
        try
        {
            using var request = Request(HttpMethod.Post, tool, raid ? "api/admin/ingestion/raid" : "api/admin/ingestion", requester);
            using var response = await http.SendAsync(request, ct);
            var message = await MessageAsync(response, ct);
            return response.IsSuccessStatusCode
                ? new ToolActionResult(true, message ?? "Demande envoyée.")
                : new ToolActionResult(false, message ?? $"Refusée ({(int)response.StatusCode}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Demande d'ingestion {Mode} de {Tool} impossible", raid ? "raid" : "M+", tool);
            return new ToolActionResult(false, $"Outil injoignable : {ex.Message}");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string tool, string path, string? requester)
    {
        var request = new HttpRequestMessage(method, $"{_options.BaseUrl.TrimEnd('/')}/{tool}/{path}");
        request.Headers.Add("X-Admin-Key", _options.ApiKey);
        if (requester is { Length: > 0 })
        {
            request.Headers.Add("X-Admin-Requester", requester);
        }
        return request;
    }

    private static async Task<string?> MessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.TryGetProperty("message", out var message) ? message.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
