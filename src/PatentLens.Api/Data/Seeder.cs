using System.Text.Json;

namespace PatentLens.Api.Data;

public sealed record SeedDocument(
    string Tenant, string Kind, string Reference, string Title, string Owner,
    DateOnly? FiledOn, string Status, string[] Classes, string Body);

/// <summary>Loads seed/documents.json (fictional data) when the database is empty.</summary>
public sealed class Seeder(Ingestor ingestor, ILogger<Seeder> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task SeedAsync(Db adminDb, string path, CancellationToken ct = default)
    {
        var docs = JsonSerializer.Deserialize<List<SeedDocument>>(await File.ReadAllTextAsync(path, ct), Json)
                   ?? [];
        foreach (var group in docs.GroupBy(d => d.Tenant))
        {
            var count = await adminDb.InTenantAsync(group.Key, async (conn, tx) =>
            {
                foreach (var d in group)
                {
                    await ingestor.IngestAsync(conn, tx, d.Tenant,
                        new NewDocument(d.Kind, d.Reference, d.Title, d.Owner, d.FiledOn, d.Status, d.Classes, d.Body),
                        ct);
                }
                return group.Count();
            }, ct);
            log.LogInformation("Seeded {Count} documents for tenant {Tenant}.", count, group.Key);
        }
    }
}
