using Npgsql;
using NpgsqlTypes;
using PatentLens.Api.Search;

namespace PatentLens.Api.Data;

public sealed record NewDocument(
    string Kind,
    string Reference,
    string Title,
    string Owner,
    DateOnly? FiledOn,
    string Status,
    string[] Classes,
    string Body);

/// <summary>Upserts a document, re-chunks it and stores one embedding per chunk.</summary>
public sealed class Ingestor(IEmbedder embedder, Chunker chunker)
{
    public static readonly string[] Kinds = ["patent", "trademark", "design"];

    public async Task<Guid> IngestAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenant, NewDocument doc, CancellationToken ct = default)
    {
        if (!Kinds.Contains(doc.Kind))
            throw new ArgumentException($"Unknown kind '{doc.Kind}'.", nameof(doc));

        Guid id;
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO documents (tenant_id, kind, reference, title, owner, filed_on, status, classes, body)
            VALUES (@tenant, @kind, @reference, @title, @owner, @filed_on, @status, @classes, @body)
            ON CONFLICT (tenant_id, reference) DO UPDATE SET
              kind = EXCLUDED.kind, title = EXCLUDED.title, owner = EXCLUDED.owner,
              filed_on = EXCLUDED.filed_on, status = EXCLUDED.status,
              classes = EXCLUDED.classes, body = EXCLUDED.body
            RETURNING id
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("tenant", tenant);
            cmd.Parameters.AddWithValue("kind", doc.Kind);
            cmd.Parameters.AddWithValue("reference", doc.Reference);
            cmd.Parameters.AddWithValue("title", doc.Title);
            cmd.Parameters.AddWithValue("owner", doc.Owner);
            cmd.Parameters.Add(new NpgsqlParameter("filed_on", NpgsqlDbType.Date)
                { Value = doc.FiledOn is { } d ? d : DBNull.Value });
            cmd.Parameters.AddWithValue("status", doc.Status);
            cmd.Parameters.AddWithValue("classes", doc.Classes);
            cmd.Parameters.AddWithValue("body", doc.Body);
            id = (Guid)(await cmd.ExecuteScalarAsync(ct))!;
        }

        await using (var del = new NpgsqlCommand("DELETE FROM chunks WHERE document_id = @id", conn, tx))
        {
            del.Parameters.AddWithValue("id", id);
            await del.ExecuteNonQueryAsync(ct);
        }

        var pieces = chunker.Split($"{doc.Title}. {doc.Body}");
        var vectors = await embedder.EmbedAsync(pieces, ct);

        for (var i = 0; i < pieces.Count; i++)
        {
            await using var ins = new NpgsqlCommand("""
                INSERT INTO chunks (document_id, tenant_id, ord, content, embedding)
                VALUES (@doc, @tenant, @ord, @content, @embedding::vector)
                """, conn, tx);
            ins.Parameters.AddWithValue("doc", id);
            ins.Parameters.AddWithValue("tenant", tenant);
            ins.Parameters.AddWithValue("ord", i);
            ins.Parameters.AddWithValue("content", pieces[i]);
            ins.Parameters.AddWithValue("embedding", VectorText.Format(vectors[i]));
            await ins.ExecuteNonQueryAsync(ct);
        }

        return id;
    }
}
