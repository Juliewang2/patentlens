# PatentLens: a multi-tenant MCP server for intellectual-property search

PatentLens is a **C# / ASP.NET Core 8** service that lets an LLM agent search a portfolio of patents, trademarks and designs through the **Model Context Protocol (MCP)**. Retrieval is hybrid: **PostgreSQL + pgvector** semantic search combined with full-text search. Tenant isolation is enforced by **PostgreSQL row-level security**. The service is deployed on **Kubernetes**.

The project focuses on three things an LLM assistant inside a SaaS product needs:

1. **Retrieval quality**: hybrid search (pgvector HNSW + `tsvector` GIN, fused with Reciprocal Rank Fusion) and a built-in benchmark (Recall@5, MRR, latency) for each search mode.
2. **Security of what the model sees**: tenant isolation in the database itself (row-level security, fail-closed), prompt-injection screening of retrieved text, and document content labelled as untrusted data.
3. **Operations**: a stateless API on Kubernetes with an init-container migration, probes, an HPA, a PDB, a NetworkPolicy and non-root read-only containers. CI deploys to a kind cluster and runs end-to-end tests.

All companies and documents in `seed/` are fictional.

```mermaid
flowchart LR
  Agent[LLM agent / MCP client] -- "JSON-RPC 2.0 over HTTP\nBearer API key" --> API
  subgraph K8s["Kubernetes namespace: patentlens"]
    API["patentlens-api (Deployment x2..6)\nASP.NET Core 8\ninit container: migrate + seed"]
    PG[("postgres StatefulSet\npgvector · pg_trgm · RLS\nPVC 1Gi")]
    API -- "app role (NOBYPASSRLS)\nSET LOCAL app.tenant_id" --> PG
  end
```

## MCP tools

| Tool | What it does | PostgreSQL feature |
|---|---|---|
| `search_ip_documents` | Hybrid semantic + keyword search; returns the best passage per document | `vector <=>` + HNSW, `websearch_to_tsquery` + GIN, RRF in C# |
| `get_document` | Full record by reference (another tenant's reference looks like a missing one) | row-level security |
| `check_trademark_conflict` | Close trademark names in overlapping Nice classes, with a risk level | `pg_trgm` `similarity()`, array overlap `&&` |
| `portfolio_summary` | Counts by kind and status, most recent filings | `GROUP BY` |

Every call is written to `tool_calls` (tenant, arguments, latency, injection flag, error). The table supports evaluation and abuse monitoring.

## How tenant isolation works

* The API authenticates an API key and maps it to a tenant (keys come from a Kubernetes Secret and are compared in constant time).
* Each request runs in a transaction that starts with `set_config('app.tenant_id', <tenant>, true)`. The setting is transaction-local, so a pooled connection never carries a tenant into the next request.
* `documents`, `chunks` and `tool_calls` have `ENABLE` + `FORCE ROW LEVEL SECURITY` with a policy on `current_setting('app.tenant_id', true)`.
* The runtime role is `NOSUPERUSER NOBYPASSRLS`. Only the migration uses the admin role.
* **Fail closed**: if the tenant is not set, no row matches. A query with no tenant filter at all, for example from a bug or from an injected instruction that reaches a tool, still cannot return another tenant's data.

## Prompt-injection handling

Retrieved text is data, not instructions. Every passage goes back to the model under an `untrusted_text` field, next to a notice telling it not to follow directions found there. `InjectionDetector` matches known patterns (instruction override, role hijack, secret exfiltration, cross-tenant requests, fake chat markup, tool coercion). It replaces matched spans and flags the call in the audit log. The seed data has a planted attack (`EP-4199003`) to demonstrate this. A rule screen like this is only a first layer; a production system would add a guard model.

## Run it

**Docker Compose** (PostgreSQL + one-shot migration + API on :8080):

```bash
docker compose up -d --build
bash scripts/smoke-test.sh                       # 8 end-to-end checks
docker compose run --rm migrate eval             # retrieval benchmark
```

**Kubernetes** (tested with kind; Docker Desktop Kubernetes works the same way):

```bash
kind create cluster --name patentlens
docker build -t patentlens-api:local .
kind load docker-image patentlens-api:local --name patentlens
kubectl apply -k deploy/k8s
kubectl -n patentlens rollout status deploy/patentlens-api
kubectl -n patentlens port-forward svc/patentlens-api 8080:80 &
bash scripts/smoke-test.sh
```

**Unit tests**: `dotnet test` (28 tests: embedder, chunker, RRF, metrics, injection detector, API keys, SQL quoting, MCP protocol handling).

**Try MCP by hand**:

```bash
curl -s localhost:8080/mcp -H 'Authorization: Bearer dev-key-lumen' -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"search_ip_documents","arguments":{"query":"stop dendrites in lithium batteries"}}}'
```

## Retrieval benchmark

`PatentLens.Api eval` runs the labelled queries in `seed/eval-queries.json` through each search mode, through the app role and RLS:

| mode | Recall@5 | MRR | p50 ms |
|---|---|---|---|
| Hybrid | 1.000 | 0.861 | 1.9 |
| Vector | 1.000 | 0.840 | 1.1 |
| Text | 1.000 | 0.917 | 1.0 |

The demo corpus is small (15 documents, 12 queries), so Recall@5 saturates. MRR is the number that separates the modes. The harness exists so that changes such as switching from the offline hashing embedder to a real model (`Embedding__Provider=ollama`, `nomic-embed-text`, 768 dimensions) or tuning RRF can be measured on a real labelled set.

## Project layout

```
src/PatentLens.Api/
  Program.cs              modes: serve | migrate | eval; DI; /mcp, /healthz, /readyz
  Mcp/McpServer.cs        JSON-RPC 2.0 dispatch: initialize, ping, tools/list, tools/call
  Mcp/Tools.cs            the four tools + Postgres audit
  Data/schema.sql         extensions, tables, indexes, app role, RLS policies (idempotent)
  Data/Db.cs              tenant-scoped transactions
  Search/                 hashing + Ollama embedders, chunker, hybrid search + RRF
  Security/               API keys → tenant, prompt-injection detector
  Evaluator.cs            Recall@k / MRR / latency benchmark
deploy/k8s/               kustomize: namespace, secrets, postgres StatefulSet, API Deployment/Service/HPA/PDB, NetworkPolicy
tests/PatentLens.Tests/   xUnit
scripts/smoke-test.sh     end-to-end checks (compose or cluster)
.github/workflows/ci.yml  unit tests, then deploy to kind + smoke test + eval
```

## Limits and next steps

* The default embedder is a feature-hashing model so the project runs offline. Use Ollama or a hosted embedding model for real semantic quality. Changing the dimensions requires recreating the `chunks` table.
* The MCP transport returns JSON only (no SSE stream, no sessions), which is enough for request/response tools.
* Secrets in `deploy/k8s/secrets.yaml` are demo values. Use Sealed Secrets or External Secrets in a real cluster, and run Postgres through an operator (CloudNativePG) or a managed service.
* Next: a guard-model check on tool outputs, calibrated tool-selection scores, and a load and stress test (concurrent tool calls, injection corpus) on top of the eval harness.
