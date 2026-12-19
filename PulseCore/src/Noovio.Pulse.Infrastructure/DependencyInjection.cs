using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Noovio.Pulse.Application.Abstractions;
using Noovio.Pulse.Domain.Roles;
using Noovio.Pulse.Infrastructure.Blizzard;
using Noovio.Pulse.Infrastructure.Http;
using Noovio.Pulse.Infrastructure.KeystoneGuru;
using Noovio.Pulse.Infrastructure.Persistence;
using Noovio.Pulse.Infrastructure.RaiderIo;
using Noovio.Pulse.Infrastructure.WarcraftLogs;

namespace Noovio.Pulse.Infrastructure;

public static class DependencyInjection
{
    /// <typeparam name="TContext">Le DbContext de l'application : sa propre base, et ses migrations dans son assembly.</typeparam>
    public static IServiceCollection AddPulseInfrastructure<TContext>(this IServiceCollection services, IConfiguration configuration, PulseApp app)
        where TContext : PulseDbContext
    {
        services.Configure<BlizzardOptions>(configuration.GetSection(BlizzardOptions.SectionName));
        services.Configure<RaiderIoOptions>(configuration.GetSection(RaiderIoOptions.SectionName));
        services.Configure<KeystoneGuruOptions>(configuration.GetSection(KeystoneGuruOptions.SectionName));
        services.Configure<WarcraftLogsOptions>(configuration.GetSection(WarcraftLogsOptions.SectionName));

        var connectionString = configuration.GetConnectionString(app.Name);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"ConnectionStrings:{app.Name} n'est pas configurée pour PulseMetrics.");
        }

        services.AddDbContext<TContext>(o => o.UseNpgsql(connectionString));
        services.AddScoped<PulseDbContext>(sp => sp.GetRequiredService<TContext>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        if (configuration.GetConnectionString("Redis") is { Length: > 0 } redis)
        {
            services.AddStackExchangeRedisCache(o =>
            {
                o.Configuration = redis;
                o.InstanceName = $"{app.Key}:";
            });
        }
        else
        {
            // Sans Redis (développement), le cache reste local au processus.
            services.AddDistributedMemoryCache();
        }

        // TryAdd : l'hôte peut fournir des limiteurs communs à plusieurs applications du même processus (même client
        // Blizzard, même adresse IP), pour que leurs quotas s'additionnent au lieu de se multiplier.
        services.TryAddSingleton<BlizzardRateLimiter>();
        services.TryAddSingleton<RaiderIoRateLimiter>();
        // Quota horaire Warcraft Logs : un seul budget pour les trois outils (l'hôte partage celui du premier).
        services.TryAddSingleton<WarcraftLogsBudget>();
        // Suivi de l'ingestion raid, exposé par l'API admin (page « Ingestions » de PulseAdmin) : propre à chaque outil.
        services.AddSingleton<Hosting.RaidIngestionMonitor>();
        services.AddTransient<RateLimitingHandler<BlizzardRateLimiter>>();
        services.AddTransient<RateLimitingHandler<RaiderIoRateLimiter>>();
        services.AddSingleton<KeystoneGuruRateLimiter>();
        services.AddTransient<RateLimitingHandler<KeystoneGuruRateLimiter>>();

        services.AddHttpClient<BlizzardOAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<BlizzardClient>(c => c.Timeout = TimeSpan.FromSeconds(20))
            .AddHttpMessageHandler<RateLimitingHandler<BlizzardRateLimiter>>();
        services.AddHttpClient<RaiderIoClient>(c =>
            {
                c.BaseAddress = new Uri("https://raider.io/");
                c.Timeout = TimeSpan.FromSeconds(20);
                c.DefaultRequestHeaders.UserAgent.ParseAdd($"{app.Name}/1.0");
            })
            .AddHttpMessageHandler<RateLimitingHandler<RaiderIoRateLimiter>>();
        services.AddHttpClient<WarcraftLogsClient>(c =>
            {
                c.BaseAddress = new Uri("https://www.warcraftlogs.com/");
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.UserAgent.ParseAdd($"{app.Name}/1.0");
            });
        services.AddHttpClient<KeystoneGuruClient>(c =>
            {
                c.BaseAddress = new Uri("https://keystone.guru/");
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.UserAgent.ParseAdd($"{app.Name}/1.0");
            })
            .AddHttpMessageHandler<RateLimitingHandler<KeystoneGuruRateLimiter>>();

        services.AddScoped<IDungeonRouteSource>(sp => sp.GetRequiredService<KeystoneGuruClient>());
        services.AddScoped<IDungeonRouteStore, DungeonRouteStore>();
        services.AddScoped<IDungeonRouteQueries, DungeonRouteQueries>();
        services.AddScoped<ISeasonDungeonSource, RaiderIoLeaderboardSource>();
        services.AddScoped<ILeaderboardSource, RaiderIoLeaderboardSource>();
        services.AddScoped<IRaidLeaderboardSource, WarcraftLogsLeaderboardSource>();
        services.AddScoped<BlizzardCharacterSource>();
        services.AddScoped<ICharacterLoadoutSource>(sp => sp.GetRequiredService<BlizzardCharacterSource>());
        services.AddScoped<ICharacterDetailsSource>(sp => sp.GetRequiredService<BlizzardCharacterSource>());
        services.AddScoped<ICharacterExtrasSource>(sp => sp.GetRequiredService<BlizzardCharacterSource>());
        services.AddScoped<IAccountCharactersSource, BlizzardAccountSource>();
        services.AddScoped<ICharacterSearchSource, BlizzardCharacterSearch>();
        services.AddScoped<IAccountStore, AccountStore>();
        services.AddScoped<ISharedAnalysisStore, SharedAnalysisStore>();
        services.AddScoped<IIngestionRequestStore, IngestionRequestStore>();
        services.AddScoped<IIngestionRunStore, IngestionRunStore>();
        services.AddScoped<IMediaSource, BlizzardMediaSource>();
        services.AddScoped<ITalentTreeSource, BlizzardTalentTreeSource>();
        services.AddScoped<IEncounterJournalSource, BlizzardJournalSource>();
        services.AddScoped<IMetaStore, MetaStore>();
        services.AddScoped<ISpecMetaQueries, SpecMetaQueries>();
        return services;
    }

    /// <summary>
    /// Au démarrage du site et du worker : détecte les migrations pas encore jouées et les applique
    /// (la base est créée si elle n'existe pas). Sans effet si la base est à jour.
    /// Le site et le worker redémarrent ensemble à chaque déploiement : si l'autre processus applique
    /// les mêmes migrations au même instant, l'échec (« relation already exists ») est attendu ;
    /// on patiente puis on revérifie, au lieu de faire tomber le service.
    /// </summary>
    public static async Task MigratePulseDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        const int attempts = 4;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>().Database;
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Noovio.Pulse.Migrations");

        var connectionString = new NpgsqlConnectionStringBuilder(db.GetConnectionString());
        var schema = connectionString.SearchPath?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(schema))
        {
            var connection = db.GetDbConnection();
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE SCHEMA IF NOT EXISTS \"" + schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            await command.ExecuteNonQueryAsync(ct);
            await connection.CloseAsync();
        }

        for (var attempt = 1; ; attempt++)
        {
            var pending = (await db.GetPendingMigrationsAsync(ct)).ToList();
            if (pending.Count == 0)
            {
                logger.LogInformation("Base de données à jour");
                return;
            }

            try
            {
                logger.LogInformation("{Count} migration(s) à appliquer : {Migrations}", pending.Count, string.Join(", ", pending));
                await db.MigrateAsync(ct);
                logger.LogInformation("Migrations appliquées");
                return;
            }
            catch (System.Data.Common.DbException ex) when (attempt < attempts)
            {
                logger.LogWarning(ex, "Migration en échec (essai {Attempt}/{Attempts}), sans doute appliquée en parallèle par l'autre service : nouvelle vérification dans 5 s", attempt, attempts);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }
}
