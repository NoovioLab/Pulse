using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Domain;
using Noovio.Pulse.Domain.Enums;
using Noovio.Pulse.Domain.Roles;
using Noovio.Pulse.Infrastructure.WarcraftLogs;

namespace Noovio.Pulse.Tests;

public class WarcraftLogsTests
{
    private static LeaderboardPlayer Player(string name, string realm = "hyjal") =>
        new(0, WowSpec.FireMage, name, "eu", realm, null, 0, 0, null);

    [Fact]
    public void Every_tracked_spec_maps_to_a_warcraft_logs_class_and_spec_slug()
    {
        foreach (var spec in Enum.GetValues<WowSpec>())
        {
            var (className, specName) = WarcraftLogsLeaderboardSource.Slugs(spec);
            Assert.False(string.IsNullOrEmpty(specName), spec.ToString());
            Assert.Equal(spec.ToString(), specName + className);
        }

        Assert.Equal(("DeathKnight", "Blood"), WarcraftLogsLeaderboardSource.Slugs(WowSpec.BloodDeathKnight));
        Assert.Equal(("Hunter", "BeastMastery"), WarcraftLogsLeaderboardSource.Slugs(WowSpec.BeastMasteryHunter));
        Assert.Equal(("DemonHunter", "Devourer"), WarcraftLogsLeaderboardSource.Slugs(WowSpec.DevourerDemonHunter));
    }

    [Theory]
    [InlineData("Hyjal", "hyjal")]
    [InlineData("Confrérie du Thorium", "confrerie-du-thorium")]
    [InlineData("Kael'thas", "kaelthas")]
    [InlineData("Aerie Peak", "aerie-peak")]
    [InlineData("Azjol-Nerub", "azjol-nerub")]
    [InlineData("Ревущий фьорд", null)]
    public void A_realm_name_becomes_its_blizzard_slug(string realm, string? slug) =>
        Assert.Equal(slug, WarcraftLogsLeaderboardSource.RealmSlug(realm));

    [Fact]
    public void Boss_rankings_are_interleaved_rank_by_rank_and_a_player_keeps_his_first_place()
    {
        IReadOnlyList<LeaderboardPlayer> last = [Player("A"), Player("B"), Player("C")];
        IReadOnlyList<LeaderboardPlayer> previous = [Player("B"), Player("D")];

        var merged = WarcraftLogsLeaderboardSource.Interleave([last, previous]);

        Assert.Equal(["A", "B", "D", "C"], merged.Select(p => p.Name));
    }

    [Fact]
    public void Rankings_outside_served_regions_or_with_an_unknown_realm_slug_are_skipped()
    {
        var source = new WarcraftLogsLeaderboardSource(null!, PulseRoles.Damage, null!,
            Options.Create(new WarcraftLogsOptions()), NullLogger<WarcraftLogsLeaderboardSource>.Instance);
        using var json = JsonDocument.Parse("""
            { "worldData": { "encounter": { "characterRankings": { "page": 1, "rankings": [
                { "name": "Pyromane", "amount": 1234567.8, "server": { "name": "Confrérie du Thorium", "region": "EU" } },
                { "name": "Ivan", "amount": 1200000, "server": { "name": "Ревущий фьорд", "region": "EU" } },
                { "name": "Li", "amount": 1100000, "server": { "name": "Some Realm", "region": "CN" } },
                { "name": "Bob", "amount": 1000000, "server": { "name": "Area 52", "region": "US", "slug": "area-52" } }
            ] } } } }
            """);

        var players = source.Parse(json.RootElement, WowSpec.FireMage).ToList();

        Assert.Equal(["Pyromane", "Bob"], players.Select(p => p.Name));
        Assert.Equal(("eu", "confrerie-du-thorium", 1234567.8), (players[0].Region, players[0].RealmSlug, players[0].BestRunScore));
        Assert.Equal("https://www.warcraftlogs.com/character/us/area-52/bob", players[1].ProfileUrl);
        Assert.All(players, p => Assert.Equal(0, p.BestKeyLevel));
    }

    [Fact]
    public void Healers_are_ranked_on_healing_and_the_others_on_damage()
    {
        Assert.Equal("hps", WarcraftLogsLeaderboardSource.MetricFor(PulseRoles.Healer));
        Assert.Equal("dps", WarcraftLogsLeaderboardSource.MetricFor(PulseRoles.Tank));
        Assert.Equal("dps", WarcraftLogsLeaderboardSource.MetricFor(PulseRoles.Damage));
    }

    [Fact]
    public void The_budget_waits_for_the_hourly_reset_once_the_allowed_share_of_database_points_is_spent()
    {
        var time = new FixedTime(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
        var budget = new WarcraftLogsBudget(Options.Create(new WarcraftLogsOptions { MaxHourlyShare = 0.5 }), time, NullLogger<WarcraftLogsBudget>.Instance);

        // 1000 pts et 250 pts Database par heure : la moitié autorisée, 500 et 125.
        Record(budget, spent: 100, databaseSpent: 100, resetIn: 1200, kind: "characterRankings", cost: 3, databaseCost: 2);

        // 100 + 3 et 100 + 2 : le coût de la requête est ajouté à la dépense rendue, par prudence.
        Assert.Equal(TimeSpan.Zero, budget.WaitFor(budget.CostOf("characterRankings")));
        Assert.Equal(102, budget.Usage!.DatabasePointsSpentThisHour);

        // 102 + 25 (coût pessimiste d'une sorte de requête jamais vue) > 125 : on attend la remise à zéro, plus une marge.
        var wait = budget.WaitFor(budget.CostOf("zones"));
        Assert.Equal(TimeSpan.FromSeconds(1200 + 15), wait);
    }

    [Fact]
    public void A_request_that_could_never_fit_in_the_allowed_share_is_refused()
    {
        var time = new FixedTime(DateTimeOffset.UnixEpoch);
        var budget = new WarcraftLogsBudget(Options.Create(new WarcraftLogsOptions { MaxHourlyShare = 0.08 }), time, NullLogger<WarcraftLogsBudget>.Instance);
        Record(budget, spent: 0, databaseSpent: 0, resetIn: 3600, kind: null, cost: 0, databaseCost: 0);

        // 25 pts Database supposés > 8 % de 250 (20).
        Assert.Throws<InvalidOperationException>(() => budget.WaitFor(budget.CostOf("characterRankings")));
    }

    [Fact]
    public void Raid_snapshots_are_told_apart_by_their_season()
    {
        Assert.Equal("raid-46", MetaModes.RaidSeason(46));
        Assert.Equal(MetaMode.Raid, MetaModes.Of("raid-46"));
        Assert.Equal(MetaMode.MythicPlus, MetaModes.Of("season-mn-1"));
        Assert.Equal(MetaMode.Raid, MetaModes.FromSlug("RAID"));
        Assert.Null(MetaModes.FromSlug("pvp"));
    }

    private static void Record(WarcraftLogsBudget budget, double spent, double databaseSpent, int resetIn, string? kind, double cost, double databaseCost)
    {
        using var json = JsonDocument.Parse($$"""
            { "limitPerHour": 1000, "pointsSpentThisHour": {{spent}}, "pointsResetIn": {{resetIn}},
              "databaseLimitPerHour": 250, "databasePointsSpentThisHour": {{databaseSpent}},
              "currentRequest": { "total": {{cost}}, "application": {{cost}}, "user": 0, "database": {{databaseCost}} } }
            """);
        budget.Record(json.RootElement, kind);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
