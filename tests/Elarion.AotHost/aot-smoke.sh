#!/usr/bin/env bash
# Runs the published Elarion.AotHost binary against a PostgreSQL and calls it as its clients do: people behind a proxy that
# forwards a JWT, scripts and machines with API tokens, a device with its own, uploads and downloads of blobs, messages of a
# queue, also for a consumer outside the application, commands for a client, entries of a journal, accounts with a password, a
# cached query on two nodes, settings changed while it runs, a mail to a relay the script plays, a webhook to a server it plays,
# one from a shop, a search field and embeddings, and the audit trail of all of it, read and taken away as a file. It proves that
# the packages the host combines work without a JIT compiler and without reflection:
#
#   dotnet publish tests/Elarion.AotHost -c Release -r linux-x64 -o artifacts/aot-host
#   ConnectionStrings__Default="Host=localhost;Username=postgres;Password=postgres" \
#     tests/Elarion.AotHost/aot-smoke.sh artifacts/aot-host/Elarion.AotHost
#
# The database needs no preparation: the host creates its tables. The server needs pgvector, as the image
# timescale/timescaledb has it. The script leaves its rows, so give it a database of its own. It makes a signing key of its
# own and serves its public half, the proxy's key set, on a local port. Needs curl, jq, openssl and python3. Fails on the first answer that differs, or when the binary logs an error.
set -euo pipefail

binary=${1:?usage: aot-smoke.sh <path to the published Elarion.AotHost>}
: "${ConnectionStrings__Default:?set ConnectionStrings__Default to an empty PostgreSQL database}"
port=${PORT:-5241}
keys_port=${KEYS_PORT:-5242}
mail_port=${MAIL_PORT:-5243}
webhook_port=${WEBHOOK_PORT:-5244}
other_port=${OTHER_PORT:-5245}
base="http://127.0.0.1:$port"
issuer="https://proxy.test"
work=$(mktemp -d)
log="$work/host.log"
pids=()
cleanup() {
  for pid in ${pids[@]+"${pids[@]}"}; do kill "$pid" 2>/dev/null || true; done
  wait 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  echo "--- binary log" >&2
  cat "$log" >&2 || true
  exit 1
}

equal() { # equal WHAT EXPECTED ACTUAL
  [[ $2 == "$3" ]] || fail "$1: expected '$2', got '$3'"
}

# The proxy: an RSA key, its public half as a JSON Web Key Set on a port of its own, and JWTs signed with the key.
base64url() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$work/key.pem" 2>/dev/null
mkdir "$work/keys"
modulus=$(openssl rsa -in "$work/key.pem" -noout -modulus | cut -d= -f2 | python3 -c '
import base64, sys
print(base64.urlsafe_b64encode(bytes.fromhex(sys.stdin.read().strip())).rstrip(b"=").decode())')
jq -n --arg n "$modulus" '{keys: [{kty: "RSA", use: "sig", alg: "RS256", kid: "test", n: $n, e: "AQAB"}]}' \
  >"$work/keys/jwks.json"
python3 -m http.server "$keys_port" --bind 127.0.0.1 --directory "$work/keys" >/dev/null 2>&1 &
pids+=($!)

# A mail relay on a port of its own: it stores the last mail it took, and says of each one that its mail server took it.
python3 -c '
import http.server, json, sys
class Relay(http.server.BaseHTTPRequestHandler):
    def answer(self, status, receipt):
        body = json.dumps(receipt).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
    def do_POST(self):
        mail = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        with open(sys.argv[2], "w") as taken:
            json.dump({"path": self.path, "key": self.headers["Idempotency-Key"], "authorization": self.headers["Authorization"], "mail": mail}, taken)
        self.answer(202, {"id": "relay-" + self.headers["Idempotency-Key"], "status": "queued"})
    def do_GET(self):
        self.answer(200, {"id": self.path.rsplit("/", 1)[1], "status": "providerAccepted"})
    def log_message(self, *args):
        pass
http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), Relay).serve_forever()' "$mail_port" "$work/taken-mail" &
pids+=($!)
export Elarion__Mail__Service=Relay Elarion__Mail__BaseAddress="http://127.0.0.1:$mail_port/relay" Elarion__Mail__ApiKey=smoke

# The server of a customer, over TLS on a port of its own: it stores the last request it got. Its certificate is from an authority the
# script makes, which a host on Linux trusts by SSL_CERT_FILE. On macOS there is no such setting, and the host refuses the certificate.
openssl req -x509 -newkey rsa:2048 -nodes -keyout "$work/authority.key" -out "$work/authority.pem" -days 2 -subj "/CN=smoke authority" \
  -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -keyout "$work/server.key" -out "$work/server.csr" -subj "/CN=localhost" 2>/dev/null
printf 'subjectAltName=DNS:localhost\nextendedKeyUsage=serverAuth\n' >"$work/server.ext"
openssl x509 -req -in "$work/server.csr" -CA "$work/authority.pem" -CAkey "$work/authority.key" -set_serial 1 -days 2 \
  -extfile "$work/server.ext" -out "$work/server.pem" 2>/dev/null
python3 -c '
import http.server, json, ssl, sys
class Customer(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"])).decode()
        with open(sys.argv[2], "w") as taken:
            json.dump({"path": self.path, "headers": {name.lower(): value for name, value in self.headers.items()}, "body": body}, taken)
        self.send_response(204)
        self.end_headers()
    def log_message(self, *args):
        pass
server = http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), Customer)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(sys.argv[3], sys.argv[4])
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()' "$webhook_port" "$work/taken-webhook" "$work/server.pem" "$work/server.key" 2>/dev/null &
pids+=($!)
export Elarion__Webhooks__AllowedNetworks="127.0.0.0/8, ::1/128" Elarion__Webhooks__AllowedPorts="$webhook_port"
if [[ $(uname) == Linux ]]; then export SSL_CERT_FILE="$work/authority.pem"; fi

# The secret a shop signs its webhooks with.
shop_secret="whsec_$(openssl rand -base64 32)"
export Elarion__WebhookReceivers__shop__Secrets="$shop_secret"

jwt() { # jwt SUBJECT AUDIENCE SECONDS-UNTIL-EXPIRY [KEY]
  local now header payload signed
  now=$(date +%s)
  header=$(printf '{"alg":"RS256","typ":"JWT","kid":"test"}' | base64url)
  payload=$(jq -cn --arg iss "$issuer" --arg sub "$1" --arg aud "$2" --argjson iat "$((now - 7200))" \
    --argjson exp "$((now + $3))" \
    '{iss: $iss, sub: $sub, aud: $aud, iat: $iat, exp: $exp, email: "ada@example.com", email_verified: true,
      name: "Ada", roles: ["member"]}' | base64url)
  signed="$header.$payload"
  printf '%s.%s' "$signed" "$(printf '%s' "$signed" | openssl dgst -sha256 -sign "${4:-$work/key.pem}" | base64url)"
}

# The build of the devices' software, whose public half the host and the device know.
openssl ecparam -name prime256v1 -genkey -noout -out "$work/release-key.pem"
DeviceUpdates__PublicKey=$(openssl pkey -in "$work/release-key.pem" -pubout)
export DeviceUpdates__PublicKey
export ASPNETCORE_URLS=$base ASPNETCORE_ENVIRONMENT=Production AppPasswords__SecretPrefix=aot_
export ProxyIdentity__Enabled=true ProxyIdentity__Issuer=$issuer ProxyIdentity__Audiences__0=aot-host
export ProxyIdentity__JwksUrl="http://127.0.0.1:$keys_port/jwks.json" ProxyIdentity__RequireHttpsMetadata=false
export ProxyIdentity__TokenHeader=X-Proxy-Token
# The key ring in the database, under a master key the binary makes. A pipe gets none.
if "$binary" key-ring new-master-key >"$work/piped" 2>/dev/null; then fail "a master key was printed to a pipe"; fi
[[ ! -s $work/piped ]] || fail "the output of a refused key-ring new-master-key: $(cat "$work/piped")"
"$binary" key-ring new-master-key --output "$work/master-key" >/dev/null || fail "no master key was made"
"$binary" key-ring new-master-key --output "$work/other-master-key" >/dev/null || fail "no second master key was made"
Elarion__KeyRing__MasterKey=$(cat "$work/master-key")
export Elarion__KeyRing__MasterKey
# One of several nodes, so that what they tell each other goes over the channel in the database; the second starts below.
export Elarion__SeveralNodes=true
env 'Logging__LogLevel__Microsoft.AspNetCore=Warning' "$binary" >"$log" 2>&1 &
host=$!
pids+=("$host")
for _ in $(seq 1 100); do
  curl -fsS "$base/healthz" >/dev/null 2>&1 && break
  kill -0 "$host" 2>/dev/null || fail "the binary exited before it served"
  sleep 0.2
done
curl -fsS "$base/healthz" >/dev/null || fail "the binary did not answer /healthz"

# The executable asks the running one for its health, as a container without a shell does, and nobody at another port.
equal "the health" Healthy "$("$binary" health 2>&1)"
if "$binary" health --address "http://127.0.0.1:1/healthz" >/dev/null 2>&1; then fail "health without a server succeeded"; fi

# The entry one process encrypted and stored opens in another one, and with another master key it does not.
"$binary" key-ring check --json >"$work/key-ring.json" || fail "key-ring check: $(cat "$work/key-ring.json")"
equal "the entries of the key ring" '[true,[true]]' "$(jq -c '[.opens, [.entries[].opens]]' "$work/key-ring.json")"
status=0
Elarion__KeyRing__MasterKey=$(cat "$work/other-master-key") "$binary" key-ring check >"$work/key-ring.txt" 2>&1 || status=$?
equal "the exit code of key-ring check with another master key" 1 "$status"

# call STATUS METHOD PATH [curl arguments]: sends the request, checks the status, leaves the body in $work/body and the
# headers in $work/headers, and prints the body when it is text.
call() {
  local expected=$1 method=$2 path=$3 status
  shift 3
  status=$(curl -sS -X "$method" "$base$path" -o "$work/body" -D "$work/headers" -w '%{http_code}' "$@")
  [[ $status == "$expected" ]] || fail "$method $path: expected $expected, got $status: $(head -c 2000 "$work/body")"
}
header() { tr -d '\r' <"$work/headers" | awk -v name="$1" -F': ' 'tolower($1) == tolower(name) { print $2 }'; }
json() { jq -r "$1" "$work/body"; }
sha256() { openssl dgst -sha256 -r "$1" | cut -d' ' -f1; }
as_json=(-H 'content-type: application/json')

# A person signed in at the proxy: accepted, expired, for another application, signed by another key, and none at all.
person=(-H "X-Proxy-Token: $(jwt ada aot-host 3600)")
call 200 GET /whoami "${person[@]}"
equal "the person" '["ada",false,false,["member"]]' "$(jq -c '[.userId, .isServiceAccount, .hasAppPassword, .roles]' "$work/body")"
call 401 GET /whoami -H "X-Proxy-Token: $(jwt ada aot-host -3600)"
call 401 GET /whoami -H "X-Proxy-Token: $(jwt ada another-application 3600)"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$work/other.pem" 2>/dev/null
call 401 GET /whoami -H "X-Proxy-Token: $(jwt ada aot-host 3600 "$work/other.pem")"
call 401 GET /whoami
call 200 GET /session "${person[@]}"
equal "the session's identity" ada@example.com "$(json .sections.proxyIdentity.email)"
# The host references Elarion.Jobs and does not name its module (ADR-0317).
call 404 POST /rpc/jobs.list "${person[@]}" "${as_json[@]}" --data '{}'

# An API token of that person, over each way a client sends one, and refused ones.
call 200 POST /tokens "${person[@]}" "${as_json[@]}" --data '{"name":"Laptop"}'
token=$(json .secret)
token_id=$(json .id)
[[ $token =~ ^aot_[A-Za-z0-9_-]{43}[0-4][0-9A-Za-z]{5}$ ]] || fail "the token has another form than the published one"
for credential in "Authorization: Bearer $token" "X-Api-Key: $token" \
  "Authorization: Basic $(printf 'any:%s' "$token" | openssl base64 -A)"; do
  call 200 GET /whoami -H "$credential"
  equal "the token's caller" '["ada",false,true]' "$(jq -c '[.userId, .isServiceAccount, .hasAppPassword]' "$work/body")"
done
call 401 GET /whoami -H "Authorization: Bearer ${token}x"
[[ $(header WWW-Authenticate) == *'error="invalid_token"'* ]] || fail "the challenge of a refused token: $(header WWW-Authenticate)"
call 403 POST /tokens -H "Authorization: Bearer $token" "${as_json[@]}" --data '{"name":"Not allowed by the token"}'
call 200 GET /tokens "${person[@]}"
equal "the listed token" '[["Laptop",true,false]]' "$(jq -c '[.[] | [.name, .used, .replaced]]' "$work/body")"
rotate=$(jq -cn --arg id "$token_id" '{id: $id}')
call 200 POST /tokens/rotate "${person[@]}" "${as_json[@]}" --data "$rotate"
rotated=$(json .secret)
call 401 GET /whoami -H "Authorization: Bearer $token"
call 200 GET /whoami -H "Authorization: Bearer $rotated"

# A token of the person's agent session: the person calls, the token says through which session, and ending it stops
# the token a rotation left it.
call 200 POST /tokens "${person[@]}" "${as_json[@]}" --data '{"name":"Agent","session":"8f3a"}'
call 200 POST /tokens/rotate "${person[@]}" "${as_json[@]}" --data "$(jq -c '{id}' "$work/body")"
session=$(json .secret)
call 200 GET /whoami -H "Authorization: Bearer $session"
equal "the session's caller" '["ada","agent-session/8f3a"]' "$(jq -c '[.userId, .heldBy]' "$work/body")"
call 200 GET /whoami -H "Authorization: Bearer $rotated"
equal "the person's own token" '["ada",null]' "$(jq -c '[.userId, .heldBy]' "$work/body")"
call 200 POST /sessions/end "${person[@]}" "${as_json[@]}" --data '{"session":"8f3a"}'
equal "the session's tokens" 1 "$(cat "$work/body")"
call 401 GET /whoami -H "Authorization: Bearer $session"
call 200 GET /whoami -H "Authorization: Bearer $rotated"

# An administrator makes a service account with a right of its own, sees where it comes from, and loses to a change in between.
call 200 POST /rpc/serviceAccounts.permissions.list "${person[@]}" "${as_json[@]}" --data '{}'
equal "a permission that a member may give" 'true' \
  "$(jq -c '[.modules[].permissions[] | select(.permission == "serviceAccounts.list")][0].canGive' "$work/body")"
call 200 POST /rpc/serviceAccounts.create "${person[@]}" "${as_json[@]}" \
  --data '{"name":"Agent","permissions":["serviceAccounts.list"],"allowsAppPasswords":false}'
agent_id=$(jq -r .account.id "$work/body")
equal "the right of the account" '["serviceAccounts.list",true,true]' "$(jq -c '.rights[0] | [.permission, .isGiven, .isDeclared]' "$work/body")"
change=$(jq -cn --arg id "$agent_id" '{id: $id, version: 1, name: "Agent", permissions: [], roles: [], allowsAppPasswords: false}')
call 200 POST /rpc/serviceAccounts.update "${person[@]}" "${as_json[@]}" --data "$change"
call 409 POST /rpc/serviceAccounts.update "${person[@]}" "${as_json[@]}" --data "$change"
call 400 POST /rpc/serviceAccounts.create "${person[@]}" "${as_json[@]}" \
  --data '{"name":"Other","permissions":["nobody.knows"],"allowsAppPasswords":false}'
equal "the code of an unknown permission" service_account.unknown_permission "$(json .code)"
call 204 POST /rpc/serviceAccounts.delete "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$agent_id" '{id: $id}')"

# A service account signs in as itself until it is disabled.
call 200 POST /service-accounts "${person[@]}" "${as_json[@]}" --data '{"name":"Build","roles":["robot"]}'
robot=$(json .secret)
robot_id=$(json .id)
call 200 GET /whoami -H "Authorization: Bearer $robot"
equal "the service account" "[\"$robot_id\",true,true,[\"robot\"]]" \
  "$(jq -c '[.userId, .isServiceAccount, .hasAppPassword, .roles]' "$work/body")"
disable=$(jq -cn --arg id "$robot_id" '{id: $id}')
curl -fsS -X POST "$base/service-accounts/disable" "${person[@]}" "${as_json[@]}" --data "$disable" >/dev/null
call 401 GET /whoami -H "Authorization: Bearer $robot"

# What a token opened ends when the token is revoked (spec 0141): the client sees a stream that broke off, and opens it no more.
call 200 POST /tokens "${person[@]}" "${as_json[@]}" --data '{"name":"Watcher","session":"51c2"}'
watcher=(-H "Authorization: Bearer $(json .secret)")
curl -sSN "$base/notes/none/stream" "${watcher[@]}" >"$work/watched" 2>/dev/null &
watching=$!
pids+=("$watching")
for _ in $(seq 1 100); do [[ -s "$work/watched" ]] && break; sleep 0.2; done
[[ -s "$work/watched" ]] && kill -0 "$watching" 2>/dev/null || fail "the token's stream did not open"
call 200 POST /sessions/end "${person[@]}" "${as_json[@]}" --data '{"session":"51c2"}'
for _ in $(seq 1 30); do kill -0 "$watching" 2>/dev/null || break; sleep 0.1; done
if kill -0 "$watching" 2>/dev/null; then fail "the revoked token's stream is still open"; fi
if wait "$watching"; then fail "the revoked token's stream looks complete"; fi
call 401 GET "/notes/none/stream" "${watcher[@]}"

# A device pairs with a code and a token of its own, signs in with it, and is told when it is blocked.
call 200 POST /devices "${person[@]}" "${as_json[@]}" --data '{"name":"North 3"}'
device_id=$(json .id)
device_token=$(openssl rand 32 | base64url)
pair=$(jq -c --arg token "$device_token" '{code, token: $token}' "$work/body")
call 200 POST /devices/pair "${as_json[@]}" --data "$pair"
call 200 POST /devices/pair "${as_json[@]}" --data "$pair" # the answer was lost
equal "the repeated pairing" "$device_id" "$(json .id)"
call 200 GET /whoami -H "Authorization: Bearer $device_id.$device_token"
equal "the device" "[\"$device_id\",\"greenhouse.valve\",[\"device\",\"device:greenhouse.valve\"]]" \
  "$(jq -c '[.userId, .deviceKind, .roles]' "$work/body")"
# It reports how it is; marked offline, its next contact brings it back, and the package's event reaches this host's
# consumer through the journal of the events.
device=(-H "Authorization: Bearer $device_id.$device_token")
call 200 POST /devices/report "${device[@]}" "${as_json[@]}" \
  --data '{"softwareVersion":"2.4.1","status":{"open":true,"battery":0.5},"entry":"sensor.failed"}'
call 200 GET "/devices/show?id=$device_id" "${person[@]}"
equal "the device's report" '["2.4.1",{"open":true,"battery":0.5},["sensor.failed","paired","created"]]' \
  "$(jq -c '[.softwareVersion, .status, .history]' "$work/body")"
for _ in $(seq 1 60); do # its first contact is written within seconds
  call 200 GET "/devices/show?id=$device_id" "${person[@]}"
  [[ $(json .presence) == Online ]] && break
  sleep 0.5
done
equal "the device's presence" Online "$(json .presence)"
call 200 POST /devices/silence "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$device_id" '{id: $id}')"
equal "the marked devices" 1 "$(cat "$work/body")"
call 200 GET "/devices/show?id=$device_id" "${person[@]}"
equal "the silent device's presence" Offline "$(json .presence)"
call 200 GET /whoami "${device[@]}"
for _ in $(seq 1 100); do # a contact of a device that was heard moments ago is written with the others, within 30 seconds
  call 200 GET "/devices/show?id=$device_id" "${person[@]}"
  [[ $(json .cameBack) == true ]] && break
  sleep 0.5
done
equal "the device that came back" '["Online",true,"online"]' "$(jq -c '[.presence, .cameBack, .history[0]]' "$work/body")"

# It asks what is open: its settings, then a command, whose result an operation reads in its type.
call 200 POST /devices/ask "${device[@]}" "${as_json[@]}" --data '{}'
equal "the device's settings" '[1,{"wateringSeconds":90},null]' \
  "$(jq -c '[.configuration.version, .configuration.content, .command]' "$work/body")"
call 200 POST /devices/water "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$device_id" '{id: $id, seconds: 30}')"
watering=$(jq -r . "$work/body")
call 200 POST /devices/ask "${device[@]}" "${as_json[@]}" --data '{"configuration":{"applied":1}}'
equal "the command" "[null,\"$watering\",\"water\",{\"seconds\":30}]" \
  "$(jq -c '[.configuration, .command.id, .command.name, .command.arguments]' "$work/body")"
call 200 POST /devices/ask "${device[@]}" "${as_json[@]}" \
  --data "$(jq -cn --arg id "$watering" '{outcome: {id: $id, state: "Succeeded", result: {litres: 1.5}}}')"
call 200 GET "/devices/watered?command=$watering" "${person[@]}"
equal "the watering" 1.5 "$(json .litres)"

# The same by the device protocol, which needs no operation of the application: a hello, a command, and a call as the device.
says() { # says <method> <params> [curl options...]
  local method="$1" params="$2"
  shift 2
  call 200 POST /device "${as_json[@]}" "$@" \
    --data "$(jq -cn --arg method "$method" --argjson params "$params" '{jsonrpc: "2.0", id: 1, method: $method, params: $params}')"
}
call 200 POST /devices/water "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$device_id" '{id: $id, seconds: 45}')"
watering=$(jq -r . "$work/body")
says devices.hello '{"softwareVersion":"2.5.0"}' "${device[@]}"
equal "the hello" "[60,30,1,{\"wateringSeconds\":90},\"$watering\",{\"seconds\":45},600]" \
  "$(jq -c '.result | [.reportSeconds, .reconnectSeconds, .configuration.version, .configuration.content, .command.id, .command.arguments, .command.runsForSeconds]' "$work/body")"
says devices.report "$(jq -cn --arg id "$watering" '{configuration: {version: 1}, command: {id: $id, state: "succeeded", result: {litres: 2.5}}}')" "${device[@]}"
equal "the report" '[0,null,null]' "$(jq -c '.result | [.droppedEntries, .configuration, .command]' "$work/body")"
call 200 GET "/devices/watered?command=$watering" "${person[@]}"
equal "the second watering" 2.5 "$(json .litres)"
says accounts.whoAmI '{}' "${device[@]}"
equal "the device that calls an operation" "$device_id" "$(json .result.userId)"
says devices.list '{}' "${device[@]}"
equal "an operation for people" -32003 "$(json .error.code)"
says devices.pair '{"code":"0000-0000"}'
equal "a wrong code" device.code_invalid "$(json .error.data.code)"
call 401 POST /device "${as_json[@]}" --data '{}'

call 401 GET /whoami -H "Authorization: Bearer $device_id.${device_token}x"
[[ $(header WWW-Authenticate) == 'Bearer error="invalid_token"' ]] || fail "the challenge of a refused device token: $(header WWW-Authenticate)"

# The module of the package: an operator's page reads the device and follows it while it is blocked; no device may.
this_device=$(jq -cn --arg id "$device_id" '{id: $id}')
call 200 POST /rpc/devices.get "${person[@]}" "${as_json[@]}" --data "$this_device"
equal "the device's details" '["Active","Online",{"open":true,"battery":0.5}]' \
  "$(jq -c '[.device.state, .device.presence, .status]' "$work/body")"
call 403 POST /rpc/devices.list "${device[@]}" "${as_json[@]}" --data '{}'
curl -sSN -G "$base/events" --data-urlencode 'subscriptions=[{"topic":"devices.changed"}]' "${person[@]}" >"$work/events" &
pids+=($!)
for _ in $(seq 1 50); do [[ -s "$work/events" ]] && break; sleep 0.1; done
call 200 POST /rpc/devices.block "${person[@]}" "${as_json[@]}" --data "$this_device"
for _ in $(seq 1 50); do grep -q Blocked "$work/events" && break; sleep 0.1; done
grep -q "\"id\":\"$device_id\",\"state\":\"Blocked\"" "$work/events" || fail "devices.changed: $(cat "$work/events")"
call 403 GET /whoami -H "Authorization: Bearer $device_id.$device_token"

# A device that holds a link: the binary plays it with the .NET client. It is told its settings and to water, and that it is blocked.
call 200 POST /devices "${person[@]}" "${as_json[@]}" --data '{"name":"South 1"}'
linked_id=$(json .id)
"$binary" device "$base/device" "$(json .code)" "$work/device.json" >"$work/device.log" 2>&1 &
device_pid=$!
pids+=("$device_pid")
for _ in $(seq 1 100); do grep -q waters "$work/device.log" && break; sleep 0.1; done
equal "the settings over the link" "waters 90 seconds" "$(cat "$work/device.log")"
call 200 GET "/devices/level?id=$linked_id" "${person[@]}"
equal "the call over the link" '{"amount":12.5,"unit":"litres"}' "$(jq -c . "$work/body")"
call 200 POST /devices/water "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$linked_id" '{id: $id, seconds: 45}')"
watering=$(jq -r . "$work/body")
for _ in $(seq 1 100); do
  curl -sS -o "$work/body" "$base/devices/watered?command=$watering" "${person[@]}"
  [[ $(json .litres) == 4.5 ]] && break
  sleep 0.1
done
equal "the watering over the link" 4.5 "$(json .litres)"
call 200 POST /rpc/devices.block "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$linked_id" '{id: $id}')"
for _ in $(seq 1 100); do kill -0 "$device_pid" 2>/dev/null || break; sleep 0.1; done
equal "the end of the blocked device" Blocked "$(tail -1 "$work/device.log")"

# New software for the devices (spec 0131): a build signs it with openssl, an operator rolls it out, and the device checks it, installs
# it and returns with it.
openssl rand -out "$work/valve.bin" 1500000
jq -cn --arg sha256 "$(sha256 "$work/valve.bin")" \
  '{format: "elarion.device.release.v1", kind: "greenhouse.valve", version: "3.1.0", number: 31, size: 1500000, sha256: $sha256}' \
  | tr -d '\n' >"$work/valve.json"
openssl dgst -sha256 -sign "$work/release-key.pem" -out "$work/valve.sig" "$work/valve.json"
openssl base64 -A -in "$work/valve.bin" -out "$work/valve.b64"
jq -cn --rawfile manifest "$work/valve.json" --arg signature "$(openssl base64 -A -in "$work/valve.sig")" --rawfile image "$work/valve.b64" \
  '{manifest: $manifest, signature: $signature, image: {data: $image, contentType: "application/octet-stream"}}' >"$work/release.json"
call 200 POST /rpc/deviceUpdates.releases.add "${person[@]}" "${as_json[@]}" --data "@$work/release.json"
release=$(json .id)
call 409 POST /rpc/deviceUpdates.releases.add "${person[@]}" "${as_json[@]}" --data "@$work/release.json"
call 200 POST /rpc/deviceUpdates.rollouts.start "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$release" '{releaseId: $id}')"
equal "the rollout" '["Running",1,10,3]' "$(jq -c '[.state, .options.first, .options.atOnce, .options.stopAfter]' "$work/body")"
call 200 POST /devices "${person[@]}" "${as_json[@]}" --data '{"name":"East 2"}'
code=$(json .code)
VALVE_KEY=$DeviceUpdates__PublicKey "$binary" device "$base/device" "$code" "$work/east.json" >"$work/east.log" 2>&1 &
device_pid=$!
pids+=("$device_pid")
for _ in $(seq 1 100); do kill -0 "$device_pid" 2>/dev/null || break; sleep 0.1; done
grep -q "installs 3.1.0" "$work/east.log" || fail "the update: $(cat "$work/east.log")"
cmp "$work/valve.bin" "$work/east.json.image" || fail "the installed image is another one"
VALVE_VERSION=3.1.0 "$binary" device "$base/device" "$code" "$work/east.json" >"$work/east.log" 2>&1 &
pids+=($!)
for _ in $(seq 1 100); do
  call 200 POST /rpc/deviceUpdates.rollouts.list "${person[@]}" "${as_json[@]}" --data '{}'
  [[ $(json '.items[0].progress.updated') == 1 ]] && break
  sleep 0.1
done
equal "the updated devices" '[0,1,0]' "$(jq -c '.items[0].progress | [.updating, .updated, .failed]' "$work/body")"

# A durable object: its calls and its state, one object per key, and the alarm that a job of the job store wakes it with.
call 404 GET /reminders/tea "${person[@]}"
call 200 POST /reminders "${person[@]}" "${as_json[@]}" --data '{"id":"coffee","milliseconds":3600000}'
for expected in 1 2; do
  call 200 POST /reminders "${person[@]}" "${as_json[@]}" --data '{"id":"tea","milliseconds":500}'
  equal "how often the reminder was set" "$expected" "$(cat "$work/body")"
done
for _ in $(seq 1 100); do
  call 200 GET /reminders/tea "${person[@]}"
  [[ $(json .rung) == true ]] && break
  sleep 0.2
done
equal "the reminder that rang" '{"set":2,"rung":true}' "$(jq -c . "$work/body")"
call 200 GET /reminders/coffee "${person[@]}"
equal "the other reminder" '{"set":1,"rung":false}' "$(jq -c . "$work/body")"

# A staged upload in three parts, 5 MiB in all and so several content rows, completed with the SHA-256 of the whole; then
# the package's download endpoint, whole, in part and with HEAD.
openssl rand -out "$work/package" 5242880
digest=$(sha256 "$work/package")
octets=(-H 'content-type: application/octet-stream')
call 200 POST /staged "${person[@]}"
upload=$(cat "$work/body")
offset=0
for size in 2097152 1048577 2097151; do
  tail -c "+$((offset + 1))" "$work/package" | head -c "$size" >"$work/part" || true
  call 200 PATCH "/staged/$upload?offset=$offset" "${person[@]}" "${octets[@]}" --data-binary "@$work/part"
  offset=$((offset + size))
  equal "the upload's offset" "$offset" "$(cat "$work/body")"
done
call 400 PUT "/staged/$upload?sha256=$(printf '0%.0s' {1..64})" "${person[@]}"
equal "the digest a wrong one is answered with" "$digest" "$(cat "$work/body")"
call 200 PUT "/staged/$upload?sha256=$digest" "${person[@]}"
blob="/_elarion/blobs/$(cat "$work/body")"
call 200 GET "$blob" "${person[@]}"
equal "the download" "$digest" "$(sha256 "$work/body")"
etag=$(header ETag)
call 206 GET "$blob" "${person[@]}" -H 'Range: bytes=2097000-3145999'
equal "the range" "bytes 2097000-3145999/5242880" "$(header Content-Range)"
tail -c +2097001 "$work/package" | head -c 1049000 >"$work/part" || true
equal "the ranged download" "$(sha256 "$work/part")" "$(sha256 "$work/body")"
call 304 GET "$blob" "${person[@]}" -H "If-None-Match: $etag"
curl -fsS --head "$base$blob" "${person[@]}" | tr -d '\r' | grep -qi '^content-length: 5242880$' || fail "HEAD of the blob"
call 401 GET "$blob"

# The package's own upload endpoint, raw and as a form, and its cancel.
call 200 POST "/_elarion/blobs?fileName=notes.txt" "${person[@]}" -H 'content-type: text/plain' --data-binary 'raw notes'
notes="/_elarion/blobs/$(cat "$work/body")"
call 200 GET "$notes" "${person[@]}"
equal "the raw upload" "raw notes" "$(cat "$work/body")"
printf 'form notes' >"$work/part"
call 200 POST /_elarion/blobs "${person[@]}" -F "file=@$work/part;type=text/plain;filename=form.txt"
form="/_elarion/blobs/$(cat "$work/body")"
call 200 GET "$form" "${person[@]}"
equal "the form upload" "form notes" "$(cat "$work/body")"
call 204 DELETE "$notes" "${person[@]}"
call 404 GET "$notes" "${person[@]}"

# Messages of a queue, handled in batches by the worker, whose handler appends to a journal that another one reads; and the
# message that is dead by the handler of the dead ones, which publishes an integration event with a consumer.
call 204 POST /notes "${person[@]}" "${as_json[@]}" --data '{"texts":["one","two",""]}'
for _ in $(seq 1 50); do
  call 200 GET /notes "${person[@]}"
  [[ $(json length) == 3 ]] && break
  sleep 0.2
done
equal "the queue's messages, by way of the journal" '[true,"one x2","two x2"]' \
  "$(jq -c '[(.[0] | test("^failed after 1: .*nothing to print$")), .[1], .[2]]' "$work/body")"

# Messages of a consumer outside the application: taken in order, one of a key at a time, and reported by whoever took them.
for text in first second; do
  call 204 POST /letters "${person[@]}" "${as_json[@]}" --data "{\"street\":\"main\",\"text\":\"$text\"}"
done
call 200 POST /letters/take "${person[@]}" "${as_json[@]}" --data '{"postman":"pat"}'
equal "the letter taken" '[["first",1]]' "$(jq -c 'map([.text, .attempt])' "$work/body")"
letter=$(json '.[0].id')
call 200 POST /letters/take "${person[@]}" "${as_json[@]}" --data '{"postman":"sam"}'
equal "the letters of a busy street" 0 "$(json length)"
call 409 POST /letters/report "${person[@]}" "${as_json[@]}" --data "{\"postman\":\"sam\",\"id\":\"$letter\"}"
equal "the report of another postman" queue.not_taken "$(json .code)"
call 204 POST /letters/report "${person[@]}" "${as_json[@]}" --data "{\"postman\":\"pat\",\"id\":\"$letter\"}"
call 200 POST /letters/take "${person[@]}" "${as_json[@]}" --data '{"postman":"sam"}'
equal "the next letter" '[["second",1]]' "$(jq -c 'map([.text, .attempt])' "$work/body")"

# A command for a client that is no device: sent to an account, taken by it, reported, and its result read in its type.
call 200 GET /whoami "${person[@]}"
till=$(json .userId)
call 200 POST /tills/open "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg till "$till" '{till: $till, reason: "change"}')"
opening=$(jq -r . "$work/body")
call 200 POST /tills/ask "${person[@]}" "${as_json[@]}" --data '{}'
equal "the till's command" "[[\"$opening\",\"till.open\",{\"reason\":\"change\"}]]" "$(jq -c 'map([.id, .name, .arguments])' "$work/body")"
call 409 GET "/tills/opened?command=$opening" "${person[@]}"
call 200 POST /tills/ask "${person[@]}" "${as_json[@]}" \
  --data "$(jq -cn --arg id "$opening" '{outcome: {id: $id, state: "Succeeded", result: {cash: 120.5}}}')"
equal "the till without a command" 0 "$(json length)"
call 200 GET "/tills/opened?command=$opening" "${person[@]}"
equal "the till's result" 120.5 "$(json .cash)"

# The journal as a stream of events, for a browser that has a position and gets the entries of one key behind it.
curl -sN --max-time 3 "${person[@]}" "$base/notes/two/stream?after=0" >"$work/events" || true
grep -q '^data: {"copies":2}$' "$work/events" || fail "the stream of the journal: $(head -c 2000 "$work/events")"
call 409 GET "/notes/two/stream?after=99" "${person[@]}"

# ASP.NET Core Identity on the SQL session: an account with a role, claims and a passkey signs in with its password, two wrong
# ones lock it out, and a second one of the same name is refused.
secret="Aa1!$(openssl rand -hex 16)"
account=$(jq -cn --arg password "$secret" '{name: "grace", password: $password, displayName: "Grace"}')
call 200 POST /members "${person[@]}" "${as_json[@]}" --data "$account"
call 409 POST /members "${person[@]}" "${as_json[@]}" --data "$account"
call 200 POST /members/sign-in "${person[@]}" "${as_json[@]}" --data "$account"
equal "the member" \
  '["Succeeded","Grace",["editors"],["pages.read","pages.write"],["pages.read","pages.write"],3]' \
  "$(jq -c '[.outcome, .name, .roles, .permissions, .stored, .passkeySignCount]' "$work/body")"
header Set-Cookie | grep -q '^\.AspNetCore\.Identity\.Application=' || fail "the cookie of the sign-in"
for outcome in Failed LockedOut; do
  call 200 POST /members/sign-in "${person[@]}" "${as_json[@]}" --data '{"name":"grace","password":"wrong"}'
  equal "a wrong password" "$outcome" "$(json .outcome)"
done
call 200 POST /members/sign-in "${person[@]}" "${as_json[@]}" --data "$account"
equal "the right password of a locked account" LockedOut "$(json .outcome)"

# What was done to the device, from the audit trail: the list, one entry, and the file of the day.
call 200 POST /rpc/auditTrail.list "${person[@]}" "${as_json[@]}" --data '{"filter":{"action":"devices.block","outcome":"Succeeded"}}'
equal "who blocked the device" "[\"ada\",\"$device_id\"]" "$(jq -c '.items[-1] | [.userId, .resourceId]' "$work/body")"
entry=$(json '.items[-1].id')
call 200 POST /rpc/auditTrail.get "${person[@]}" "${as_json[@]}" --data "$(jq -cn --arg id "$entry" '{id: $id}')"
equal "the entry" "[\"$entry\",\"NotSealed\"]" "$(jq -c '[.item.id, .seal.state]' "$work/body")"
day=$(jq -rn '"from=\(now - 86400 | todate)&before=\(now + 86400 | todate)"')
call 200 GET "/audit-trail/export?$day&action=devices.block" "${person[@]}"
equal "the type of the export" 'text/csv; charset=utf-8' "$(header Content-Type)"
[[ $(header Content-Disposition) == *'audit-trail-'*'.csv'* ]] || fail "the name of the export: $(header Content-Disposition)"
grep -q "^$entry,.*,devices.block,Devices,ada,devices,$device_id," "$work/body" || fail "the export: $(cat "$work/body")"
call 400 GET "/audit-trail/export?action=devices.block" "${person[@]}"
equal "an export without a time" audit_trail.invalid_range "$(json .code)"

# The settings: described for a form from the metadata of their types, checked, changed for who saw the latest version, and
# in the audit trail.
call 200 POST /rpc/settings.list "${person[@]}" "${as_json[@]}" --data '{"search":"NOTES:"}'
equal "the settings" \
  '[["notes:copies","Notes","Integer","1","9",2,"Default"],["notes:paper","Notes","Record",null,null,null,"Default"]]' \
  "$(jq -c '[.settings[] | [.key, .module, .field.kind, .field.minimum, .field.maximum, .value, .source]]' "$work/body")"
equal "the members of the record" \
  '[["tray",true,20,"As the printer names it."],["gramsPerSquareMetre",false,null,null]]' \
  "$(jq -c '[.settings[1].field.members[] | [.name, .isRequired, .maxLength, .description]]' "$work/body")"
call 200 POST /rpc/settings.set "${person[@]}" "${as_json[@]}" --data '{"key":"notes:copies","value":3,"version":0}'
equal "the setting" '[3,"Store",1]' "$(jq -c '[.value, .source, .version]' "$work/body")"
call 409 POST /rpc/settings.set "${person[@]}" "${as_json[@]}" --data '{"key":"notes:copies","value":4,"version":0}'
call 400 POST /rpc/settings.set "${person[@]}" "${as_json[@]}" --data '{"key":"notes:copies","value":10,"version":1}'
equal "a value over the limit" '["settings.invalid_value",["value"]]' "$(jq -c '[.code, (.errors | keys)]' "$work/body")"
call 400 POST /rpc/settings.set "${person[@]}" "${as_json[@]}" \
  --data '{"key":"notes:paper","value":{"tray":"A tray with a very long name"},"version":0}'
equal "a member over its limit" '["value.tray"]' "$(jq -c '.errors | keys' "$work/body")"
call 200 POST /rpc/settings.reset "${person[@]}" "${as_json[@]}" --data '{"key":"notes:copies","version":1}'
equal "the setting after the reset" '[2,"Default",0]' "$(jq -c '[.value, .source, .version]' "$work/body")"
call 200 POST /rpc/auditTrail.list "${person[@]}" "${as_json[@]}" --data '{"filter":{"action":"settings.set","outcome":"Succeeded"}}'
equal "who changed the setting" '["ada","notes:copies"]' "$(jq -c '.items[-1] | [.userId, .resourceId]' "$work/body")"
# A mail: stored protected with the command, sent once whatever was asked twice, and its receipt read until it is final.
invitation='{"to":"grace@example.com","link":"https://aot.test/join?code=4711"}'
call 200 POST /invitations "${person[@]}" "${as_json[@]}" --data "$invitation"
mail=$(json .)
call 200 POST /invitations "${person[@]}" "${as_json[@]}" --data "$invitation"
equal "the same invitation again" "$mail" "$(json .)"
for _ in $(seq 1 150); do
  call 200 GET "/invitations/$mail" "${person[@]}"
  [[ $(json .) == Sent ]] && break
  sleep 0.2
done
equal "the state of the mail" Sent "$(json .)"
equal "the mail at the relay" \
  "$(jq -cn --arg key "$mail" '["/relay/emails", $key, "Bearer smoke", "grace@example.com", "Open https://aot.test/join?code=4711"]')" \
  "$(jq -c '[.path, .key, .authorization, .mail.to, .mail.text]' "$work/taken-mail")"

call 200 POST /rpc/mail.list "${person[@]}" "${as_json[@]}" --data '{"filter":{"state":"Sent"}}'
equal "the mail as an operator sees it" "[\"$mail\",\"grace@example.com\",true,null]" \
  "$(jq -c '.items[0] | [.id, .recipient, .confidential, .subject]' "$work/body")"

# A mail of ASP.NET Core Identity goes the same way.
call 204 POST /members/forgot-password "${person[@]}" "${as_json[@]}" --data '{"name":"grace","email":"grace.h@example.com"}'
for _ in $(seq 1 150); do
  [[ $(jq -r .mail.to "$work/taken-mail") == grace.h@example.com ]] && break
  sleep 0.2
done
equal "the mail of Identity at the relay" '["grace.h@example.com","Reset your password",true]' \
  "$(jq -c '[.mail.to, .mail.subject, (.mail.html | startswith("<a href=\"https://aot.test/reset?code="))]' "$work/taken-mail")"

# A webhook: a server inside the network that no setting names is refused, and one that is named gets the event, signed with the secret
# the operation answered.
call 400 POST /rpc/webhooks.endpoints.create "${person[@]}" "${as_json[@]}" \
  --data '{"url":"https://10.0.0.5/hook","description":"Inside","eventTypes":["sale.closed"]}'
equal "an address inside the network" webhooks.invalid_url "$(json .code)"
call 200 POST /rpc/webhooks.eventTypes.list "${person[@]}" "${as_json[@]}" --data '{}'
equal "the event types" '[["sale.closed","A sale was closed.","Sales",true]]' \
  "$(jq -c '.items | map([.name, .description, .module, .canBeChosen])' "$work/body")"
call 200 POST /rpc/webhooks.endpoints.create "${person[@]}" "${as_json[@]}" \
  --data "{\"url\":\"https://localhost:$webhook_port/hook\",\"description\":\"Customer\",\"eventTypes\":[\"sale.closed\"]}"
endpoint=$(json .endpoint.id)
webhook_secret=$(json .secret)
call 200 POST /rpc/webhooks.endpoints.test "${person[@]}" "${as_json[@]}" --data "{\"id\":\"$endpoint\"}"
if [[ $(uname) == Linux ]]; then
  equal "the test of the endpoint" '[true,204,null]' "$(jq -c '[.wasTaken, .status, .problem]' "$work/body")"
  call 200 POST /sales "${person[@]}" "${as_json[@]}" --data '{"total":12.5}'
  sale=$(json .)
  for _ in $(seq 1 150); do
    call 200 POST /rpc/webhooks.deliveries.list "${person[@]}" "${as_json[@]}" --data '{}'
    [[ $(json '.items[0].state') == Delivered ]] && break
    sleep 0.2
  done
  equal "the delivery" '["sale.closed","Delivered",1,204]' "$(jq -c '.items[0] | [.eventType, .state, .attempts, .lastStatus]' "$work/body")"
  python3 - "$work/taken-webhook" "$webhook_secret" "$sale" "$(json '.items[0].eventId')" <<'PYTHON' || fail "the webhook: $(cat "$work/taken-webhook")"
import base64, hashlib, hmac, json, sys
taken = json.load(open(sys.argv[1]))
headers, body = taken["headers"], json.loads(taken["body"])
signed = f"{headers['webhook-id']}.{headers['webhook-timestamp']}.{taken['body']}".encode()
key = base64.b64decode(sys.argv[2].removeprefix("whsec_"))
assert headers["webhook-signature"] == "v1," + base64.b64encode(hmac.new(key, signed, hashlib.sha256).digest()).decode()
assert (taken["path"], headers["webhook-id"], body["type"]) == ("/hook", sys.argv[4], "sale.closed")
assert body["data"] == {"saleId": sys.argv[3], "total": 12.5}
PYTHON
else
  equal "the test of the endpoint" '[false,null,"Certificate"]' "$(jq -c '[.wasTaken, .status, .problem]' "$work/body")"
fi
call 204 POST /rpc/webhooks.endpoints.delete "${person[@]}" "${as_json[@]}" --data "{\"id\":\"$endpoint\"}"

# A webhook of a shop, signed as Standard Webhooks says: one of somebody else is refused without a word, and one that comes twice sends one
# mail, whose text is the body as it was sent.
order='{ "type": "order.placed",  "data": { "customer": "Grüße ✓" } }'
sign() { # sign ID BODY
  python3 - "$shop_secret" "$1" "$2" <<'PYTHON'
import base64, hashlib, hmac, sys, time
secret, id, body = sys.argv[1:]
now = str(int(time.time()))
signature = hmac.new(base64.b64decode(secret.removeprefix("whsec_")), f"{id}.{now}.{body}".encode(), hashlib.sha256).digest()
print(f"webhook-id: {id}\nwebhook-timestamp: {now}\nwebhook-signature: v1,{base64.b64encode(signature).decode()}")
PYTHON
}
sign order-1 "$order" >"$work/signed"
call 401 POST /webhooks/shop "${as_json[@]}" -H @"$work/signed" --data-binary "$order "
[[ ! -s $work/body ]] || fail "the refusal of a webhook says something: $(cat "$work/body")"
call 404 POST /webhooks/other "${as_json[@]}" -H @"$work/signed" --data-binary "$order"
for _ in 1 2; do call 200 POST /webhooks/shop "${as_json[@]}" -H @"$work/signed" --data-binary "$order"; done
for _ in $(seq 1 150); do
  [[ $(jq -r .mail.to "$work/taken-mail") == office@example.com ]] && break
  sleep 0.2
done
equal "the mail about the order" "$(jq -cn --arg order "$order" '["order.placed", $order]')" "$(jq -c '[.mail.subject, .mail.text]' "$work/taken-mail")"
call 200 POST /rpc/mail.list "${person[@]}" "${as_json[@]}" --data '{"filter":{"recipient":"office@example.com"}}'
equal "the mails about the order" 1 "$(json '.items | length')"

# A generic contract type: the generated metadata sets the init-only members of a page and writes them again.
page='{"items":[{"id":"0199a1c4-0000-7000-8000-000000000001","name":"North"}],"page":2,"size":1,"total":3,"hasNext":true,"hasPrevious":true}'
call 200 POST /pages/echo "${person[@]}" "${as_json[@]}" --data "{\"page\":$page}"
equal "the page" "$(jq -cS . <<<"$page")" "$(jq -cS . "$work/body")"

# A search field and a vector column: a place is found by a part of its name, by a similar word, and by its neighbours.
call 204 POST /places "${person[@]}" "${as_json[@]}" --data '{"name":"Müller Straßenbau GmbH","embedding":[1,0,0]}'
call 204 POST /places "${person[@]}" "${as_json[@]}" --data '{"name":"Jäger AG","embedding":[0,1,0.5]}'
call 200 GET "/places/search?search=strassenb+mueller" "${person[@]}"
equal "the search" '[["Müller Straßenbau GmbH"],1,false]' "$(jq -c '[[.items[].name], .total, .similar]' "$work/body")"
call 200 GET "/places/search?search=strassenbua" "${person[@]}"
equal "the similar words" '[["Müller Straßenbau GmbH"],1,true]' "$(jq -c '[[.items[].name], .total, .similar]' "$work/body")"
call 200 POST /places/near "${person[@]}" "${as_json[@]}" --data '{"embedding":[0,1,0]}'
equal "the neighbours" '[["Jäger AG",[0,1,0.5]],["Müller Straßenbau GmbH",[1,0,0]]]' "$(jq -c 'map([.name, .embedding])' "$work/body")"
# A cached query (spec 0150): the answer is read once, and again when the command that changes it has committed, on this node and on a
# second one that kept it as well. That one is asked for a current answer, which waits for everything that was committed before.
price() { # price CENTS [ADDRESS] [curl options...]: sets $reading, which run of the handler the answer comes from
  local cents=$1 address=${2:-$base}
  shift; [[ $# -gt 0 ]] && shift
  curl -fsS "$address/prices/tea" -o "$work/body" "${person[@]}" "$@" || fail "the price at $address"
  equal "the price at $address" "$cents" "$(json .cents)"
  reading=$(json .reading)
}
# A node keeps answers once it hears the others, and it begins to listen with the first cached query: a moment later on a slow machine.
kept_price() { # kept_price CENTS [ADDRESS]: sets $reading, which run of the handler the kept answer comes from
  local first
  for _ in $(seq 1 100); do
    price "$@"; first=$reading
    price "$@"; [[ $reading == "$first" ]] && return
    sleep 0.1
  done
  fail "the node at ${2:-$base} keeps no answer"
}
set_price() { call 204 POST /prices "${person[@]}" "${as_json[@]}" --data "{\"item\":\"tea\",\"cents\":$1}"; }
set_price 300
kept_price 300; first=$reading
set_price 350
price 350; [[ $reading != "$first" ]] || fail "the changed price comes from the old answer"
other="http://127.0.0.1:$other_port"
env 'Logging__LogLevel__Microsoft.AspNetCore=Warning' ASPNETCORE_URLS="$other" "$binary" >"$work/other.log" 2>&1 &
second=$!
pids+=("$second")
for _ in $(seq 1 100); do curl -fsS "$other/healthz" >/dev/null 2>&1 && break; sleep 0.2; done
kept_price 350 "$other"
set_price 400
price 400 "$other" -H 'Cache-Control: no-cache'
kill "$second" && wait "$second" || fail "the second node did not stop cleanly: $(tail -5 "$work/other.log")"
if grep -E '^(fail|crit):|Exception' "$work/other.log" >&2; then fail "the second node logged an error"; fi

# The rate limit of an operation: whoever tries codes is refused after twenty calls, before the request is read.
for _ in $(seq 1 21); do
  status=$(curl -sS -X POST "$base/devices/pair" -o "$work/body" -D "$work/headers" -w '%{http_code}' "${as_json[@]}" --data '{"code":"AAAAAAAA","token":"x"}')
  [[ $status == 429 ]] && break
done
call 429 POST /devices/pair "${as_json[@]}" --data 'not read'
equal "the refused call" rate_limited "$(json .code)"
[[ $(header Retry-After) =~ ^[0-9]+$ && $(header Retry-After) == "$(json .data.retryAfterSeconds)" ]] || fail "the wait: $(header Retry-After)"

if grep -E '^(fail|crit):|Exception' "$log" >/dev/null; then fail "the binary logged an error"; fi
echo "Elarion.AotHost smoke test passed against $binary"
