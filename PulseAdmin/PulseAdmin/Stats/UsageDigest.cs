namespace PulseAdmin.Stats;

/// <summary>Les colonnes d'un bench dont le résumé a besoin : la requête ne lit pas le reste de la ligne.</summary>
public sealed record DigestRow(DateTimeOffset OccurredAtUtc, string App, string Source, long? BattleNetId, string Region, string RealmName, string CharacterName, bool Anonymous = false);

/// <summary>
/// Un utilisateur de la période, une seule fois : par compte Battle.net, ou par personnage pour un import de l'addon
/// ou d'une recherche faite sans être connecté. Le nom est celui du dernier personnage benché.
/// <see cref="Sources"/> dit d'où viennent ses benchs (<c>BattleNet</c>, <c>Addon</c>, <c>Search</c>) :
/// un compte absent ne veut pas dire « addon », une recherche n'en a pas non plus.
/// </summary>
public sealed record DigestPerson(
    string Name,
    string Realm,
    long? BattleNetId,
    int Benches,
    IReadOnlyList<string> Apps,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> Characters,
    DateTimeOffset LastSeenUtc);

public sealed record DigestApp(string App, int Benches);

/// <summary>
/// Le résumé d'une période, sans filtre : le bandeau « Aujourd'hui » du tableau de bord, les notifications
/// et le bot Discord lisent les mêmes chiffres. Les benchs anonymes (lancés sans l'accord du visiteur) comptent dans
/// <see cref="Benches"/> et les applications, pas dans les personnes ni les personnages : rien ne permet de les rattacher.
/// </summary>
public sealed record UsageDigest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int Benches,
    int Characters,
    IReadOnlyList<DigestApp> Apps,
    IReadOnlyList<DigestPerson> People,
    DateTimeOffset? LastBenchUtc,
    int AnonymousBenches = 0)
{
    public int Users => People.Count;

    public static UsageDigest Build(IEnumerable<DigestRow> rows, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var events = rows.OrderBy(r => r.OccurredAtUtc).ToList();
        var named = events.Where(r => !r.Anonymous).ToList();

        var people = named
            .GroupBy(r => r.BattleNetId is { } id ? $"bnet:{id}" : $"perso:{r.Region}/{r.RealmName}/{r.CharacterName}".ToLowerInvariant())
            .Select(g =>
            {
                var last = g.Last();
                return new DigestPerson(
                    last.CharacterName,
                    last.RealmName,
                    last.BattleNetId,
                    g.Count(),
                    g.Select(r => r.App).Distinct().Order(StringComparer.Ordinal).ToList(),
                    g.Select(r => r.Source).Distinct().Order(StringComparer.Ordinal).ToList(),
                    g.Select(r => r.CharacterName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    last.OccurredAtUtc);
            })
            .OrderByDescending(p => p.Benches)
            .ThenByDescending(p => p.LastSeenUtc)
            .ToList();

        return new UsageDigest(
            fromUtc,
            toUtc,
            events.Count,
            named.Select(r => (r.Region, r.RealmName, r.CharacterName.ToLowerInvariant())).Distinct().Count(),
            events.GroupBy(r => r.App).Select(g => new DigestApp(g.Key, g.Count())).OrderByDescending(a => a.Benches).ToList(),
            people,
            events.Count == 0 ? null : events[^1].OccurredAtUtc,
            events.Count - named.Count);
    }

    /// <summary>
    /// « Alice, Bob, Carl +2 » : les noms les plus actifs d'abord, coupés pour tenir dans une notification ;
    /// puis les benchs anonymes, qui n'ont pas de nom (« Alice +2 · 3 anonymes »).
    /// </summary>
    public string Names(int max)
    {
        var shown = People.Take(max).Select(p => p.Name);
        var rest = People.Count - max;
        var names = string.Join(", ", shown) + (rest > 0 ? $" +{rest}" : "");
        if (AnonymousBenches == 0)
        {
            return names;
        }

        var anonymous = AnonymousBenches == 1 ? "1 anonyme" : $"{AnonymousBenches} anonymes";
        return names.Length == 0 ? anonymous : $"{names} · {anonymous}";
    }
}
