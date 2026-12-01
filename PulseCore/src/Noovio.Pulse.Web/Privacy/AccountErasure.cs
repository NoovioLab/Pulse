using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Usage;

namespace Noovio.Pulse.Web.Privacy;

/// <summary>
/// Supprime un compte Battle.net de tous les outils à la fois (Front, Life, Burst ont chacun leur base) et anonymise
/// ses benchs dans la base d'usage. Une seule instance pour le processus : l'hôte PulseMetrics la partage entre les
/// outils, et chacun s'y inscrit au démarrage (<see cref="Register"/>).
/// </summary>
public sealed class AccountErasure(ILogger<AccountErasure> logger)
{
    private readonly List<IServiceProvider> _tools = [];

    public void Register(IServiceProvider tool)
    {
        lock (_tools)
        {
            _tools.Add(tool);
        }
    }

    public async Task EraseAsync(long battleNetId, CancellationToken ct)
    {
        IServiceProvider[] tools;
        lock (_tools)
        {
            tools = [.. _tools];
        }

        foreach (var tool in tools)
        {
            await using var scope = tool.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAccountStore>().DeleteAsync(battleNetId, ct);
        }

        // La base d'usage est commune aux outils : une fois suffit.
        var benches = tools.Length == 0 ? 0 : await tools[0].AnonymizeAccountAsync(battleNetId, ct);
        // Sans l'identifiant : un compte effacé ne doit pas rester dans les journaux.
        logger.LogInformation("Compte supprimé à la demande de l'utilisateur ({Tools} outil(s), {Benches} bench(s) anonymisé(s))", tools.Length, benches);
    }
}
