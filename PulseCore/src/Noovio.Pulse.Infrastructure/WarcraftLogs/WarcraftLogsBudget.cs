using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Noovio.Pulse.Infrastructure.WarcraftLogs;

/// <summary>Points dépensés et plafonds de l'heure en cours, tels que rendus par <c>rateLimitData</c>.</summary>
public sealed record WarcraftLogsUsage(
    int LimitPerHour,
    double PointsSpentThisHour,
    int DatabaseLimitPerHour,
    double DatabasePointsSpentThisHour,
    DateTimeOffset ResetsAtUtc);

/// <summary>Coût d'une requête en points de requête (dont la part « Database »).</summary>
public sealed record WarcraftLogsCost(double Points, double DatabasePoints);

/// <summary>
/// Garde-fou du quota horaire Warcraft Logs, unique au processus (les trois outils partagent un seul client) :
/// <list type="bullet">
/// <item>une requête à la fois ;</item>
/// <item>avant chaque requête, l'état du quota est connu (relu par une sonde d'un point s'il ne l'est pas) et la requête
/// n'est envoyée que si son coût estimé tient sous <see cref="WarcraftLogsOptions.MaxHourlyShare"/> des deux plafonds ;
/// sinon on attend la remise à zéro de l'heure ;</item>
/// <item>le coût de chaque sorte de requête est appris de la réponse (<c>rateLimitData.currentRequest</c>).</item>
/// </list>
/// Le jeton OAuth est gardé ici aussi, pour la même raison.
/// </summary>
public sealed class WarcraftLogsBudget(IOptions<WarcraftLogsOptions> options, TimeProvider time, ILogger<WarcraftLogsBudget> logger)
{
    /// <summary>Marge après l'heure de remise à zéro annoncée, pour ne pas arriver une seconde trop tôt.</summary>
    private static readonly TimeSpan ResetMargin = TimeSpan.FromSeconds(15);

    private readonly WarcraftLogsOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, WarcraftLogsCost> _costs = [];

    public WarcraftLogsUsage? Usage { get; private set; }

    /// <summary>Part de chaque quota horaire que Pulse s'autorise.</summary>
    public double MaxHourlyShare => _options.MaxHourlyShare;

    /// <summary>Fin de la pause en cours, quand une requête attend la remise à zéro du quota ; null sinon.</summary>
    public DateTimeOffset? WaitingUntilUtc { get; internal set; }

    /// <summary>Coût appris de chaque sorte de requête (copie, pour l'affichage).</summary>
    public IReadOnlyDictionary<string, WarcraftLogsCost> KnownCosts
    {
        get { lock (_costs) { return new Dictionary<string, WarcraftLogsCost>(_costs); } }
    }

    internal string? AccessToken { get; set; }
    internal DateTimeOffset AccessTokenExpiresAtUtc { get; set; }

    /// <summary>Réserve l'accès à l'API : une requête à la fois dans tout le processus.</summary>
    internal async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Release(_gate);
    }

    /// <summary>Coût connu (ou supposé) d'une sorte de requête.</summary>
    internal WarcraftLogsCost CostOf(string kind)
    {
        lock (_costs)
        {
            return _costs.GetValueOrDefault(kind) ?? new WarcraftLogsCost(_options.InitialCostEstimate, _options.InitialCostEstimate);
        }
    }

    /// <summary>L'état du quota est à relire : jamais lu, ou l'heure annoncée est passée.</summary>
    internal bool NeedsProbe => Usage is null || time.GetUtcNow() >= Usage.ResetsAtUtc;

    /// <summary>
    /// Temps à attendre avant de pouvoir dépenser <paramref name="cost"/> ; zéro si ça tient dans la part autorisée.
    /// Lève une exception si la requête ne tiendrait jamais, même quota vide (réglage incohérent).
    /// </summary>
    internal TimeSpan WaitFor(WarcraftLogsCost cost)
    {
        var usage = Usage ?? throw new InvalidOperationException("Quota Warcraft Logs inconnu.");
        var points = usage.LimitPerHour * _options.MaxHourlyShare;
        var database = usage.DatabaseLimitPerHour * _options.MaxHourlyShare;
        if (cost.Points > points || cost.DatabasePoints > database)
        {
            throw new InvalidOperationException(
                $"Requête Warcraft Logs trop chère ({cost.Points:0.#} pts, {cost.DatabasePoints:0.#} pts Database) pour la part autorisée " +
                $"({points:0.#} / {database:0.#} par heure).");
        }

        if (usage.PointsSpentThisHour + cost.Points <= points && usage.DatabasePointsSpentThisHour + cost.DatabasePoints <= database)
        {
            return TimeSpan.Zero;
        }

        var wait = usage.ResetsAtUtc - time.GetUtcNow() + ResetMargin;
        logger.LogInformation(
            "Quota Warcraft Logs : {Points:0.#}/{PointsCap:0.#} pts et {Db:0.#}/{DbCap:0.#} pts Database dépensés cette heure, " +
            "prochaine requête ({Cost:0.#} / {DbCost:0.#}) dans {Wait:mm\\:ss}",
            usage.PointsSpentThisHour, points, usage.DatabasePointsSpentThisHour, database, cost.Points, cost.DatabasePoints, wait);
        return wait < TimeSpan.Zero ? ResetMargin : wait;
    }

    /// <summary>Après l'attente de la remise à zéro : l'état sera relu avant la requête suivante.</summary>
    internal void Expire() => Usage = Usage is null ? null : Usage with { ResetsAtUtc = time.GetUtcNow() };

    /// <summary>
    /// Enregistre <c>rateLimitData</c> lu dans une réponse. La dépense rendue peut ne pas inclure la requête elle-même :
    /// on y ajoute son coût quand il est connu, pour rester du côté prudent.
    /// </summary>
    internal void Record(JsonElement rateLimitData, string? kind)
    {
        var resetIn = rateLimitData.GetProperty("pointsResetIn").GetInt32();
        var usage = new WarcraftLogsUsage(
            rateLimitData.GetProperty("limitPerHour").GetInt32(),
            rateLimitData.GetProperty("pointsSpentThisHour").GetDouble(),
            rateLimitData.GetProperty("databaseLimitPerHour").GetInt32(),
            rateLimitData.GetProperty("databasePointsSpentThisHour").GetDouble(),
            time.GetUtcNow().AddSeconds(resetIn));

        if (kind is not null && rateLimitData.TryGetProperty("currentRequest", out var current) && current.ValueKind == JsonValueKind.Object)
        {
            var cost = new WarcraftLogsCost(Number(current, "total"), Number(current, "database"));
            lock (_costs)
            {
                _costs[kind] = cost;
            }
            usage = usage with
            {
                PointsSpentThisHour = usage.PointsSpentThisHour + cost.Points,
                DatabasePointsSpentThisHour = usage.DatabasePointsSpentThisHour + cost.DatabasePoints
            };
            logger.LogDebug("Warcraft Logs {Kind} : {Points} pts dont {Db} Database", kind, cost.Points, cost.DatabasePoints);
        }

        Usage = usage;
    }

    /// <summary>Un 429 : l'API dit que le quota est épuisé, on attend sa remise à zéro.</summary>
    internal void Exhausted(TimeSpan? retryAfter)
    {
        var resetsAt = time.GetUtcNow() + (retryAfter ?? TimeSpan.FromMinutes(10));
        Usage = Usage is null
            ? new WarcraftLogsUsage(1, 1, 1, 1, resetsAt)
            : Usage with { PointsSpentThisHour = Usage.LimitPerHour, ResetsAtUtc = resetsAt };
    }

    private static double Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
