# Firmware of an edge sensor

An ESP32 that is a device of the [EdgeTelemetry sample](../README.md), in C on ESP-IDF 6.1. It measures the strength of its own
signal and its free memory, so it needs no sensor. It pairs with a code, holds a link, sends its readings, takes its interval from
the server, blinks when it is told to, says at once what it measures when it is asked, and installs releases that you signed.

It is an example to read and to copy from, for whoever writes firmware against the
[device protocol](https://elarion.wimmesberger.dev/docs/reference/device-protocol). Elarion does not publish it as a component and
does not promise that it stays as it is.

**What was tested.** CI builds it for the ESP32 and the ESP32-C3, plays the protocol's test vectors against `components/device`, and
runs the whole firmware in Espressif's emulator against the sample's server: setup, readings, a lost server, an update and one that
fails. The emulator has no radio, and its server has no certificate. WLAN, TLS, the light and the real flash were not tested on a chip.

## Where to find what

| Section of the protocol page | Here |
| --- | --- |
| The messages, `hello`, reports, configuration, commands, calls in both directions | `components/device/device.c` |
| Pairing | `components/device/pairing.c`, and `pair` in `main/main.c` |
| When to come back, HTTP and close statuses | `components/device/returning.c` |
| New software: the manifest and its signature | `components/device/release.c` |
| New software: download, hash, trial and the way back | `main/update.c` |
| The WebSocket and the `POST` | `main/link.c` |

`components/device` includes no header of ESP-IDF and has no socket, clock or flash: it is told what arrived and says what to send. That
is why it can be tested without a chip, and why it is the part to copy. `main` is what a chip adds: `store.c` (flash), `wlan.c`,
`console.c` (setup), `readings.c`, `light.c`, and `main.c`, where one task acts on everything that happens.

## Run it

Make a key pair first, and keep the private one where your releases are built, never in the repository. The public one goes into the
firmware, which refuses every release without it, and into the server's setting `Telemetry:ReleaseKey`:

```bash
openssl ecparam -name prime256v1 -genkey -noout -out ~/edge-release-key.pem
openssl pkey -in ~/edge-release-key.pem -pubout -out main/release-key.pub.pem
```

A second public key in `main/spare-key.pub.pem` is for the day the first is lost. A key that you add later needs
`idf.py reconfigure flash`.

Start the [server](../README.md#run-it) so that your WLAN reaches it, for example with `--urls http://0.0.0.0:5217`. In a shell with
[ESP-IDF 6.1](https://docs.espressif.com/projects/esp-idf/en/v6.1/esp32/get-started/index.html), in this folder:

```bash
idf.py set-target esp32        # or esp32c3
idf.py menuconfig              # "Edge sensor": the GPIO of your light, and "Allow a server without TLS" for a server on your desk
idf.py flash monitor
```

`release.sh` builds from `sdkconfig.defaults` and does not see what menuconfig wrote. A choice that the devices keep after an update,
such as `CONFIG_SENSOR_LIGHT_GPIO=4`, belongs into that file.

Then on the console, with the code that `POST /devices` answered:

```text
sensor> wlan "My network" "the password"
sensor> server http://192.168.1.10:5217/device
sensor> pair K7QF-2M9D
```

`show` shows what is set. Nothing of this is in the image, so one image fits every device. Pairing again with a new code replaces the
credential and restarts the device; nothing else does, whatever the server answers.

## Update it

Build a release, add it, and start a rollout:

```bash
./release.sh ~/edge-release-key.pem 1.1.0 2 esp32
curl -H "X-Operator-Key: local-development-key" -H "content-type: application/json" \
  --data @release-1.1.0-esp32.json http://localhost:5217/rpc/deviceUpdates.releases.add
curl -H "X-Operator-Key: local-development-key" -H "content-type: application/json" \
  --data '{"releaseId":"<id of the answer>"}' http://localhost:5217/rpc/deviceUpdates.rollouts.start
```

The device checks the signature with its own key before it downloads anything, writes the image beside the running one, and starts it on
trial. The first answer of the server makes it permanent. Without one for ten minutes, or when it crashes, the bootloader goes back to
the old firmware, which reports that the update failed.

## Before you ship something like it

- **The flash is readable** by whoever holds the device, and with it the token and the WLAN password. ESP-IDF's
  [flash encryption](https://docs.espressif.com/projects/esp-idf/en/v6.1/esp32/security/flash-encryption.html) with encrypted NVS changes that.
- **The signature protects updates over the network**, not the chip: with a cable anybody can flash anything.
  [Secure boot](https://docs.espressif.com/projects/esp-idf/en/v6.1/esp32/security/secure-boot-v2.html) changes that, with a key of its own.
  The updates here work with and without it.
- **Leave TLS on.** Without it the token goes over the air as readable text.
- **The partition table cannot be updated** over the network. Decide on the two places for the firmware before the first device leaves.

## Test it

```bash
cd test && idf.py --preview set-target linux && idf.py build && ./build/device_test.elf   # the protocol, without a chip
```

The run in the emulator needs QEMU, which the image `espressif/idf` brings, and the published server; `emulator/build.sh` and
`emulator/run.sh` say how, and the job `Firmware` of `.github/workflows/ci.yml` does it.
