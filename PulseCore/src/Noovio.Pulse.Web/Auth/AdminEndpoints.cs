using Microsoft.Extensions.Options;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Application.Ingestion;
using Noovio.Pulse.Domain;
using Noovio.Pulse.Domain.Roles;
using Noovio.Pulse.Infrastructure.Hosting;
using Noovio.Pulse.Infrastructure.WarcraftLogs;

namespace Noovio.Pulse.Web.Auth;

/// <summary>
/// API d'administration, lue par la page « Ingestions » de PulseAdmin (https://admin.pulsemetrics.fr/ingestions) :
/// état des ingestions Mythique+ et raid, quota Warcraft Logs, méta en base, et déclenchement hors calendrier.
/// Authentification : en-tête <c>X-Admin-Key</c> (<c>Admin:ApiKey</c>) ou session d'un BattleTag admin.
/// <code>curl https://pulsemetrics.fr/&lt;application&gt;/api/admin/ingestion -H "X-Admin-Key: …"
/// curl -X POST https://pulsemetrics.fr/&lt;application&gt;/api/admin/ingestion -H "X-Admin-Key: …"
/// curl -X POST https://pulsemetrics.fr/&lt;application&gt;/api/admin/ingestion/raid -H "X-Admin-Key: …"</code>
/// </summary>
public static class AdminEndpoints
{
    public static IServiceCollection AddPulseAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AdminOptions>(configuration.GetSection(AdminOptions.SectionName));
        services.AddScoped<AdminAccess>();
        return services;
    }

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").DisableAntiforgery();

        // Mythique+ : une demande en base, relevée par le worker sous 5 s (ou rattachée à l'ingestion en cours).
        admin.MapPost("/ingestion", async (HttpContext context, AdminAccess access, IIngestionRequestStore requests, CancellationToken ct) =>
        {
            if (access.Requester(context) is not { } requester)
            {
                return Results.Unauthorized();
            }

            var request = await requests.RequestAsync(requester, ct);
            return Results.Accepted("/api/admin/ingestion", new
            {
                request.Id,
                Status = request.Status.ToString(),
                request.RequestedAtUtc,
                Message = "Demande enregistrée : le worker la lance sous 5 s, ou la rattache à l'ingestion en cours (environ 30 min d'ingestion)."
            });
        });

        // Raid : la demande réveille le worker raid de ce processus (suivi en mémoire).
        admin.MapPost("/ingestion/raid", (HttpContext context, AdminAccess access, RaidIngestionMonitor monitor) =>
        {
            if (access.Requester(context) is not { } requester)
            {
                return Results.Unauthorized();
            }

            if (!monitor.Enabled)
            {
                return Results.Conflict(new { Message = "Ingestion raid inactive ici : identifiants Warcraft Logs manquants, ou workers arrêtés." });
            }

            return monitor.Request(requester)
                ? Results.Accepted("/api/admin/ingestion", new { Message = "Calcul raid demandé : le worker le lance dans quelques secondes." })
                : Results.Conflict(new { Message = "Un calcul raid est déjà en cours ou demandé." });
        });

        admin.MapGet("/ingestion", async (HttpContext context, AdminAccess access, PulseApp pulse, IIngestionRequestStore requests,
            IIngestionRunStore runs, ISpecMetaQueries metas, RaidIngestionMonitor monitor, WarcraftLogsBudget budget,
            IOptions<WarcraftLogsOptions> warcraftLogs, IOptions<IngestionOptions> ingestion, TimeProvider time, CancellationToken ct) =>
        {
            if (access.Requester(context) is null)
            {
                return Results.Unauthorized();
            }

            var mplus = await metas.GetSummariesAsync(MetaMode.MythicPlus, ct);
            var raid = await metas.GetSummariesAsync(MetaMode.Raid, ct);
            var current = monitor.Current;

            return Results.Ok(new
            {
                App = pulse.DisplayName,
                Specs = pulse.Role.Specs.Count,
                NowUtc = time.GetUtcNow(),
                MythicPlus = new
                {
                    Interval = ingestion.Value.Interval,
                    NextDueUtc = mplus.Count == 0 ? (DateTimeOffset?)null : mplus.Max(s => s.ComputedAtUtc) + ingestion.Value.Interval,
                    Meta = Meta(mplus),
                    Runs = (await runs.GetRecentAsync(20, ct)).Select(r => new
                    {
                        r.Id,
                        Status = r.Status.ToString(),
                        r.Forced,
                        r.StartedAtUtc,
                        r.UpdatedAtUtc,
                        r.ProfilesStartedAtUtc,
                        r.CompletedAtUtc,
                        Phase = r.Phase.ToString(),
                        CurrentSpec = r.CurrentSpec?.ToString(),
                        r.LeaderboardQueriesDone,
                        r.LeaderboardQueries,
                        r.SpecsDone,
                        r.ProfilesRead,
                        r.Candidates,
                        r.Message
                    }),
                    Requests = (await requests.GetRecentAsync(10, ct)).Select(r => new
                    {
                        r.Id,
                        Status = r.Status.ToString(),
                        r.RequestedBy,
                        r.RequestedAtUtc,
                        r.StartedAtUtc,
                        r.CompletedAtUtc,
                        r.Message
                    })
                },
                Raid = new
                {
                    Configured = warcraftLogs.Value.IsConfigured,
                    WorkerRunning = monitor.Enabled,
                    Interval = warcraftLogs.Value.Interval,
                    monitor.NextDueUtc,
                    PendingRequestBy = monitor.PendingRequestBy,
                    Meta = Meta(raid),
                    Current = current is null ? null : new
                    {
                        StartedAtUtc = monitor.CurrentStartedAtUtc,
                        Forced = monitor.CurrentForced,
                        Phase = current.Phase.ToString(),
                        CurrentSpec = current.CurrentSpec?.ToString(),
                        current.LeaderboardQueriesDone,
                        current.LeaderboardQueries,
                        current.SpecsDone,
                        current.ProfilesRead,
                        current.Candidates
                    },
                    monitor.Last
                },
                // Commun aux trois outils (un seul client Warcraft Logs) : chaque outil rend la même chose.
                WarcraftLogsQuota = new
                {
                    budget.MaxHourlyShare,
                    budget.Usage,
                    budget.WaitingUntilUtc,
                    Costs = budget.KnownCosts
                }
            });
        });

        return app;
    }

    /// <summary>Résumé de la méta en base : spécialisations calculées, joueurs, dernier calcul, saison.</summary>
    private static object? Meta(IReadOnlyList<SpecMetaSummary> summaries) => summaries.Count == 0 ? null : new
    {
        Season = summaries.MaxBy(s => s.ComputedAtUtc)!.Season,
        SpecsWithData = summaries.Count,
        Players = summaries.Sum(s => s.SampleSize),
        OldestUtc = summaries.Min(s => s.ComputedAtUtc),
        LatestUtc = summaries.Max(s => s.ComputedAtUtc),
        MedianItemLevel = summaries.Select(s => s.MedianItemLevel).Order().ElementAt(summaries.Count / 2)
    };
}
