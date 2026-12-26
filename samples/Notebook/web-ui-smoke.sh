#!/usr/bin/env bash
# Proves that the published Notebook binary is the whole application (ADR-0259): it copies the binary alone into an empty
# folder, starts it there and checks that it serves the web UI of Notebook.Web. Run it on the output of a NativeAOT
# publish made after `npm run build` in Notebook.Web:
#
#   samples/Notebook/web-ui-smoke.sh artifacts/notebook/Notebook.Api
#
# Needs curl. Compares every file of Notebook.Web/dist with the served one and fails on the first answer that differs.
set -euo pipefail

binary=${1:?usage: web-ui-smoke.sh <path to the published Notebook.Api>}
dist=$(cd "$(dirname "$0")/Notebook.Web/dist" && pwd)
port=${PORT:-5238}
base="http://127.0.0.1:$port"
folder=$(mktemp -d)
work=$(mktemp -d)
page='text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8'

cp "$binary" "$folder/app"
[[ $(find "$folder" -type f | wc -l) -eq 1 ]] || { echo "FAIL: the folder holds more than the binary" >&2; exit 1; }
(cd "$folder" && exec env -u ASPNETCORE_HTTP_PORTS ASPNETCORE_URLS="$base" ./app) >"$work/log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; rm -rf "$folder" "$work"' EXIT

fail() {
  echo "FAIL: $*" >&2
  echo "--- binary log" >&2
  tail -40 "$work/log" >&2
  exit 1
}

for _ in $(seq 1 50); do
  curl -fsS "$base/healthz" >/dev/null 2>&1 && break
  kill -0 "$pid" 2>/dev/null || fail "the binary exited before it served"
  sleep 0.2
done

# get PATH [CURL OPTIONS]: leaves the body in $work/body and the headers in $work/head, and prints the status.
get() {
  local path=$1
  shift
  curl -sS -o "$work/body" -D "$work/head" -w '%{http_code}' "$@" "$base$path"
}

header() { tr -d '\r' <"$work/head" | awk -F': ' -v name="$1" 'tolower($1) == name { print substr($0, length($1) + 3) }'; }

expect() { # expect STATUS PATH [CURL OPTIONS]
  local wanted=$1 status
  shift
  status=$(get "$@")
  [[ $status == "$wanted" ]] || fail "expected $wanted, got $status for $*"
}

# The start page says what a page may do (ADR-0273).
expect 200 / -H "accept: $page"
[[ $(header content-security-policy) == "default-src 'self'; script-src 'self'; "*"frame-ancestors 'self'" ]] \
  || fail "the start page's content security policy: $(header content-security-policy)"

# Every file of the build, as it was built and in the compressed forms.
while IFS= read -r file; do
  path=${file#"$dist"}
  for encoding in identity gzip br; do
    options=(-H "accept-encoding: $encoding")
    # curl decodes gzip itself; not every build of it decodes Brotli.
    [[ $encoding == gzip ]] && options+=(--compressed)
    expect 200 "$path" "${options[@]}"
    if [[ $encoding == br && $(header content-encoding) == br ]]; then continue; fi
    cmp -s "$file" "$work/body" || fail "$path differs from the built file ($encoding)"
  done
  case $path in
    /assets/*) caching='public, max-age=31536000, immutable' ;;
    *) caching='no-cache' ;;
  esac
  [[ $(header cache-control) == "$caching" ]] || fail "$path: cache-control $(header cache-control)"
done < <(find "$dist" -type f)

script=$(cd "$dist" && find assets -name 'index-*.js' | head -1)
expect 200 "/$script" -H 'accept-encoding: gzip, br'
[[ $(header content-encoding) == br && $(header vary) == Accept-Encoding ]] || fail "$script is not sent as Brotli"
tag=$(header etag)
expect 304 "/$script" -H 'accept-encoding: gzip, br' -H "if-none-match: $tag"
expect 200 "/$script" -I -H 'accept-encoding: gzip, br'

# A route of the web application, reloaded; then what must not get the start page.
expect 200 /read/welcome -H "accept: $page"
cmp -s "$dist/index.html" "$work/body" || fail "/read/welcome is not the start page"
expect 404 /assets/gone.js
expect 404 /assets/gone.js -H "accept: $page"
expect 404 /rpc/gone -H "accept: $page"
expect 404 /read/welcome -H 'accept: application/json'
# An endpoint of the host wins over the web UI.
expect 404 /pages/missing -H "accept: $page"
[[ $(header content-type) == application/problem+json* ]] || fail "/pages/missing did not reach the endpoint"

[[ $(find "$folder" -type f | wc -l) -eq 1 ]] || fail "the binary wrote files beside itself"
if problems=$(grep -A 2 -E '^(warn|fail|crit):|Exception' "$work/log"); then fail "the binary logged: $problems"; fi
echo "Notebook serves its web UI from the binary alone ($(find "$dist" -type f | wc -l | tr -d ' ') files)"
