using Microsoft.JSInterop;

namespace Noovio.Pulse.Web.Consent;

/// <summary>
/// Le choix du visiteur sur le bandeau de consentement, commun à tous les sites PulseMetrics (accueil, Alt, Front, Life,
/// Burst). Il couvre ce qui n'est pas indispensable au service : le compte Battle.net et le personnage dans les
/// statistiques d'usage lues par PulseAdmin, et les infobulles Wowhead (script tiers, qui dépose ses propres cookies).
/// Sans accord, rien de tout cela : les benchs sont enregistrés anonymes, Wowhead n'est pas chargé.
/// <para>
/// Le cookie est écrit par <c>consent.js</c>, sur le même domaine que la langue (<c>Localization:CookieDomain</c>) : un
/// choix fait sur un outil vaut pour tous. La connexion et la langue n'en dépendent pas (cookies indispensables).
/// </para>
/// </summary>
public static class VisitorConsent
{
    public const string CookieName = "pulse.consent";
    public const string Accepted = "accepted";
    public const string Refused = "refused";

    /// <summary>Script des infobulles Wowhead : chargé seulement après accord.</summary>
    public const string WowheadTooltips = "https://wow.zamimg.com/js/tooltips.js";

    /// <summary>Le choix porté par la requête : <c>true</c> accepté, <c>false</c> refusé, <c>null</c> pas encore choisi.</summary>
    public static bool? Read(HttpContext? http) => http?.Request.Cookies[CookieName] switch
    {
        Accepted => true,
        Refused => false,
        _ => null
    };

    /// <summary>Domaine du cookie de choix, le même que celui de la langue ; vide en développement (localhost).</summary>
    public static string? CookieDomain(IConfiguration configuration) =>
        configuration["Localization:CookieDomain"] is { Length: > 0 } domain ? domain : null;
}

/// <summary>
/// Lit le choix depuis une page interactive : dans un circuit, la requête d'origine n'est plus là, et le visiteur a pu
/// répondre au bandeau après l'ouverture de la page. On demande donc au navigateur. Tout échec vaut refus.
/// </summary>
public sealed class ConsentReader(IJSRuntime js)
{
    public async Task<bool> AgreedAsync()
    {
        try
        {
            return await js.InvokeAsync<bool>("pulseConsent.agreed");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            return false;
        }
    }
}
