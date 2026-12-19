using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Application.Ingestion;
using Noovio.Pulse.Domain;
using Noovio.Pulse.Infrastructure.WarcraftLogs;

namespace Noovio.Pulse.Infrastructure.Hosting;

/// <summary>
/// Ingestion raid (Warcraft Logs) à son propre rythme, une fois par jour par défaut. L'échéance part du dernier snapshot
/// raid en base, pas du démarrage : un déploiement ne relance pas une ingestion qui vient d'avoir lieu, et ne dépense
/// donc aucun point. Une demande par l'API admin (<see cref="RaidIngestionMonitor"/>, page « Ingestions » de PulseAdmin) la lance tout de suite.
/// Sans identifiants Warcraft Logs, le worker ne fait rien.
/// </summary>
public sealed class RaidIngestionWorker(
    IServiceScopeFactory scopes,
    RaidIngestionMonitor monitor,
    IOptions<WarcraftLogsOptions> options,
    TimeProvider time,
    ILogger<RaidIngestionWorker> logger) : BackgroundService
{
    /// <summary>Laisse démarrer le site et l'ingestion Mythique+ avant d'interroger Warcraft Logs (une demande passe outre).</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    /// <summary>Après un échec : on réessaie plus tard (le cache des classements déjà lus évite de les repayer).</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);

    /// <summary>Attente maximale entre deux vérifications de l'échéance.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        monitor.Enabled = options.Value.IsConfigured;
        if (!monitor.Enabled)
        {
            logger.LogInformation("WarcraftLogs:ClientId / ClientSecret absents : pas d'ingestion raid.");
            return;
        }

        await monitor.WaitAsync(StartupDelay, time, stoppingToken);
        // Les snapshots sont lus à travers un cache de quelques minutes : la fin d'une exécution est aussi retenue ici.
        DateTimeOffset? lastRun = null;
        DateTimeOffset? retryAt = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var due = await NextDueAsync(stoppingToken);
            if (lastRun is { } last && last + options.Value.Interval > due)
            {
                due = last + options.Value.Interval;
            }
            if (retryAt is { } retry && retry > due)
            {
                due = retry;
            }
            monitor.NextDueUtc = due;

            var requestedBy = monitor.TakeRequest();
            var now = time.GetUtcNow();
            if (requestedBy is null && due > now)
            {
                await monitor.WaitAsync(Min(due - now, CheckInterval), time, stoppingToken);
                continue;
            }

            if (requestedBy is not null)
            {
                logger.LogInformation("Ingestion raid forcée par {Requester}", requestedBy);
            }

            var progress = monitor.Started(time.GetUtcNow(), forced: requestedBy is not null);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var report = await scope.ServiceProvider.GetRequiredService<MetaIngestionService>().RunRaidAsync(stoppingToken, progress);
                lastRun = time.GetUtcNow();
                retryAt = null;
                var summary = $"{report.Season} en {report.Duration:hh\\:mm\\:ss} : " +
                              string.Join(", ", report.Specs.Select(s => $"{s.Spec}={s.Profiles}/{s.Candidates}"));
                logger.LogInformation("Ingestion raid terminée : {Summary}", summary);
                monitor.Completed(lastRun.Value, succeeded: true, summary);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Ingestion raid en échec, nouvel essai dans {Delay}", RetryDelay);
                retryAt = time.GetUtcNow() + RetryDelay;
                monitor.Completed(time.GetUtcNow(), succeeded: false, ex.Message);
            }
        }
    }

    /// <summary>Dernier snapshot raid + intervalle ; maintenant s'il n'y en a aucun.</summary>
    private async Task<DateTimeOffset> NextDueAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var summaries = await scope.ServiceProvider.GetRequiredService<ISpecMetaQueries>().GetSummariesAsync(MetaMode.Raid, ct);
            return summaries.Count == 0 ? time.GetUtcNow() : summaries.Max(s => s.ComputedAtUtc) + options.Value.Interval;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Base momentanément indisponible : on revérifie plus tard plutôt que d'arrêter le worker.
            logger.LogWarning(ex, "Échéance de l'ingestion raid illisible");
            return time.GetUtcNow() + CheckInterval;
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
