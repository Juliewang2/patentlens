using System.Security.Cryptography;
using System.Text;

namespace PatentLens.Api.Security;

/// <summary>
/// Maps API keys to tenants. Configured as "key1=tenant1;key2=tenant2" (Auth:ApiKeys),
/// which in Kubernetes comes from a Secret. Keys are compared in constant time.
/// </summary>
public sealed class ApiKeyStore
{
    private readonly List<(byte[] Key, string Tenant)> _entries;

    public ApiKeyStore(string? spec)
    {
        _entries = (spec ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
            .Select(p => (Encoding.UTF8.GetBytes(p[0]), p[1]))
            .ToList();
    }

    public int Count => _entries.Count;

    public string? ResolveTenant(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var given = Encoding.UTF8.GetBytes(key);
        string? tenant = null;
        foreach (var (k, t) in _entries)
            if (CryptographicOperations.FixedTimeEquals(k, given)) tenant = t;
        return tenant;
    }
}

public static class TenantContext
{
    private const string ItemKey = "patentlens.tenant";

    public static string Tenant(this HttpContext http) =>
        http.Items[ItemKey] as string ?? throw new InvalidOperationException("No tenant on this request.");

    /// <summary>Requires a valid key on /api and /mcp; health endpoints stay open for Kubernetes probes.</summary>
    public static IApplicationBuilder UseTenantAuth(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            var path = http.Request.Path;
            if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/mcp"))
            {
                await next(http);
                return;
            }

            var header = http.Request.Headers.Authorization.ToString();
            var key = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header["Bearer ".Length..].Trim()
                : http.Request.Headers["X-Api-Key"].ToString();

            var tenant = http.RequestServices.GetRequiredService<ApiKeyStore>().ResolveTenant(key);
            if (tenant is null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                http.Response.Headers.WWWAuthenticate = "Bearer";
                await http.Response.WriteAsJsonAsync(new { error = "missing or invalid API key" });
                return;
            }

            http.Items[ItemKey] = tenant;
            await next(http);
        });
}
