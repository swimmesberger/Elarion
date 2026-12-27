#!/usr/bin/env bash
# Builds a release of the firmware and signs it, or signs an image that was built already. In a shell with ESP-IDF:
#
#   ./release.sh ~/edge-release-key.pem 1.1.0 2 esp32                 builds for the ESP32 into build-esp32
#   IMAGE=some.bin ./release.sh ~/edge-release-key.pem 1.1.0 2 esp32  takes this image, built with -DVERSION=1.1.0 -DNUMBER=2
#
# It writes release-<version>-<target>.json, the body of the operation deviceUpdates.releases.add:
#
#   curl --fail-with-body -H "X-Operator-Key: $KEY" -H "content-type: application/json" \
#     --data @release-1.1.0-esp32.json https://<host>/rpc/deviceUpdates.releases.add
#
# The public half of the key has to be in main/ of the firmware that the devices run now, and of this one: firmware without it
# refuses every release after it, and only a cable helps then. A release is for one chip: give the images of two chips
# different versions and numbers.
set -euo pipefail

key=${1:?usage: release.sh <private key> <version> <number> <target>}
version=${2:?a version, for example 1.1.0}
number=${3:?a number that is higher than that of every release before}
target=${4:?a chip, for example esp32 or esp32c3}
here=$(cd "$(dirname "$0")" && pwd)

public=$(openssl pkey -in "$key" -pubout)
[[ -f $here/main/release-key.pub.pem ]] || { echo "main/release-key.pub.pem is missing: the devices could not be updated again" >&2; exit 1; }
[[ $public == "$(openssl pkey -pubin -in "$here/main/release-key.pub.pem")" ||
  (-f $here/main/spare-key.pub.pem && $public == "$(openssl pkey -pubin -in "$here/main/spare-key.pub.pem")") ]] ||
  { echo "$key is not the private half of a key in main/: the devices could not be updated again" >&2; exit 1; }

if [[ -z ${IMAGE:-} ]]; then
  build="$here/build-$target"
  # shellcheck disable=SC1091
  command -v idf.py >/dev/null || . "${IDF_PATH:?open a shell with ESP-IDF}/export.sh" >/dev/null
  idf.py -C "$here" -B "$build" -D "SDKCONFIG=$build/sdkconfig" -D "IDF_TARGET=$target" \
    -D "VERSION=$version" -D "NUMBER=$number" reconfigure build
  IMAGE="$build/edge_sensor.bin"
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
sha256=$(openssl dgst -sha256 -r "$IMAGE" | cut -d' ' -f1)
size=$(wc -c <"$IMAGE")
# The signature is of these bytes, so nothing may format them again.
printf '{"format":"elarion.device.release.v1","kind":"edge.sensor","version":"%s","number":%d,"models":["edge-%s"],"size":%d,"sha256":"%s"}' \
  "$version" "$number" "$target" "$size" "$sha256" >"$work/manifest"
openssl dgst -sha256 -sign "$key" -out "$work/signature" "$work/manifest"

out="release-$version-$target.json"
{
  printf '{"manifest":"%s","signature":"' "$(sed 's/"/\\"/g' "$work/manifest")"
  openssl base64 -A -in "$work/signature"
  printf '","image":{"contentType":"application/octet-stream","data":"'
  openssl base64 -A -in "$IMAGE"
  printf '"}}'
} >"$out"
echo "$out"
