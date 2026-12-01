using Microsoft.AspNetCore.Components;

namespace Noovio.Pulse.Web.Consent;

public partial class ConsentBanner
{
    [Inject] private IConfiguration Configuration { get; set; } = default!;

    /// <summary>La requête de la page : le bandeau est toujours rendu côté serveur, hors interactivité.</summary>
    [CascadingParameter] private HttpContext? HttpContext { get; set; }

    private string? CookieDomain => VisitorConsent.CookieDomain(Configuration);

    /// <summary>Choix déjà fait : le bandeau reste dans la page, caché, pour que le pied de page puisse le rouvrir.</summary>
    private bool Answered => VisitorConsent.Read(HttpContext) is not null;
}
