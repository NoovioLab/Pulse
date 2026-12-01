using Microsoft.Extensions.Hosting;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Usage;

namespace Noovio.Pulse.Web.Privacy;

/// <summary>
/// Applique les durées de conservation annoncées par la politique de confidentialité, une fois par jour :
/// comptes sans connexion depuis 13 mois supprimés (avec leurs personnages), benchs de plus de 13 mois anonymisés.
/// Chaque outil purge sa base ; la purge de la base d'usage commune est sans effet au deuxième passage.
/// </summary>
public sealed class RetentionWorker(IServiceProvider services, TimeProvider time, ILogger<RetentionWorker> logger) : BackgroundService
{
    /// <summary>13 mois, la durée annoncée dans la politique de confidentialité.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(395);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Laisse le site démarrer (et la base d'usage se migrer) avant la première purge.
        await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        do
        {
            try
            {
                var before = time.GetUtcNow() - Retention;
                await using var scope = services.CreateAsyncScope();
                var accounts = await scope.ServiceProvider.GetRequiredService<IAccountStore>().PurgeInactiveAsync(before, stoppingToken);
                var benches = await services.AnonymizeOlderThanAsync(before, stoppingToken);
                if (accounts > 0 || benches > 0)
                {
                    logger.LogInformation("Conservation : {Accounts} compte(s) inactif(s) supprimé(s), {Benches} bench(s) anonymisé(s)", accounts, benches);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Purge de conservation en échec : nouvel essai demain");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
