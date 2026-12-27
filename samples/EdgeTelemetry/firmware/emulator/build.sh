#!/usr/bin/env bash
# Builds what run.sh needs, in a shell with ESP-IDF and its QEMU (the image espressif/idf has both): a key pair, the flash of
# a device with version 1.0.0, a release 1.1.0 that works and a release 1.2.0 that crashes when it starts.
#
#   emulator/build.sh <folder>
#
# It puts the public key into main/, so do not build firmware for a device in the same copy of the repository afterwards.
set -euo pipefail

mkdir -p "${1:?usage: build.sh <folder>}"
out=$(cd "$1" && pwd)
cd "$(dirname "$0")/.."

openssl ecparam -name prime256v1 -genkey -noout -out "$out/release-key.pem"
openssl pkey -in "$out/release-key.pem" -pubout -out "$out/release-key.pub.pem"
cp "$out/release-key.pub.pem" main/

build() { # build VERSION NUMBER [sdkconfig]
  rm -f "$out/build/sdkconfig"
  idf.py -B "$out/build" -D "SDKCONFIG=$out/build/sdkconfig" -D IDF_TARGET=esp32 \
    -D "SDKCONFIG_DEFAULTS=sdkconfig.defaults;emulator/sdkconfig${3:+;$3}" -D "VERSION=$1" -D "NUMBER=$2" build
}

build 1.0.0 1
(cd "$out/build" && python -m esptool --chip esp32 merge-bin --output "$out/flash.bin" --pad-to-size 4MB @flash_args)
# The fuses of a chip, which say what it is; ESP-IDF has them for the emulator.
python - "$out/efuse.bin" <<'PYTHON'
import os, sys
sys.path.insert(0, os.path.join(os.environ["IDF_PATH"], "tools"))
from idf_py_actions.qemu_ext import QEMU_TARGETS
open(sys.argv[1], "wb").write(QEMU_TARGETS["esp32"].default_efuse)
PYTHON

release="$PWD/release.sh"
build 1.1.0 2
(cd "$out" && IMAGE=build/edge_sensor.bin "$release" release-key.pem 1.1.0 2 esp32)
build 1.2.0 3 emulator/sdkconfig.broken
(cd "$out" && IMAGE=build/edge_sensor.bin "$release" release-key.pem 1.2.0 3 esp32)
