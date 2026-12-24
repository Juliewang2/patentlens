-- PatentLens schema. Applied by `PatentLens.Api migrate` with an admin connection.
-- Placeholders ({{...}}) are replaced by Migrator.cs before execution. The script is idempotent.

CREATE EXTENSION IF NOT EXISTS vector;   -- pgvector: embeddings + HNSW index
CREATE EXTENSION IF NOT EXISTS pg_trgm;  -- trigram similarity for trademark conflict checks

-- Runtime role: no superuser, no BYPASSRLS, so row-level security always applies to it.
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = {{APP_USER}}) THEN
    EXECUTE format('CREATE ROLE %I LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD %L', {{APP_USER}}, {{APP_PASSWORD}});
  ELSE
    EXECUTE format('ALTER ROLE %I LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD %L', {{APP_USER}}, {{APP_PASSWORD}});
  END IF;
END
$$;

CREATE TABLE IF NOT EXISTS documents (
  id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id   text NOT NULL,
  kind        text NOT NULL CHECK (kind IN ('patent', 'trademark', 'design')),
  reference   text NOT NULL,
  title       text NOT NULL,
  owner       text NOT NULL,
  filed_on    date,
  status      text NOT NULL DEFAULT 'pending',
  classes     text[] NOT NULL DEFAULT '{}',
  body        text NOT NULL,
  created_at  timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, reference)
);
CREATE INDEX IF NOT EXISTS documents_tenant_kind ON documents (tenant_id, kind);
CREATE INDEX IF NOT EXISTS documents_title_trgm ON documents USING gin (lower(title) gin_trgm_ops);

CREATE TABLE IF NOT EXISTS chunks (
  id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  document_id  uuid NOT NULL REFERENCES documents (id) ON DELETE CASCADE,
  tenant_id    text NOT NULL,
  ord          int NOT NULL,
  content      text NOT NULL,
  embedding    vector({{DIMS}}) NOT NULL,
  tsv          tsvector GENERATED ALWAYS AS (to_tsvector('english', content)) STORED
);
CREATE INDEX IF NOT EXISTS chunks_document ON chunks (document_id);
CREATE INDEX IF NOT EXISTS chunks_tenant ON chunks (tenant_id);
CREATE INDEX IF NOT EXISTS chunks_embedding_hnsw ON chunks USING hnsw (embedding vector_cosine_ops);
CREATE INDEX IF NOT EXISTS chunks_tsv ON chunks USING gin (tsv);

-- Audit trail of every MCP tool call (latency, flagged injections, errors).
CREATE TABLE IF NOT EXISTS tool_calls (
  id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tenant_id   text NOT NULL,
  tool        text NOT NULL,
  arguments   jsonb NOT NULL,
  latency_ms  int NOT NULL,
  flagged     boolean NOT NULL,
  is_error    boolean NOT NULL,
  called_at   timestamptz NOT NULL DEFAULT now()
);

-- Row-level security: a connection only sees the rows of the tenant set in `app.tenant_id`.
-- If the setting is missing, current_setting(..., true) is NULL and no row matches (fail closed).
DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['documents', 'chunks', 'tool_calls'] LOOP
    EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON %I', t);
    EXECUTE format(
      'CREATE POLICY tenant_isolation ON %I
         USING (tenant_id = current_setting(''app.tenant_id'', true))
         WITH CHECK (tenant_id = current_setting(''app.tenant_id'', true))', t);
  END LOOP;
END
$$;

DO $$
BEGIN
  EXECUTE format('GRANT USAGE ON SCHEMA public TO %I', {{APP_USER}});
  EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON documents, chunks, tool_calls TO %I', {{APP_USER}});
  EXECUTE format('GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO %I', {{APP_USER}});
END
$$;
