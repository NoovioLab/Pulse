using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Application.Ingestion;
using Noovio.Pulse.Domain.Enums;

namespace Noovio.Pulse.Tests;

public class ExcludedCharactersTests
{
    private static LeaderboardPlayer Player(string region, string realm, string name) =>
        new(1, default(WowSpec), name, region, realm, null, 0, 0, null);

    [Fact]
    public void A_player_who_objected_is_matched_by_region_realm_and_name_whatever_the_case()
    {
        var options = new IngestionOptions { ExcludedCharacters = ["eu/hyjal/Pyromane"] };

        Assert.True(options.IsExcluded(Player("eu", "hyjal", "Pyromane")));
        Assert.True(options.IsExcluded(Player("EU", "Hyjal", "pyromane")));
        Assert.False(options.IsExcluded(Player("us", "hyjal", "Pyromane")));
        Assert.False(options.IsExcluded(Player("eu", "elune", "Pyromane")));
        Assert.False(new IngestionOptions().IsExcluded(Player("eu", "hyjal", "Pyromane")));
    }
}
