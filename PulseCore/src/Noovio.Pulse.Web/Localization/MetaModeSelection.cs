using Noovio.Pulse.Domain;

namespace Noovio.Pulse.Web.Localization;

/// <summary>
/// Méta affichée : Mythique+ (Raider.io, par défaut) ou raid (Warcraft Logs). Comme la langue, le choix est un cookie
/// posé par <c>GET /mode/{mplus|raid}?returnUrl=</c>, sur le domaine commun aux outils : un choix fait sur Front vaut
/// pour Life et Burst. Une préférence d'affichage : pas de consentement requis.
/// </summary>
public static class MetaModeSelection
{
    public const string CookieName = "pulse.mode";

    /// <summary>Le mode porté par la requête (cookie), Mythique+ par défaut.</summary>
    public static MetaMode Read(HttpContext? http) =>
        MetaModes.FromSlug(http?.Request.Cookies[CookieName]) ?? MetaMode.MythicPlus;

    public static IEndpointRouteBuilder MapMetaModeEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/mode/{mode}", (string mode, string? returnUrl, HttpContext http, IConfiguration configuration) =>
        {
            if (MetaModes.FromSlug(mode) is not { } chosen)
            {
                return Results.NotFound();
            }

            http.Response.Cookies.Append(CookieName, chosen.Slug(), new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                Domain = configuration["Localization:CookieDomain"] is { Length: > 0 } domain ? domain : null,
                Path = "/",
                IsEssential = true,
                SameSite = SameSiteMode.Lax,
                Secure = http.Request.IsHttps
            });

            return Results.LocalRedirect(http.Request.PathBase.Add(new PathString(PulseLocalization.SafeReturnUrl(returnUrl))));
        });

        return app;
    }

    /// <summary>L'adresse de bascule vers <paramref name="mode"/> depuis la page <paramref name="relativeUrl"/> (sans « / » initial).</summary>
    public static string SwitchUrl(MetaMode mode, string relativeUrl) =>
        $"mode/{mode.Slug()}?returnUrl={Uri.EscapeDataString("/" + relativeUrl.TrimStart('/'))}";
}

/// <summary>
/// Le mode du visiteur, pour les composants : lu dans le cookie de la requête, celle de la page (prérendu, rendu statique)
/// ou celle qui ouvre le circuit Blazor (le navigateur y joint aussi ses cookies). Un changement recharge la page.
/// </summary>
public sealed class MetaModeState(IHttpContextAccessor http)
{
    private MetaMode? _mode;

    public MetaMode Mode => _mode ??= MetaModeSelection.Read(http.HttpContext);

    public bool IsRaid => Mode == MetaMode.Raid;
}
