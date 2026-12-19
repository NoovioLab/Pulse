using Microsoft.AspNetCore.Antiforgery;
using PulseAdmin.Auth;

namespace PulseAdmin.Ingestions;

public static class IngestionEndpoints
{
    public static IServiceCollection AddIngestions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<IngestionsOptions>(configuration.GetSection(IngestionsOptions.SectionName));
        services.AddHttpClient<ToolIngestionClient>(c => c.Timeout = TimeSpan.FromSeconds(10));
        return services;
    }

    /// <summary>
    /// Boutons de la page « Ingestions » : <c>POST /ingestions/{outil}/{mplus|raid}</c> (formulaire, jeton antiforgery),
    /// relayé à l'API admin de l'outil, puis retour sur la page avec le message de l'outil.
    /// </summary>
    public static IEndpointRouteBuilder MapIngestionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ingestions/{tool}/{mode}", async (string tool, string mode, HttpContext context, IAntiforgery antiforgery,
                ToolIngestionClient client, CancellationToken ct) =>
            {
                if (!await antiforgery.IsRequestValidAsync(context))
                {
                    return Results.BadRequest();
                }

                if (!client.Tools.Contains(tool) || mode is not ("mplus" or "raid"))
                {
                    return Results.NotFound();
                }

                var requester = context.User.Identity?.Name ?? "admin";
                var result = await client.RequestAsync(tool, mode == "raid", requester, ct);
                var notice = $"{Capitalized(tool)} · {(mode == "raid" ? "raid" : "Mythique+")} : {result.Message}";
                return Results.Redirect($"/ingestions?notice={Uri.EscapeDataString(notice)}&ok={(result.Accepted ? 1 : 0)}");
            })
            .RequireAuthorization(AdminAuthentication.Policy)
            .DisableAntiforgery(); // jeton vérifié dans le gestionnaire : une requête sans jeton reçoit un 400

        return app;
    }

    private static string Capitalized(string tool) => tool.Length == 0 ? tool : char.ToUpperInvariant(tool[0]) + tool[1..];
}
