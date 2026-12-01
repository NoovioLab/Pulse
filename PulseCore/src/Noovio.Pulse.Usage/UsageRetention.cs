using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Noovio.Pulse.Usage;

/// <summary>
/// Effacement et durée de conservation dans la base d'usage : les benchs sont anonymisés (comme sans accord au bandeau)
/// plutôt que supprimés, pour que les volumes de PulseAdmin ne changent pas. Sans base d'usage configurée, rien à faire.
/// </summary>
public static class UsageRetention
{
    /// <summary>Droit à l'effacement : les benchs du compte perdent compte, royaume et personnage.</summary>
    public static Task<int> AnonymizeAccountAsync(this IServiceProvider services, long battleNetId, CancellationToken ct) =>
        AnonymizeAsync(services, e => e.BattleNetId == battleNetId, ct);

    /// <summary>Les benchs plus anciens que <paramref name="before"/> perdent compte, royaume et personnage.</summary>
    public static Task<int> AnonymizeOlderThanAsync(this IServiceProvider services, DateTimeOffset before, CancellationToken ct) =>
        AnonymizeAsync(services, e => e.OccurredAtUtc < before && !e.Anonymous, ct);

    private static async Task<int> AnonymizeAsync(IServiceProvider services, System.Linq.Expressions.Expression<Func<BenchEvent, bool>> which, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<UsageDbContext>() is not { } db)
        {
            return 0;
        }

        return await db.BenchEvents.Where(which).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Anonymous, true)
            .SetProperty(e => e.BattleNetId, (long?)null)
            .SetProperty(e => e.RealmSlug, "")
            .SetProperty(e => e.RealmName, "")
            .SetProperty(e => e.CharacterName, ""), ct);
    }
}
