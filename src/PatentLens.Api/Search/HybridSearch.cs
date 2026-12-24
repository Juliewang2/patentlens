using Npgsql;
using NpgsqlTypes;

namespace PatentLens.Api.Search;

public enum SearchMode { Hybrid, Vector, Text }

public sealed record SearchHit(
    Guid DocumentId, string Reference, string Kind, string Title, string Snippet, double Score);

/// <summary>
/// Hybrid retrieval: pgvector cosine search (HNSW) + PostgreSQL full-text search (GIN),
/// merged with Reciprocal Rank Fusion, then collapsed to the best chunk per document.
/// Tenant filtering is not in these queries: row-level security does it.
/// </summary>
public sealed class HybridSearch(IEmbedder embedder, int candidates = 20)
{
    private sealed record Candidate(long ChunkId, Guid DocumentId, string Reference, string Kind, string Title, string Content);

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string query, int k,
        string? kind = null, SearchMode mode = SearchMode.Hybrid, CancellationToken ct = default)
    {
        var rankings = new List<IReadOnlyList<long>>();
        var byId = new Dictionary<long, Candidate>();

        if (mode is SearchMode.Hybrid or SearchMode.Vector)
        {
            var vector = (await embedder.EmbedAsync([query], ct))[0];
            rankings.Add(await RunAsync(conn, tx, """
                SELECT c.id, c.document_id, d.reference, d.kind, d.title, c.content
                FROM chunks c JOIN documents d ON d.id = c.document_id
                WHERE (@kind IS NULL OR d.kind = @kind)
                ORDER BY c.embedding <=> @q::vector
                LIMIT @n
                """, VectorText.Format(vector), kind, byId, ct));
        }

        if (mode is SearchMode.Hybrid or SearchMode.Text)
        {
            // OR the terms so a long natural-language question still matches partially; ts_rank_cd orders by coverage.
            var orQuery = string.Join(" or ", HashingEmbedder.Tokenize(query));
            rankings.Add(await RunAsync(conn, tx, """
                SELECT c.id, c.document_id, d.reference, d.kind, d.title, c.content
                FROM chunks c JOIN documents d ON d.id = c.document_id,
                     websearch_to_tsquery('english', @q) q
                WHERE c.tsv @@ q AND (@kind IS NULL OR d.kind = @kind)
                ORDER BY ts_rank_cd(c.tsv, q) DESC
                LIMIT @n
                """, orQuery, kind, byId, ct));
        }

        return Rrf.Fuse(rankings)
            .Select(r => (Candidate: byId[r.Id], r.Score))
            .GroupBy(x => x.Candidate.DocumentId)
            .Select(g => g.First()) // fused list is sorted, so First() is the best chunk of the document
            .Take(k)
            .Select(x => new SearchHit(
                x.Candidate.DocumentId, x.Candidate.Reference, x.Candidate.Kind, x.Candidate.Title,
                x.Candidate.Content, Math.Round(x.Score, 5)))
            .ToList();
    }

    private async Task<IReadOnlyList<long>> RunAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string sql, string q, string? kind,
        Dictionary<long, Candidate> byId, CancellationToken ct)
    {
        var ids = new List<long>();
        if (string.IsNullOrWhiteSpace(q)) return ids;

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("q", q);
        cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = (object?)kind ?? DBNull.Value });
        cmd.Parameters.AddWithValue("n", candidates);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var c = new Candidate(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5));
            byId[c.ChunkId] = c;
            ids.Add(c.ChunkId);
        }
        return ids;
    }
}

public static class Rrf
{
    /// <summary>Reciprocal Rank Fusion: score(d) = Σ 1 / (k + rank_i(d)), rank starting at 1.</summary>
    public static IReadOnlyList<(long Id, double Score)> Fuse(IEnumerable<IReadOnlyList<long>> rankings, int k = 60)
    {
        var scores = new Dictionary<long, double>();
        foreach (var ranking in rankings)
            for (var i = 0; i < ranking.Count; i++)
                scores[ranking[i]] = scores.GetValueOrDefault(ranking[i]) + 1.0 / (k + i + 1);

        return scores
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }
}
