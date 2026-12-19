namespace Noovio.Pulse.Infrastructure.WarcraftLogs;

/// <summary>
/// Accès à l'API v2 (GraphQL) de Warcraft Logs, section <c>WarcraftLogs</c>, commune aux outils.
/// Client créé sur https://www.warcraftlogs.com/api/clients (identifiant + secret, flux client credentials).
/// </summary>
public sealed class WarcraftLogsOptions
{
    public const string SectionName = "WarcraftLogs";

    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    /// <summary>Zone (palier de raid) imposée ; 0 = la dernière zone de raid Mythique de la dernière extension.</summary>
    public int ZoneId { get; set; }

    /// <summary>Difficulté Warcraft Logs : 5 = Mythique.</summary>
    public int Difficulty { get; set; } = 5;

    /// <summary>Boss lus par spécialisation, en partant du dernier : une page de 100 classés chacun.</summary>
    public int EncountersPerSpec { get; set; } = 2;

    /// <summary>
    /// Plafond quand les premiers boss ne donnent pas assez de joueurs (spécialisation rare, début de palier) :
    /// les boss précédents complètent, jusqu'à ce nombre de requêtes par spécialisation.
    /// </summary>
    public int MaxEncountersPerSpec { get; set; } = 4;

    /// <summary>
    /// Part maximale de chaque quota horaire (points de requête et points « Database ») que Pulse s'autorise :
    /// le quota est commun à tous les clients du compte, le reste leur est laissé. Au-delà, on attend la remise à zéro.
    /// </summary>
    public double MaxHourlyShare { get; set; } = 0.5;

    /// <summary>
    /// Coût supposé d'une requête jamais vue, en points de chaque sorte, avant que l'API ne donne le coût réel
    /// (<c>rateLimitData.currentRequest</c>). Volontairement pessimiste.
    /// </summary>
    public double InitialCostEstimate { get; set; } = 25;

    /// <summary>Fréquence de l'ingestion raid : les classements de raid bougent lentement.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Durée de cache d'un classement (boss, spécialisation) déjà lu : un redémarrage (déploiement) ou une ingestion
    /// interrompue reprend sans redépenser de points.
    /// </summary>
    public TimeSpan RankingsCacheDuration { get; set; } = TimeSpan.FromHours(20);

    /// <summary>Régions servies par l'API Blizzard globale : les joueurs chinois sont ignorés.</summary>
    public string[] Regions { get; set; } = ["us", "eu", "kr", "tw"];
}
