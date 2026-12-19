using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Domain;
using Noovio.Pulse.Domain.Roles;
using Noovio.Pulse.Domain.Entities;
using Noovio.Pulse.Domain.Enums;

namespace Noovio.Pulse.Infrastructure.Persistence;

public sealed class MetaStore(PulseDbContext db) : IMetaStore
{
    public async Task ReplaceAsync(string season, WowSpec spec, IReadOnlyList<PlayerProfile> profiles, SpecMetaSnapshot snapshot, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await db.PlayerProfiles.Where(p => p.Season == season && p.Spec == spec).ExecuteDeleteAsync(ct);
        await db.SpecMetas.Where(m => m.Season == season && m.Spec == spec).ExecuteDeleteAsync(ct);

        db.PlayerProfiles.AddRange(profiles);
        db.SpecMetas.Add(ToEntity(snapshot));

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    public async Task<IReadOnlyList<PlayerProfile>> GetProfilesAsync(string season, WowSpec spec, CancellationToken ct) =>
        await db.PlayerProfiles.AsNoTracking()
            .Where(p => p.Season == season && p.Spec == spec)
            .OrderBy(p => p.Rank)
            .ToListAsync(ct);

    public async Task ReplaceSnapshotAsync(SpecMetaSnapshot snapshot, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.SpecMetas.Where(m => m.Season == snapshot.Season && m.Spec == snapshot.Spec).ExecuteDeleteAsync(ct);
        db.SpecMetas.Add(ToEntity(snapshot));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static SpecMeta ToEntity(SpecMetaSnapshot snapshot) => new()
    {
        Season = snapshot.Season,
        Spec = snapshot.Spec,
        ComputedAtUtc = snapshot.ComputedAtUtc,
        SampleSize = snapshot.SampleSize,
        Snapshot = snapshot
    };
}

/// <summary>
/// Lecture des snapshots par le site. Ils ne changent qu'à chaque ingestion (6 h) :
/// quelques minutes de cache mémoire évitent de relire le jsonb à chaque circuit Blazor.
/// </summary>
public sealed class SpecMetaQueries(PulseDbContext db, IMemoryCache cache, PulseRole role) : ISpecMetaQueries
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan EmptyCacheDuration = TimeSpan.FromSeconds(30);

    public async Task<SpecMetaSnapshot?> GetLatestAsync(WowSpec spec, MetaMode mode, CancellationToken ct = default) =>
        await cache.GetOrCreateAsync($"spec-meta:{mode}:{spec}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheDuration;
            var metas = db.SpecMetas.AsNoTracking().Where(m => m.Spec == spec);
            // Les snapshots raid portent une saison « raid-{zone} » : le préfixe sépare les deux méta.
            metas = mode == MetaMode.Raid
                ? metas.Where(m => m.Season.StartsWith(MetaModes.RaidPrefix))
                : metas.Where(m => !m.Season.StartsWith(MetaModes.RaidPrefix));
            var snapshot = await metas
                .OrderByDescending(m => m.ComputedAtUtc)
                .Select(m => m.Snapshot)
                .FirstOrDefaultAsync(ct);
            // Pas encore de méta (premier calcul en cours) : on relit vite pour l'afficher dès qu'elle arrive.
            if (snapshot is null)
            {
                entry.AbsoluteExpirationRelativeToNow = EmptyCacheDuration;
            }

            return snapshot;
        });

    public async Task<IReadOnlyList<SpecMetaSummary>> GetSummariesAsync(MetaMode mode, CancellationToken ct = default)
    {
        var summaries = new List<SpecMetaSummary>();
        foreach (var info in role.Specs)
        {
            if (await GetLatestAsync(info.Spec, mode, ct) is { } s)
            {
                var hero = s.HeroTrees.FirstOrDefault()?.Name;
                var heroIcon = s.TalentTree?.Sections.FirstOrDefault(x => x.Tree == TalentTree.Hero && x.Name == hero)?.IconUrl;
                summaries.Add(new SpecMetaSummary(s.Spec, s.Season, s.ComputedAtUtc, s.SampleSize, s.MedianItemLevel, s.MedianKeyLevel, hero, heroIcon));
            }
        }

        return summaries;
    }
}
