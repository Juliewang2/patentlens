using PatentLens.Api.Data;
using PatentLens.Api.Search;
using PatentLens.Api.Security;

namespace PatentLens.Api;

public sealed record IngestRequest(
    string Kind, string Reference, string Title, string Owner,
    DateOnly? FiledOn, string? Status, string[]? Classes, string Body);

/// <summary>Plain REST endpoints next to MCP, for ingestion and for clients that are not LLM agents.</summary>
public static class RestApi
{
    public static void MapRestApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/search", async (HttpContext http, Db db, HybridSearch search,
            string q, int? k, string? kind, string? mode, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q)) return Results.BadRequest(new { error = "q is required" });
            if (kind is not null && !Ingestor.Kinds.Contains(kind)) return Results.BadRequest(new { error = "unknown kind" });
            var searchMode = Enum.TryParse<SearchMode>(mode, ignoreCase: true, out var m) ? m : SearchMode.Hybrid;
            var hits = await db.InTenantAsync(http.Tenant(),
                (c, tx) => search.SearchAsync(c, tx, q, Math.Clamp(k ?? 5, 1, 50), kind, searchMode, ct), ct);
            return Results.Ok(hits.Select(h => new
            {
                h.Reference, h.Kind, h.Title, h.Score,
                snippet = InjectionDetector.Sanitize(h.Snippet),
                flagged = InjectionDetector.Scan(h.Snippet).Flagged,
            }));
        });

        api.MapPost("/documents", async (HttpContext http, Db db, Ingestor ingestor, IngestRequest req, CancellationToken ct) =>
        {
            if (!Ingestor.Kinds.Contains(req.Kind)) return Results.BadRequest(new { error = "unknown kind" });
            if (string.IsNullOrWhiteSpace(req.Reference) || string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Body))
                return Results.BadRequest(new { error = "reference, title and body are required" });

            var doc = new NewDocument(req.Kind, req.Reference.Trim(), req.Title.Trim(), req.Owner ?? "",
                req.FiledOn, req.Status ?? "pending", req.Classes ?? [], req.Body);
            var id = await db.InTenantAsync(http.Tenant(), (c, tx) => ingestor.IngestAsync(c, tx, http.Tenant(), doc, ct), ct);
            return Results.Created($"/api/documents/{Uri.EscapeDataString(doc.Reference)}", new { id, doc.Reference });
        });
    }
}
