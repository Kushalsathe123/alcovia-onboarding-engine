using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Alcovia.Infrastructure.Data;

public static class Database
{
    /// <summary>
    /// Database:Provider = "Sqlite" (default) or "Postgres". ConnectionStrings:Default holds the connection.
    /// Switching to Postgres is a config change; see README "Moving to Postgres".
    /// </summary>
    public static IServiceCollection AddAppDatabase(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"] ?? "Sqlite";
        var cs = config.GetConnectionString("Default") ?? "Data Source=alcovia.db";

        services.AddDbContext<AppDbContext>(o =>
        {
            if (IsPostgres(provider)) o.UseNpgsql(cs);
            else o.UseSqlite(cs);
        });
        return services;
    }

    public static bool IsPostgres(string? provider) =>
        string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, "PostgreSQL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Applies EF migrations when the project has them; otherwise creates the schema from the model.
    /// v1 ships without migrations so the same code creates either database. Add migrations per provider
    /// before the first production deploy (README).
    /// </summary>
    public static async Task InitializeAsync(AppDbContext db)
    {
        if (db.Database.IsSqlite())
        {
            // WAL lets the API read while a worker writes; busy_timeout makes writers wait instead of failing.
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000;");
        }

        if (db.Database.GetMigrations().Any()) await db.Database.MigrateAsync();
        else await db.Database.EnsureCreatedAsync();
    }

    /// <summary>True when a save failed only because a UNIQUE constraint caught a duplicate.</summary>
    public static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException switch
    {
        SqliteException s => s.SqliteErrorCode == 19 && s.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase),
        PostgresException p => p.SqlState == PostgresErrorCodes.UniqueViolation,
        _ => false
    };
}
