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
/// donc aucun point. Sans identifiants Warcraft Logs, le worker ne fait rien.
/// </summary>
public sealed class RaidIngestionWorker(
    IServiceScopeFactory scopes,
    IOptions<WarcraftLogsOptions> options,
    TimeProvider time,
    ILogger<RaidIngestionWorker> logger) : BackgroundService
{
    /// <summary>Laisse démarrer le site et l'ingestion Mythique+ avant d'interroger Warcraft Logs.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    /// <summary>Après un échec : on réessaie plus tard (le cache des classements déjà lus évite de les repayer).</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);

    /// <summary>Attente maximale entre deux vérifications de l'échéance.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.IsConfigured)
        {
            logger.LogInformation("WarcraftLogs:ClientId / ClientSecret absents : pas d'ingestion raid.");
            return;
        }

        await Task.Delay(StartupDelay, time, stoppingToken);
        // Les snapshots sont lus à travers un cache de quelques minutes : la fin d'une exécution est aussi retenue ici.
        DateTimeOffset? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var due = await NextDueAsync(stoppingToken);
            if (lastRun is { } last && last + options.Value.Interval > due)
            {
                due = last + options.Value.Interval;
            }

            var now = time.GetUtcNow();
            if (due > now)
            {
                await Task.Delay(Min(due - now, CheckInterval), time, stoppingToken);
                continue;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var report = await scope.ServiceProvider.GetRequiredService<MetaIngestionService>().RunRaidAsync(stoppingToken);
                lastRun = time.GetUtcNow();
                logger.LogInformation("Ingestion raid terminée : {Season} en {Duration:hh\\:mm\\:ss} : {Specs}", report.Season, report.Duration,
                    string.Join(", ", report.Specs.Select(s => $"{s.Spec}={s.Profiles}/{s.Candidates}")));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Ingestion raid en échec, nouvel essai dans {Delay}", RetryDelay);
                await Task.Delay(RetryDelay, time, stoppingToken);
            }
        }
    }

    /// <summary>Dernier snapshot raid + intervalle ; maintenant s'il n'y en a aucun.</summary>
    private async Task<DateTimeOffset> NextDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var summaries = await scope.ServiceProvider.GetRequiredService<ISpecMetaQueries>().GetSummariesAsync(MetaMode.Raid, ct);
        return summaries.Count == 0 ? time.GetUtcNow() : summaries.Max(s => s.ComputedAtUtc) + options.Value.Interval;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
