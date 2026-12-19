namespace Noovio.Pulse.Domain;

/// <summary>
/// Contenu dont on lit la méta : les donjons Mythique+ (top Raider.io) ou le raid (top Warcraft Logs).
/// Les deux méta vivent côte à côte dans les mêmes tables ; la « saison » d'un snapshot raid commence par
/// <see cref="MetaModes.RaidPrefix"/> (« raid-46 », 46 étant la zone Warcraft Logs), ce qui évite toute migration.
/// </summary>
public enum MetaMode
{
    MythicPlus,
    Raid
}

public static class MetaModes
{
    public const string RaidPrefix = "raid-";

    /// <summary>Le mode d'un snapshot ou d'un profil, d'après sa saison.</summary>
    public static MetaMode Of(string season) =>
        season.StartsWith(RaidPrefix, StringComparison.Ordinal) ? MetaMode.Raid : MetaMode.MythicPlus;

    /// <summary>Clé de saison des snapshots raid d'une zone Warcraft Logs.</summary>
    public static string RaidSeason(int zoneId) => RaidPrefix + zoneId;

    /// <summary>« mplus » / « raid » : valeur du cookie et segment de l'adresse de bascule.</summary>
    public static string Slug(this MetaMode mode) => mode == MetaMode.Raid ? "raid" : "mplus";

    public static MetaMode? FromSlug(string? slug) => slug?.ToLowerInvariant() switch
    {
        "raid" => MetaMode.Raid,
        "mplus" => MetaMode.MythicPlus,
        _ => null
    };
}
