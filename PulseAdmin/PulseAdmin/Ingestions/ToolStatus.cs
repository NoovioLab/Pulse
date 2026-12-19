namespace PulseAdmin.Ingestions;

// Miroir de la réponse de GET /{outil}/api/admin/ingestion (PulseCore, AdminEndpoints) : seuls les champs affichés.

public sealed record ToolStatus(
    string App,
    int Specs,
    DateTimeOffset NowUtc,
    MythicPlusStatus MythicPlus,
    RaidStatus Raid,
    QuotaStatus WarcraftLogsQuota);

/// <summary>Résumé de la méta en base pour un mode.</summary>
public sealed record MetaSummary(string Season, int SpecsWithData, int Players, DateTimeOffset OldestUtc, DateTimeOffset LatestUtc, double MedianItemLevel);

public sealed record MythicPlusStatus(
    TimeSpan Interval,
    DateTimeOffset? NextDueUtc,
    MetaSummary? Meta,
    IReadOnlyList<RunStatus> Runs,
    IReadOnlyList<RequestStatus> Requests)
{
    /// <summary>Le worker rend compte toutes les 5 s : au-delà, l'exécution « en cours » est arrêtée ou bloquée.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>L'exécution en cours, si le worker en donne encore des nouvelles.</summary>
    public RunStatus? CurrentAt(DateTimeOffset now) =>
        Runs.FirstOrDefault(r => r.Status == "Running" && now - r.UpdatedAtUtc <= StaleAfter);

    /// <summary>Une exécution restée « en cours » sans nouvelles (worker arrêté, service coupé en pleine ingestion).</summary>
    public RunStatus? StaleAt(DateTimeOffset now) =>
        Runs.FirstOrDefault(r => r.Status == "Running" && now - r.UpdatedAtUtc > StaleAfter);
}

public sealed record RunStatus(
    long Id,
    string Status,
    bool Forced,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ProfilesStartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Phase,
    string? CurrentSpec,
    int LeaderboardQueriesDone,
    int LeaderboardQueries,
    int SpecsDone,
    int ProfilesRead,
    int Candidates,
    string? Message)
{
    public TimeSpan? Duration => CompletedAtUtc - StartedAtUtc;
}

public sealed record RequestStatus(
    long Id,
    string Status,
    string RequestedBy,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? Message);

public sealed record RaidStatus(
    bool Configured,
    bool WorkerRunning,
    TimeSpan Interval,
    DateTimeOffset? NextDueUtc,
    string? PendingRequestBy,
    MetaSummary? Meta,
    RaidRun? Current,
    RaidOutcome? Last);

public sealed record RaidRun(
    DateTimeOffset? StartedAtUtc,
    bool Forced,
    string Phase,
    string? CurrentSpec,
    int LeaderboardQueriesDone,
    int LeaderboardQueries,
    int SpecsDone,
    int ProfilesRead,
    int Candidates);

public sealed record RaidOutcome(DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc, bool Forced, bool Succeeded, string Message);

public sealed record QuotaStatus(
    double MaxHourlyShare,
    QuotaUsage? Usage,
    DateTimeOffset? WaitingUntilUtc,
    IReadOnlyDictionary<string, QuotaCost>? Costs);

public sealed record QuotaUsage(
    int LimitPerHour,
    double PointsSpentThisHour,
    int DatabaseLimitPerHour,
    double DatabasePointsSpentThisHour,
    DateTimeOffset ResetsAtUtc);

public sealed record QuotaCost(double Points, double DatabasePoints);

/// <summary>Avancement commun aux deux modes, pour la barre de progression : classement puis profils.</summary>
public static class Progress
{
    /// <summary>Moitié pour le classement, moitié pour les profils : une estimation lisible, pas une durée.</summary>
    public static double Of(string phase, int queriesDone, int queries, int profilesRead, int candidates) =>
        phase == "Profiles"
            ? 0.5 + Ratio(profilesRead, candidates) / 2
            : Ratio(queriesDone, queries) / 2;

    public static double Ratio(int done, int total) => total == 0 ? 0 : Math.Clamp((double)done / total, 0, 1);
}
