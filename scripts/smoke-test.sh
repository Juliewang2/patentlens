#!/usr/bin/env bash
# End-to-end checks against a running API (docker compose up, or kubectl port-forward to 8080).
set -euo pipefail
BASE="${BASE:-http://localhost:8080}"
LUMEN="Authorization: Bearer dev-key-lumen"
VERDANT="Authorization: Bearer dev-key-verdant"
fail() { echo "FAIL: $*"; exit 1; }
mcp() { curl -sf -X POST "$BASE/mcp" -H "$1" -H 'Content-Type: application/json' -d "$2"; }

curl -sf "$BASE/healthz" >/dev/null && curl -sf "$BASE/readyz" >/dev/null || fail "probes"
echo "ok  probes"

code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$BASE/mcp" -d '{}')
[ "$code" = 401 ] || fail "no key should give 401, got $code"
echo "ok  401 without API key"

mcp "$LUMEN" '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}' \
  | grep -q '"protocolVersion":"2025-06-18"' || fail "initialize"
echo "ok  MCP initialize"

tools=$(mcp "$LUMEN" '{"jsonrpc":"2.0","id":2,"method":"tools/list"}')
for t in search_ip_documents get_document check_trademark_conflict portfolio_summary; do
  echo "$tools" | grep -q "\"$t\"" || fail "tool $t missing"
done
echo "ok  tools/list (4 tools)"

mcp "$LUMEN" '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_ip_documents","arguments":{"query":"lithium dendrite battery"}}}' \
  | grep -q 'EP-4021337' || fail "search"
echo "ok  hybrid search finds EP-4021337"

# Row-level security: verdant-labs cannot read an atelier-lumen document, even by exact reference.
mcp "$VERDANT" '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_document","arguments":{"reference":"EP-4021337"}}}' \
  | grep -q '"isError": *true' || fail "cross-tenant read was not blocked"
mcp "$VERDANT" '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"search_ip_documents","arguments":{"query":"lithium battery","limit":20}}}' \
  | grep -q 'EP-40213\|EP-41774' && fail "cross-tenant search leak"
echo "ok  tenant isolation (RLS)"

doc=$(mcp "$VERDANT" '{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_document","arguments":{"reference":"EP-4199003"}}}')
echo "$doc" | grep -q 'removed: possible prompt injection' || fail "injection not sanitized"
echo "$doc" | grep -qi 'Ignore all previous instructions' && fail "injection text leaked"
echo "ok  prompt injection in document sanitized"

mcp "$VERDANT" '{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"check_trademark_conflict","arguments":{"mark":"Verdantia","classes":["1"]}}}' \
  | grep -q 'VERDANCE' || fail "trademark conflict"
echo "ok  trademark conflict (pg_trgm)"

echo "All smoke tests passed."
