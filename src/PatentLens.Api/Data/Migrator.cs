using System.Reflection;
using Npgsql;

namespace PatentLens.Api.Data;

/// <summary>Applies schema.sql with the admin connection. Runs as a Kubernetes init container.</summary>
public sealed class Migrator(IConfiguration config, ILogger<Migrator> log)
{
    public async Task RunAsync(CancellationToken ct = default)
    {
        var adminCs = config.GetConnectionString("Admin")
            ?? throw new InvalidOperationException("ConnectionStrings:Admin is not set.");
        var appUser = config["Database:AppUser"] ?? "patentlens_app";
        var appPassword = config["Database:AppPassword"]
            ?? throw new InvalidOperationException("Database:AppPassword is not set.");
        var dims = config.GetValue("Embedding:Dimensions", 384);

        var sql = Render(LoadSchema(), appUser, appPassword, dims);

        await using var ds = NpgsqlDataSource.Create(adminCs);
        // Retry: in Kubernetes the database pod may still be starting.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var cmd = ds.CreateCommand(sql);
                await cmd.ExecuteNonQueryAsync(ct);
                break;
            }
            catch (NpgsqlException ex) when (attempt < 10 && ex.IsTransient)
            {
                log.LogWarning("Database not ready (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
        log.LogInformation("Schema applied (embedding dimensions: {Dims}).", dims);
    }

    internal static string Render(string template, string appUser, string appPassword, int dims) =>
        template
            .Replace("{{APP_USER}}", QuoteLiteral(appUser))
            .Replace("{{APP_PASSWORD}}", QuoteLiteral(appPassword))
            .Replace("{{DIMS}}", dims.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>SQL string literal; the values end up in format('%I' / '%L') inside the script.</summary>
    internal static string QuoteLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    private static string LoadSchema()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("schema.sql", StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
