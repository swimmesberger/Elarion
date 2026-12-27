#!/usr/bin/env bash
# Runs the published EdgeTelemetry binary and plays an operator and a device against it: a device is registered, pairs, sends
# its readings and is refused everything else. Run it on the output of a NativeAOT publish:
#
#   dotnet publish samples/EdgeTelemetry/EdgeTelemetry.Api -c Release -r linux-x64 -o artifacts/edge-telemetry
#   ConnectionStrings__Telemetry="Host=localhost;Username=postgres;Password=postgres" \
#     samples/EdgeTelemetry/aot-smoke.sh artifacts/edge-telemetry/EdgeTelemetry.Api
#
# The database is an empty one on a TimescaleDB server. The binary runs without a release key, so it takes no firmware.
# Needs curl, jq and openssl. Fails on the first answer that differs, or when the binary logs an error.
set -euo pipefail

binary=${1:?usage: aot-smoke.sh <path to the published EdgeTelemetry.Api>}
: "${ConnectionStrings__Telemetry:?set ConnectionStrings__Telemetry to an empty database on a TimescaleDB server}"
port=${PORT:-5243}
base="http://127.0.0.1:$port"
log=$(mktemp)

ASPNETCORE_URLS=$base Telemetry__OperatorKey=smoke Telemetry__ReleaseKey='' "$binary" >"$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; rm -f "$log"' EXIT

fail() {
  echo "FAIL: $*" >&2
  echo "--- binary log" >&2
  cat "$log" >&2
  exit 1
}

for _ in $(seq 1 100); do
  curl -fsS "$base/healthz" >/dev/null 2>&1 && break
  kill -0 "$pid" 2>/dev/null || fail "the binary exited before it served"
  sleep 0.2
done
curl -fsS "$base/healthz" >/dev/null || fail "the binary did not answer /healthz"

call() { # call STATUS METHOD PATH [curl arguments]: checks the status and prints the body
  local expected=$1 method=$2 path=$3 answer
  shift 3
  answer=$(curl -sS -X "$method" "$base$path" -H 'content-type: application/json' -w '\n%{http_code}' "$@")
  [[ ${answer##*$'\n'} == "$expected" ]] || fail "$method $path: expected $expected, got $answer"
  printf '%s' "${answer%$'\n'*}"
}

operator=(-H 'X-Operator-Key: smoke')
registered=$(call 200 POST /devices "${operator[@]}" --data '{"name":"Roof","place":"North","mount":"Outdoor"}')
id=$(jq -r .deviceId <<<"$registered")
token=$(openssl rand 32 | openssl base64 -A | tr '+/' '-_' | tr -d '=')
pair=$(jq -c --arg token "$token" '{jsonrpc: "2.0", id: 1, method: "devices.pair", params: {code, token: $token}}' <<<"$registered")
paired=$(call 200 POST /device --data "$pair")
[[ $(jq -r .result.deviceId <<<"$paired") == "$id" ]] || fail "pairing: $paired"

device=(-H "Authorization: Bearer $id.$token")
written=$(call 200 POST /readings "${device[@]}" --data '[{"metric":"signal","value":-61}]')
[[ $(jq .written <<<"$written") == 1 ]] || fail "readings: $written"
latest=$(call 200 GET "/devices/$id/latest?metric=signal" "${operator[@]}")
[[ $(jq .value <<<"$latest") == -61 ]] || fail "the latest reading: $latest"
overview=$(call 200 GET "/devices/$id/overview" "${operator[@]}")
[[ $(jq -c '[.name, .installation.mount, .readings]' <<<"$overview") == '["Roof","Outdoor",1]' ]] || fail "overview: $overview"

# A new interval reaches the device with its next report; a command answers its id at once.
changed=$(call 200 POST /devices/change "${operator[@]}" \
  --data "$(jq -cn --arg id "$id" '{deviceId: $id, place: "South", mount: "Outdoor", intervalSeconds: 30, version: 1}')")
[[ $(jq .version <<<"$changed") == 2 ]] || fail "the changed installation: $changed"
call 200 POST /devices/identify "${operator[@]}" --data "$(jq -cn --arg id "$id" '{deviceId: $id, seconds: 3}')" >/dev/null
hello=$(call 200 POST /device "${device[@]}" --data '{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{"softwareVersion":"1.0.0"}}')
[[ $(jq -c '.result | [.configuration.content, .command.name, .command.arguments]' <<<"$hello") == \
  '[{"intervalSeconds":30},"identify",{"seconds":3}]' ]] || fail "hello: $hello"

# A device that is no longer there cannot be asked, and its operator hears that at once.
away=$(call 409 GET "/devices/$id/now" "${operator[@]}")
[[ $(jq -r .code <<<"$away") == client.not_connected ]] || fail "a device that holds no link: $away"

call 401 GET /devices >/dev/null
call 403 GET /devices "${device[@]}" >/dev/null
call 403 POST /readings "${operator[@]}" --data '[{"metric":"signal","value":-61}]' >/dev/null
call 404 POST /rpc/deviceUpdates.releases.list "${operator[@]}" --data '{}' >/dev/null

if grep -E '^(fail|crit):|Exception' "$log" >/dev/null; then fail "the binary logged an error"; fi
echo "EdgeTelemetry smoke test passed against $binary"
