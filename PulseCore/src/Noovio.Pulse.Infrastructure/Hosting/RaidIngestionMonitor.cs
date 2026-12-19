using Noovio.Pulse.Application.Ingestion;

namespace Noovio.Pulse.Infrastructure.Hosting;

/// <summary>Bilan d'une exécution raid terminée.</summary>
public sealed record RaidIngestionOutcome(DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc, bool Forced, bool Succeeded, string Message);

/// <summary>
/// Suivi de l'ingestion raid, en mémoire, partagé par <see cref="RaidIngestionWorker"/> et l'API admin
/// (même conteneur, même processus), lue par la page « Ingestions » de PulseAdmin. Rien n'est écrit en base : après un redémarrage, la page repart du dernier
/// snapshot raid. Une demande « Lancer » réveille le worker sans attendre son échéance.
/// </summary>
public sealed class RaidIngestionMonitor
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _lock = new();
    private string? _requestedBy;

    /// <summary>Faux sans identifiants Warcraft Logs : le worker ne tourne pas.</summary>
    public bool Enabled { get; internal set; }

    /// <summary>L'exécution en cours, null sinon.</summary>
    public IngestionProgress? Current { get; private set; }

    public DateTimeOffset? CurrentStartedAtUtc { get; private set; }
    public bool CurrentForced { get; private set; }

    public RaidIngestionOutcome? Last { get; private set; }

    /// <summary>Prochaine exécution automatique prévue ; null tant que le worker ne l'a pas calculée.</summary>
    public DateTimeOffset? NextDueUtc { get; internal set; }

    /// <summary>Une demande attend d'être prise par le worker (ou rejoint l'exécution en cours).</summary>
    public string? PendingRequestBy
    {
        get { lock (_lock) { return _requestedBy; } }
    }

    /// <summary>Demande une exécution tout de suite. Faux si une exécution tourne déjà ou qu'une demande attend.</summary>
    public bool Request(string by)
    {
        lock (_lock)
        {
            if (!Enabled || Current is not null || _requestedBy is not null)
            {
                return false;
            }

            _requestedBy = by;
        }

        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
        return true;
    }

    /// <summary>Attend l'échéance ou une demande, au premier des deux.</summary>
    internal async Task WaitAsync(TimeSpan delay, TimeProvider time, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(delay);
        try
        {
            await _wake.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Échéance atteinte.
        }
    }

    /// <summary>Prend la demande en attente, s'il y en a une : l'exécution qui démarre est alors « forcée ».</summary>
    internal string? TakeRequest()
    {
        lock (_lock)
        {
            var by = _requestedBy;
            _requestedBy = null;
            return by;
        }
    }

    internal IngestionProgress Started(DateTimeOffset at, bool forced)
    {
        var progress = new IngestionProgress();
        lock (_lock)
        {
            Current = progress;
            CurrentStartedAtUtc = at;
            CurrentForced = forced;
        }
        return progress;
    }

    internal void Completed(DateTimeOffset at, bool succeeded, string message)
    {
        lock (_lock)
        {
            Last = new RaidIngestionOutcome(CurrentStartedAtUtc ?? at, at, CurrentForced, succeeded, message);
            Current = null;
            CurrentStartedAtUtc = null;
        }
    }
}
