using Noovio.Pulse.Web.Auth;

namespace Noovio.Pulse.Tests;

public class AutoReconnectTests
{
    private static bool Should(string method = "GET", string path = "/", bool authenticated = false, bool hint = true, bool attempted = false, bool html = true) =>
        AutoReconnect.ShouldReconnect(method, path, authenticated, hint, attempted, html);

    [Fact]
    public void ReconnectsAReturningVisitorWhoseSessionExpired() => Assert.True(Should());

    [Fact]
    public void ReconnectsOnAProtectedPage() => Assert.True(Should(path: "/personnage/x"));

    [Fact]
    public void DoesNothingWhenAlreadySignedIn() => Assert.False(Should(authenticated: true));

    [Fact]
    public void DoesNothingForAVisitorWhoNeverSignedIn() => Assert.False(Should(hint: false));

    [Fact]
    public void DoesNotLoopAfterAnAttempt() => Assert.False(Should(attempted: true));

    [Theory]
    [InlineData("/compte/connexion")]
    [InlineData("/compte/deconnexion")]
    [InlineData("/signin-battlenet")]
    [InlineData("/api/specs")]
    [InlineData("/_blazor")]
    [InlineData("/_framework/blazor.web.js")]
    [InlineData("/not-found")]
    public void SkipsTechnicalPaths(string path) => Assert.False(Should(path: path));

    [Fact]
    public void SkipsNonGetRequests() => Assert.False(Should(method: "POST"));

    [Fact]
    public void SkipsRequestsThatDoNotAcceptHtml() => Assert.False(Should(html: false));
}
