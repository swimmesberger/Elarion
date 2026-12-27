#!/usr/bin/env python3
"""Writes releases.json, the test vectors of a release of device software, with openssl (needs Python 3 and OpenSSL).

A run makes new keys and forgets the private ones, so every signature in the file changes with each run.
"""

import base64
import hashlib
import json
import pathlib
import subprocess
import tempfile


def openssl(*arguments, given=b""):
    return subprocess.run(["openssl", *arguments], input=given, stdout=subprocess.PIPE, check=True).stdout


def key(folder, name):
    path = str(folder / name)
    openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", path)
    return path, openssl("pkey", "-in", path, "-pubout").decode()


def main():
    image = bytes(range(256)) * 4
    manifest = {
        "format": "elarion.device.release.v1", "kind": "greenhouse.valve", "version": "1.5.0", "number": 15,
        "models": ["valve-r3"], "size": len(image), "sha256": hashlib.sha256(image).hexdigest(),
    }

    def text(**changes):
        said = {**manifest, **changes}
        return json.dumps({name: value for name, value in said.items() if value is not None}, separators=(",", ":"), ensure_ascii=False)

    with tempfile.TemporaryDirectory() as made:
        folder = pathlib.Path(made)
        signing, public = key(folder, "key.pem")
        other, _ = key(folder, "other.pem")

        def case(name, installs, said, by=signing, signature=None):
            signed = signature if signature is not None else openssl("dgst", "-sha256", "-sign", by, given=said.encode())
            return {"name": name, "installs": installs, "manifest": said, "signature": base64.b64encode(signed).decode()}

        good = text()
        cases = [
            case("a release that fits", True, good),
            case("a release for every hardware model", True, text(models=None)),
            case("members a device does not know are ignored", True, text(notes="Fewer leaks – für alle.")),
            case("a manifest with spaces, which is signed as it is", True, json.dumps(manifest, indent=1)),
            case("signed by another key", False, good, by=other),
            case("a manifest that was changed after it was signed", False, text(number=16),
                 signature=openssl("dgst", "-sha256", "-sign", signing, given=good.encode())),
            case("a signature that is none", False, good, signature=b"not a signature"),
            case("an empty signature", False, good, signature=b""),
            case("another kind of device", False, text(kind="greenhouse.lamp")),
            case("other hardware", False, text(models=["valve-r2", "valve-r4"])),
            case("an older release", False, text(version="1.3.0", number=13)),
            case("the release it runs", False, text(version="1.4.2", number=14)),
            case("another image", False, text(sha256=hashlib.sha256(image[::-1]).hexdigest())),
            case("another size", False, text(size=len(image) + 1)),
            case("another format", False, text(format="elarion.device.release.v2")),
            case("a member twice", False, good[:-1] + ',"number":16}'),
            case("a number that is no whole number", False, text(number=15.5)),
            case("no JSON", False, good[:-1]),
            case("an array", False, "[" + good + "]"),
            case("a number of zero", False, text(number=0)),
            case("a number in quotes", False, text(number="15")),
            case("a number beyond 31 bits", False, text(number=2147483648)),
            case("no version", False, text(version=None)),
            case("an empty version", False, text(version="")),
            case("a version with a line break", False, text(version="1.5\n0")),
            case("half a character", False, good.replace("1.5.0", "\\ud800")),
            case("a digest in capitals", False, text(sha256=manifest["sha256"].upper())),
            case("a size of zero", False, text(size=0)),
            case("models that are no array", False, text(models="valve-r3")),
            case("a model that is no text", False, text(models=["valve-r3", 3])),
            case("a manifest that is too long", False, good + " " * 4096),
        ]

    file = {
        "about": "What a device checks before it installs a release (spec 0131). The device runs the release with the number "
                 "14 and has the public key built in; for each release the server offers the manifest and the signature, base64 "
                 "of DER, and serves the image. 'installs' says whether the device installs it.",
        "publicKey": public, "device": {"kind": "greenhouse.valve", "model": "valve-r3", "number": 14},
        "image": base64.b64encode(image).decode(), "releases": cases,
    }
    path = pathlib.Path(__file__).with_name("releases.json")
    path.write_text(json.dumps(file, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
