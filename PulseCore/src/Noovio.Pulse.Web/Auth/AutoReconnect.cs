namespace Noovio.Pulse.Web.Auth;

/// <summary>
/// Reconnexion automatique : un visiteur déjà connecté une fois (cookie témoin) dont la session a expiré est renvoyé
/// vers Battle.net, qui le ramène aussitôt sans redemander l'accord. Un seul essai par visite évite toute boucle.
/// </summary>
public static class AutoReconnect
{
    public static string HintCookie(string appKey) => $"{appKey}.signedin";

    public static string AttemptCookie(string appKey) => $"{appKey}.reconnect";

    public static CookieOptions HintOptions(HttpRequest request) => new()
    {
        HttpOnly = true,
        Secure = request.IsHttps,
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
        Expires = DateTimeOffset.UtcNow.AddDays(365),
    };

    public static bool ShouldReconnect(string method, string path, bool authenticated, bool hasSignedInBefore, bool alreadyAttempted, bool acceptsHtml) =>
        HttpMethods.IsGet(method)
        && acceptsHtml
        && !authenticated
        && hasSignedInBefore
        && !alreadyAttempted
        && !IsTechnicalPath(path);

    private static bool IsTechnicalPath(string path) =>
        path.StartsWith("/compte", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/signin-", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/_", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/not-found", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Error", StringComparison.OrdinalIgnoreCase);
}
