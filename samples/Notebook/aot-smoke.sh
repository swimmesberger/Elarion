#!/usr/bin/env bash
# Runs the published Notebook binary and sends it the requests of NotebookApiTests: pages and comments whose formatted
# text both modules read and write through the shared JSON metadata of Notebook.Text (ADR-0180). Run it on the output of
# a NativeAOT publish to prove the generated metadata works without reflection:
#
#   dotnet publish samples/Notebook/Notebook.Api -c Release -r linux-x64 -o artifacts/notebook
#   samples/Notebook/aot-smoke.sh artifacts/notebook/Notebook.Api
#
# Needs curl and jq. Fails on the first answer that differs, or when the binary logs an error.
set -euo pipefail

binary=${1:?usage: aot-smoke.sh <path to the published Notebook.Api>}
port=${PORT:-5239}
base="http://127.0.0.1:$port"
log=$(mktemp)

ASPNETCORE_URLS=$base "$binary" >"$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; rm -f "$log"' EXIT

fail() {
  echo "FAIL: $*" >&2
  echo "--- binary log" >&2
  cat "$log" >&2
  exit 1
}

for _ in $(seq 1 50); do
  curl -fsS "$base/healthz" >/dev/null 2>&1 && break
  kill -0 "$pid" 2>/dev/null || fail "the binary exited before it served"
  sleep 0.2
done
curl -fsS "$base/healthz" >/dev/null || fail "the binary did not answer /healthz"

# send METHOD PATH [BODY]: prints the answer's body, then its status on a line of its own.
send() {
  if [[ $# -ge 3 ]]; then
    curl -sS -X "$1" "$base$2" -H 'content-type: application/json' --data "$3" -w '\n%{http_code}'
  else
    curl -sS -X "$1" "$base$2" -w '\n%{http_code}'
  fi
}

expect() { # expect STATUS ANSWER: checks the status and prints the body
  local status=${2##*$'\n'} body=${2%$'\n'*}
  [[ $status == "$1" ]] || fail "expected $1, got $status: $body"
  printf '%s' "$body"
}

body='{"blocks":[{"type":"heading","level":1,"text":"Welcome"},{"type":"paragraph","runs":[{"text":"Read ","style":"None"},{"text":"the guide","style":"Bold, Italic","link":"https://example.org/guide"}]},{"type":"quotation","runs":[{"text":"Describe it once.","style":"Code"}],"source":"ADR-0180"}]}'

# Pages: the formatted text goes in through one module and comes back out the same, by both routes.
# The request bodies are built into variables first: a brace inside a nested "$( … )" is brace-expanded by bash 3.2.
save=$(jq -cn --argjson body "$body" '{slug: "welcome", title: "Welcome", body: $body}')
page=$(expect 200 "$(send PUT /pages "$save")")
[[ $(jq '.revision' <<<"$page") == 1 ]] || fail "revision: $page"
[[ $(jq -cS '.body' <<<"$page") == "$(jq -cS . <<<"$body")" ]] || fail "page body: $page"
read=$(expect 200 "$(send GET /pages/welcome)")
[[ $(jq -cS . <<<"$read") == "$(jq -cS . <<<"$page")" ]] || fail "read page: $read"
get='{"slug":"welcome"}'
rpc=$(expect 200 "$(send POST /rpc/pages.get "$get")")
[[ $(jq -cS . <<<"$rpc") == "$(jq -cS . <<<"$page")" ]] || fail "operation wire: $rpc"
expect 404 "$(send GET /pages/missing)" >/dev/null

# Comments: the other module, the same shared types, plus a shared enum as a nullable and as a dictionary key.
add='{"pageSlug":"welcome","body":{"blocks":[{"type":"paragraph","runs":[{"text":"Agreed","style":"Italic"}]}]},"mood":"Insightful"}'
comment=$(expect 200 "$(send POST /comments "$add")")
[[ $(jq -r '.mood' <<<"$comment") == Insightful ]] || fail "mood: $comment"
id=$(jq -r '.id' <<<"$comment")
like=$(jq -cn --arg id "$id" '{commentId: $id, reaction: "Like"}')
expect 200 "$(send POST /comments/reactions "$like")" >/dev/null
expect 200 "$(send POST /comments/reactions "$like")" >/dev/null
comments=$(expect 200 "$(send GET /pages/welcome/comments)")
[[ $(jq -c '.[0].reactions' <<<"$comments") == '{"Like":2}' ]] || fail "reactions: $comments"
[[ $(jq -c '.[0].body' <<<"$comments") == '{"blocks":[{"type":"paragraph","runs":[{"text":"Agreed","style":"Italic"}]}]}' ]] \
  || fail "comment body: $comments"
shrug=$(jq -cn --arg id "$id" '{commentId: $id, reaction: "Shrug"}')
expect 400 "$(send POST /comments/reactions "$shrug")" >/dev/null

# MCP: the same operations as tools at /mcp. Their input schemas are built from the generated metadata (ADR-0208): the
# title's DataAnnotations arrive as keywords, a member with a default is optional, and the shared formatted text is
# described as the operation wire reads it.
mcp_session=""
# mcp BODY: posts one JSON-RPC message to /mcp and prints the JSON of its answer (a JSON body or one SSE data line).
mcp() {
  local headers answer
  headers=$(mktemp)
  answer=$(curl -sS -X POST "$base/mcp" -D "$headers" -H 'content-type: application/json' \
    -H 'accept: application/json, text/event-stream' ${mcp_session:+-H "mcp-session-id: $mcp_session"} --data "$1")
  if [[ -z $mcp_session ]]; then
    mcp_session=$(tr -d '\r' <"$headers" | awk -F': ' 'tolower($1) == "mcp-session-id" { print $2 }')
  fi
  rm -f "$headers"
  if [[ $answer == *"data: "* ]]; then sed -n 's/^data: //p' <<<"$answer" | tail -1; else printf '%s' "$answer"; fi
}

initialize='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"aot-smoke","version":"1"}}}'
[[ $(jq -r '.result.serverInfo.name' <<<"$(mcp "$initialize")") != null ]] || fail "MCP initialize"
mcp '{"jsonrpc":"2.0","method":"notifications/initialized"}' >/dev/null
tools=$(mcp '{"jsonrpc":"2.0","id":2,"method":"tools/list"}')
if [[ -n ${MCP_TOOLS_OUT:-} ]]; then jq -S '.result.tools | sort_by(.name)' <<<"$tools" >"$MCP_TOOLS_OUT"; fi
save_schema=$(jq -c '.result.tools[] | select(.name == "pages_save") | .inputSchema' <<<"$tools")
[[ $(jq -c '.properties.title | {maxLength, minLength, description}' <<<"$save_schema") \
  == '{"maxLength":120,"minLength":1,"description":"The page'"'"'s title, as its heading shows it."}' ]] \
  || fail "pages_save title schema: $save_schema"
[[ $(jq -c '.required | sort' <<<"$save_schema") == '["body","slug","title"]' ]] || fail "pages_save required: $save_schema"
add_schema=$(jq -c '.result.tools[] | select(.name == "comments_add") | .inputSchema' <<<"$tools")
[[ $(jq -c '.required | sort' <<<"$add_schema") == '["body","pageSlug"]' ]] || fail "comments_add required: $add_schema"
call=$(jq -cn '{jsonrpc: "2.0", id: 3, method: "tools/call", params: {name: "pages_get", arguments: {slug: "welcome"}}}')
[[ $(jq -r '.result.content[0].text | fromjson | .title' <<<"$(mcp "$call")") == Welcome ]] || fail "MCP tools/call pages_get"
long=$(printf 'x%.0s' $(seq 1 121))
call=$(jq -cn --arg title "$long" --argjson body "$body" \
  '{jsonrpc: "2.0", id: 4, method: "tools/call", params: {name: "pages_save", arguments: {slug: "long", title: $title, body: $body}}}')
[[ $(jq -r '.result.isError' <<<"$(mcp "$call")") == true ]] || fail "MCP tools/call accepted a title over 120 characters"

if grep -E '^(fail|crit):|Exception' "$log" >/dev/null; then fail "the binary logged an error"; fi
echo "Notebook smoke test passed against $binary"
