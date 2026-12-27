#!/usr/bin/env bash
# Runs the firmware in QEMU against the sample's binary, from the first setup to an update that fails: it pairs, sends
# readings, takes a configuration, blinks, says what it measures now, comes back after the server was away with the readings of the time between, installs
# a release, undoes one that crashes, and stays away when it is blocked.
#
#   emulator/run.sh <EdgeTelemetry.Api> <folder of build.sh>
#
# ConnectionStrings__Telemetry names an empty database on a TimescaleDB server. QEMU is the command, qemu-system-xtensa
# unless set. Needs curl and jq. Takes some minutes.
set -euo pipefail

binary=${1:?usage: run.sh <path to EdgeTelemetry.Api> <folder of build.sh>}
folder=$(cd "${2:?the folder that build.sh wrote}" && pwd)
: "${ConnectionStrings__Telemetry:?set ConnectionStrings__Telemetry to an empty database on a TimescaleDB server}"
port=${PORT:-5244}
base="http://127.0.0.1:$port"
work=$(mktemp -d)
console="$work/console" # what the device prints
log="$work/host.log"
host='' emulator=''

cleanup() {
  exec 3>&- || true
  for pid in $emulator $host; do kill "$pid" 2>/dev/null || true; done
  wait 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  echo "--- the device" >&2
  tail -200 "$console" >&2 || true
  echo "--- the server" >&2
  tail -50 "$log" >&2 || true
  exit 1
}

start_host() {
  ASPNETCORE_URLS="http://0.0.0.0:$port" Telemetry__OperatorKey=emulator \
    Telemetry__ReleaseKey="$(cat "$folder/release-key.pub.pem")" "$binary" >>"$log" 2>&1 &
  host=$!
  for _ in $(seq 1 100); do
    curl -fsS "$base/healthz" >/dev/null 2>&1 && return
    kill -0 "$host" 2>/dev/null || fail "the server exited before it served"
    sleep 0.2
  done
  fail "the server did not answer /healthz"
}

call() { # call METHOD PATH [curl arguments]: sends a request as the operator and prints the body
  local method=$1 path=$2 answer
  shift 2
  answer=$(curl -sS -X "$method" "$base$path" -H 'X-Operator-Key: emulator' -H 'content-type: application/json' -w '\n%{http_code}' "$@")
  [[ ${answer##*$'\n'} == 200 ]] || fail "$method $path: ${answer}"
  printf '%s' "${answer%$'\n'*}"
}

says() { # says TEXT [SECONDS] [TIMES]: waits until the device printed the text
  for _ in $(seq 1 $((${2:-60} * 2))); do
    [[ $(grep -c -F "$1" "$console") -ge ${3:-1} ]] && return
    kill -0 "$emulator" 2>/dev/null || fail "the emulator ended"
    sleep 0.5
  done
  fail "the device did not say '$1' within ${2:-60} seconds"
}

becomes() { # becomes WHAT SECONDS FILTER METHOD PATH [curl arguments]: asks until the jq filter is true
  local what=$1 seconds=$2 filter=$3 answer=''
  shift 3
  for _ in $(seq 1 "$seconds"); do
    answer=$(call "$@")
    jq -e "$filter" >/dev/null <<<"$answer" && return
    sleep 1
  done
  fail "$what: $answer"
}

type_in() { printf '%s\r' "$1" >&3; }

emulate() {
  # Each restart of the device ends QEMU, and the next one starts from the flash alone. A restart inside QEMU keeps the
  # interrupts of the timers, which a chip clears, and firmware that starts after a crash then crashes as well.
  local running=''
  trap 'kill "$running" 2>/dev/null || true; wait "$running" 2>/dev/null || true; exit 0' TERM
  while true; do
    "${qemu[@]}" -no-reboot -M esp32 -m 4M -nographic -serial stdio -monitor none -nic user,model=open_eth \
      -drive "file=$work/flash.bin,if=mtd,format=raw" -drive "file=$work/efuse.bin,if=none,format=raw,id=efuse" \
      -global driver=nvram.esp32.efuse,property=drive,value=efuse \
      -global driver=timer.esp32.timg,property=wdt_disable,value=true <"$work/keyboard" &
    running=$!
    wait "$running"
  done
}

start_host
cp "$folder/flash.bin" "$folder/efuse.bin" "$work/"
mkfifo "$work/keyboard"
read -ra qemu <<<"${QEMU:-qemu-system-xtensa}"
emulate >"$console" 2>&1 &
emulator=$!
exec 3>"$work/keyboard"

echo "The first setup, on the console"
says 'version 1.0.0, number 1, edge-esp32' 120
says 'sensor>'
registered=$(call POST /devices --data '{"name":"Emulated","place":"CI","intervalSeconds":60}')
id=$(jq -r .deviceId <<<"$registered")
this=$(jq -cn --arg id "$id" '{id: $id}')
type_in "server http://10.0.2.2:$port/device"
sleep 2
type_in "pair $(jq -r .code <<<"$registered")"
says "paired as $id"
becomes "the device and its status" 120 '.device.softwareVersion == "1.0.0" and .device.presence == "Online" and .status.signal == -50' \
  POST /rpc/devices.get --data "$this"
becomes "its first readings" 60 '.readings >= 2' GET "/devices/$id/overview"

echo "A new interval and a command"
call POST /devices/change \
  --data "$(jq -cn --arg id "$id" '{deviceId: $id, place: "CI", mount: "Indoor", intervalSeconds: 1, version: 1}')" >/dev/null
becomes "readings every second" 60 '.readings >= 20' GET "/devices/$id/overview"
command=$(call POST /devices/identify --data "$(jq -cn --arg id "$id" '{deviceId: $id, seconds: 2}')")
becomes "the light" 60 ".items[] | select(.id == $command) | .state == \"Succeeded\"" POST /rpc/devices.commands.list --data "$this"

echo "A question"
becomes "what it measures now" 5 '.signal == -50 and .freeMemory > 0' GET "/devices/$id/now"

echo "The server goes away and comes back"
kill "$host"
wait "$host" 2>/dev/null || true
says 'no link, the next attempt'
sleep 2
from=$(date -u +%Y-%m-%dT%H:%M:%S)
sleep 5
to=$(date -u +%Y-%m-%dT%H:%M:%S)
start_host
becomes "the readings of the time between" 240 "[.[] | select(.recordedAt > \"$from\" and .recordedAt < \"$to\")] | length >= 3" \
  GET "/devices/$id/history?metric=signal&limit=1000"

echo "A release that works"
rollout() { # rollout FILE
  local release
  release=$(call POST /rpc/deviceUpdates.releases.add --data "@$folder/$1" | jq -r .id)
  call POST /rpc/deviceUpdates.rollouts.start --data "$(jq -cn --arg id "$release" '{releaseId: $id}')" >/dev/null
}
rollout release-1.1.0-esp32.json
says 'version 1.1.0, number 2, edge-esp32' 600
says 'the server answered: this firmware stays' 120
becomes "the update" 60 '.items[0].progress.updated == 1' POST /rpc/deviceUpdates.rollouts.list --data '{}'
becomes "the new version" 60 '.device.softwareVersion == "1.1.0"' POST /rpc/devices.get --data "$this"

echo "A release that crashes"
rollout release-1.2.0-esp32.json
says 'installing 1.2.0' 120
says 'version 1.1.0, number 2, edge-esp32' 600 2
becomes "the failed update" 120 '.items[0].progress.failed == 1' POST /rpc/deviceUpdates.rollouts.list --data '{}'
becomes "the old version" 60 '.device.softwareVersion == "1.1.0" and .device.presence == "Online"' POST /rpc/devices.get --data "$this"

echo "The device is blocked"
call POST /rpc/devices.block --data "$this" >/dev/null
says 'this device is blocked' 120

echo "The firmware did all of it."
