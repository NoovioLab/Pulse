using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Application.Ingestion;
using Noovio.Pulse.Domain.Enums;
using Noovio.Pulse.Domain.Roles;

namespace Noovio.Pulse.Infrastructure.WarcraftLogs;

/// <summary>
/// Top raid d'un rôle : pour chaque spécialisation, le classement Mythique (DPS, ou HPS pour les soigneurs) des derniers
/// boss du palier, une page de 100 par boss, entrelacés rang par rang et dédoublonnés.
/// <para>
/// Budget : une requête par (spécialisation, boss), soit environ 2 × 40 par jour pour les trois outils. Chaque classement
/// lu est mis en cache (<see cref="WarcraftLogsOptions.RankingsCacheDuration"/>) et le palier une journée : un redémarrage
/// ne redépense rien. Le garde-fou de quota est dans <see cref="WarcraftLogsClient"/>.
/// </para>
/// </summary>
public sealed class WarcraftLogsLeaderboardSource(
    WarcraftLogsClient client,
    PulseRole role,
    IDistributedCache cache,
    IOptions<WarcraftLogsOptions> options,
    ILogger<WarcraftLogsLeaderboardSource> logger) : IRaidLeaderboardSource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Classes jouables, au format des slugs Warcraft Logs (« DeathKnight ») : suffixes des noms de <see cref="WowSpec"/>.</summary>
    private static readonly string[] ClassSlugs =
        ["DeathKnight", "DemonHunter", "Druid", "Evoker", "Hunter", "Mage", "Monk", "Paladin", "Priest", "Rogue", "Shaman", "Warlock", "Warrior"];

    private readonly WarcraftLogsOptions _options = options.Value;

    public bool IsConfigured => _options.IsConfigured;

    public async Task<RaidTier?> GetCurrentTierAsync(CancellationToken ct)
    {
        var key = $"wcl:tier:v1:{_options.ZoneId}:{_options.Difficulty}";
        if (await cache.GetStringAsync(key, ct) is { } cached)
        {
            return JsonSerializer.Deserialize<RaidTier>(cached, JsonOptions);
        }

        var zone = _options.ZoneId > 0 ? await GetZoneAsync(_options.ZoneId, ct) : await FindCurrentZoneAsync(ct);
        if (zone is null)
        {
            return null;
        }

        var tier = ToTier(zone.Value);
        if (tier is null)
        {
            return null;
        }

        await cache.SetStringAsync(key, JsonSerializer.Serialize(tier, JsonOptions),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1) }, ct);
        return tier;
    }

    public async Task<RaidLeaderboard> GetTopPlayersAsync(RaidTier tier, int perSpec, CancellationToken ct, IProgress<LeaderboardStep>? progress = null)
    {
        var metric = MetricFor(role);
        // Du dernier boss au premier : les derniers départagent le haut du classement.
        var encounters = tier.Encounters.Reverse().ToList();
        var players = new Dictionary<WowSpec, IReadOnlyList<LeaderboardPlayer>>();
        var used = new Dictionary<WowSpec, IReadOnlyList<string>>();
        var planned = role.Specs.Count * Math.Min(_options.EncountersPerSpec, encounters.Count);
        var done = 0;
        progress?.Report(new LeaderboardStep(0, planned));

        foreach (var info in role.Specs)
        {
            var lists = new List<IReadOnlyList<LeaderboardPlayer>>();
            var names = new List<string>();
            foreach (var encounter in encounters.Take(Math.Max(1, _options.MaxEncountersPerSpec)))
            {
                // Assez de boss lus, et assez de joueurs : on n'en lit pas plus.
                if (lists.Count >= _options.EncountersPerSpec && Interleave(lists).Count >= perSpec)
                {
                    break;
                }

                lists.Add(await GetRankingsAsync(tier, encounter, info.Spec, metric, ct));
                names.Add(encounter.Name);
                progress?.Report(new LeaderboardStep(Math.Min(++done, planned), planned));
            }

            players[info.Spec] = Interleave(lists).Take(perSpec).ToList();
            used[info.Spec] = names;
        }

        logger.LogInformation("Classement raid {Zone} ({Metric}) : {Counts}", tier.Name, metric,
            string.Join(", ", players.Select(kv => $"{kv.Key}={kv.Value.Count}")));
        return new RaidLeaderboard(metric, players, used);
    }

    /// <summary>« hps » pour les soigneurs, « dps » pour les autres (les tanks sont classés au DPS chez Warcraft Logs).</summary>
    internal static string MetricFor(PulseRole role) => role.RaiderIoRole == "healer" ? "hps" : "dps";

    /// <summary>« BeastMasteryHunter » → (« Hunter », « BeastMastery ») ; « BloodDeathKnight » → (« DeathKnight », « Blood »).</summary>
    internal static (string ClassName, string SpecName) Slugs(WowSpec spec)
    {
        var name = spec.ToString();
        var className = ClassSlugs.First(c => name.EndsWith(c, StringComparison.Ordinal));
        return (className, name[..^className.Length]);
    }

    /// <summary>
    /// Slug Blizzard d'un royaume d'après son nom affiché : « Confrérie du Thorium » → « confrerie-du-thorium »,
    /// « Kael'thas » → « kaelthas ». Null si le nom n'est pas en alphabet latin (royaumes russes : leur slug est une
    /// traduction anglaise qu'on ne peut pas déduire).
    /// </summary>
    internal static string? RealmSlug(string realm)
    {
        var builder = new StringBuilder();
        foreach (var c in realm.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’')
            {
                continue;
            }

            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (c is ' ' or '-')
            {
                if (builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }
            }
            else
            {
                return null;
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? null : slug;
    }

    /// <summary>Rang 1 de chaque boss, puis rang 2 de chaque boss… ; un joueur déjà vu garde sa première place.</summary>
    internal static List<LeaderboardPlayer> Interleave(IReadOnlyList<IReadOnlyList<LeaderboardPlayer>> lists)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<LeaderboardPlayer>();
        for (var rank = 0; lists.Any(l => rank < l.Count); rank++)
        {
            foreach (var list in lists.Where(l => rank < l.Count))
            {
                var p = list[rank];
                if (seen.Add($"{p.Region}/{p.RealmSlug}/{p.Name}"))
                {
                    merged.Add(p);
                }
            }
        }

        return merged;
    }

    private async Task<IReadOnlyList<LeaderboardPlayer>> GetRankingsAsync(RaidTier tier, RaidEncounter encounter, WowSpec spec, string metric, CancellationToken ct)
    {
        var key = $"wcl:rankings:v1:{tier.ZoneId}:{encounter.Id}:{tier.Difficulty}:{metric}:{spec}";
        if (await cache.GetStringAsync(key, ct) is { } cached)
        {
            return JsonSerializer.Deserialize<List<LeaderboardPlayer>>(cached, JsonOptions) ?? [];
        }

        var (className, specName) = Slugs(spec);
        List<LeaderboardPlayer> players;
        try
        {
            var data = await client.QueryAsync(
                "characterRankings",
                "worldData { encounter(id: $encounter) { characterRankings(difficulty: $difficulty, className: $className, specName: $specName, metric: $metric) } }",
                new { encounter = encounter.Id, difficulty = tier.Difficulty, className, specName, metric },
                "$encounter: Int!, $difficulty: Int!, $className: String!, $specName: String!, $metric: CharacterRankingMetricType!",
                ct);
            players = Parse(data, spec).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            // Un classement illisible : la spécialisation se contente des autres boss. Pas de cache, on retentera.
            logger.LogWarning(ex, "Classement Warcraft Logs {Encounter}/{Spec} ignoré", encounter.Name, spec);
            return [];
        }

        await cache.SetStringAsync(key, JsonSerializer.Serialize(players, JsonOptions),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = _options.RankingsCacheDuration }, ct);
        return players;
    }

    /// <summary>
    /// Lit le JSON de <c>characterRankings</c> : <c>{ rankings: [{ name, amount, server: { name, region } … }] }</c>.
    /// Les joueurs hors des régions Blizzard servies ou d'un royaume au slug indéductible sont écartés.
    /// </summary>
    internal IEnumerable<LeaderboardPlayer> Parse(JsonElement data, WowSpec spec)
    {
        if (!data.TryGetProperty("worldData", out var world)
            || !world.TryGetProperty("encounter", out var encounter) || encounter.ValueKind != JsonValueKind.Object
            || !encounter.TryGetProperty("characterRankings", out var rankings) || rankings.ValueKind != JsonValueKind.Object
            || !rankings.TryGetProperty("rankings", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var r in list.EnumerateArray())
        {
            if (Text(r, "name") is not { Length: > 0 } name
                || !r.TryGetProperty("server", out var server) || server.ValueKind != JsonValueKind.Object
                || Text(server, "region")?.ToLowerInvariant() is not { } region
                || !_options.Regions.Contains(region, StringComparer.OrdinalIgnoreCase)
                || (Text(server, "slug") ?? RealmSlug(Text(server, "name") ?? "")) is not { Length: > 0 } realm)
            {
                continue;
            }

            var amount = r.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : 0;
            yield return new LeaderboardPlayer(
                0,
                spec,
                name,
                region,
                realm,
                $"https://www.warcraftlogs.com/character/{region}/{realm}/{Uri.EscapeDataString(name.ToLowerInvariant())}",
                amount,
                0,
                null);
        }
    }

    /// <summary>La dernière extension, sa zone la plus récente qui a une difficulté Mythique et plusieurs boss.</summary>
    private async Task<JsonElement?> FindCurrentZoneAsync(CancellationToken ct)
    {
        var expansions = await client.QueryAsync("expansions", "worldData { expansions { id } }", null, null, ct);
        var latest = expansions.GetProperty("worldData").GetProperty("expansions").EnumerateArray()
            .Select(e => e.GetProperty("id").GetInt32())
            .DefaultIfEmpty(0)
            .Max();
        if (latest == 0)
        {
            return null;
        }

        var data = await client.QueryAsync(
            "zones",
            "worldData { zones(expansion_id: $expansion) { id name frozen difficulties { id name } encounters { id name } } }",
            new { expansion = latest },
            "$expansion: Int!",
            ct);

        return data.GetProperty("worldData").GetProperty("zones").EnumerateArray()
            .Where(z => z.GetProperty("difficulties").ValueKind == JsonValueKind.Array
                        && z.GetProperty("difficulties").EnumerateArray().Any(d => d.GetProperty("id").GetInt32() == _options.Difficulty)
                        && z.GetProperty("encounters").ValueKind == JsonValueKind.Array
                        && z.GetProperty("encounters").GetArrayLength() > 1)
            .OrderBy(z => z.GetProperty("frozen").GetBoolean())
            .ThenByDescending(z => z.GetProperty("id").GetInt32())
            .Select(z => (JsonElement?)z.Clone())
            .FirstOrDefault();
    }

    private async Task<JsonElement?> GetZoneAsync(int zoneId, CancellationToken ct)
    {
        var data = await client.QueryAsync(
            "zone",
            "worldData { zone(id: $zone) { id name frozen difficulties { id name } encounters { id name } } }",
            new { zone = zoneId },
            "$zone: Int!",
            ct);
        var zone = data.GetProperty("worldData").GetProperty("zone");
        return zone.ValueKind == JsonValueKind.Object ? zone.Clone() : null;
    }

    private RaidTier? ToTier(JsonElement zone)
    {
        var encounters = zone.GetProperty("encounters").EnumerateArray()
            .Select(e => new RaidEncounter(e.GetProperty("id").GetInt32(), Text(e, "name") ?? ""))
            .ToList();
        if (encounters.Count == 0)
        {
            return null;
        }

        var difficulty = zone.GetProperty("difficulties").EnumerateArray()
            .Where(d => d.GetProperty("id").GetInt32() == _options.Difficulty)
            .Select(d => Text(d, "name"))
            .FirstOrDefault() ?? "Mythic";
        return new RaidTier(zone.GetProperty("id").GetInt32(), Text(zone, "name") ?? "", _options.Difficulty, difficulty, encounters);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
