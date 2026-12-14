#!/usr/bin/env python3
"""Computes the manifest hash that BTCPay Server's plugin directory asks a signed release to sign.

The directory (the Plugin Builder) keeps six values of a build's manifest: Identifier, Name, Version,
Description, SystemPlugin and Dependencies (each dependency with its Identifier and Condition). For
a release it writes them as indented JSON, the properties sorted by name, takes the SHA-256 of that
text and shows it as lower-case hex. The detached signature it checks is one over those 64
characters, without a line break.

This script rebuilds that text from the manifest file BTCPay Server's packer writes
(<plugin>.btcpay.json), so that the hash can be signed without opening the directory's page. The hash
depends on the six values alone, not on the package's bytes, so it is the same for the directory's
own build of the same commit.

It is strict on purpose: it accepts only values whose JSON text is the same in every tool that
writes it (printable ASCII, no dates), and stops with a message on anything else. A wrong hash does
no harm (the directory refuses the signature), but it should never go unnoticed.

Usage:
  plugin-manifest-hash.py MANIFEST.json            print the hash
  plugin-manifest-hash.py MANIFEST.json --text     print the text that is hashed
  plugin-manifest-hash.py MANIFEST.json --write DIR
                                                    also write DIR/manifest-<first 7>.txt, the file
                                                    the directory's "Sign and Release" window offers
  plugin-manifest-hash.py --self-test              check the script against known answers
"""

import hashlib
import json
import os
import re
import sys

# The only forms of a BTCPay Server condition the directory accepts when it builds a plugin.
BTCPAY_CONDITION = re.compile(r"^\s*>=\s*(\d+(?:\.\d+){0,3})\s*(?:&&\s*<=\s*(\d+(?:\.\d+){0,3})\s*)?$")
VERSION = re.compile(r"^\d+(?:\.\d+){0,3}$")
# Text a JSON reader may turn into a date, which would be written back in another form.
DATE_LIKE = re.compile(r"^\d{4}-\d{2}-\d{2}T|^/Date\(")
INT32_MAX = 2**31 - 1


class ManifestError(Exception):
    pass


def _text(value, what):
    if not isinstance(value, str):
        raise ManifestError(f"{what} must be a text value.")
    if any(not (" " <= c <= "~") for c in value):
        raise ManifestError(f"{what} holds a character outside printable ASCII. "
                            "Extend and check this script before signing such a manifest.")
    if DATE_LIKE.search(value):
        raise ManifestError(f"{what} looks like a date. Check this script before signing such a manifest.")
    return value


def _quoted(value):
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def _version(value, what):
    value = _text(value, what)
    if not VERSION.match(value):
        raise ManifestError(f"{what} must be one to four numbers separated by dots, but is '{value}'.")
    parts = [int(part) for part in value.split(".")]
    if any(part > INT32_MAX for part in parts):
        raise ManifestError(f"{what} holds a number that is too large.")
    # The directory reads the numbers and joins them again: 2.00.0 becomes 2.0.0.
    return ".".join(str(part) for part in parts)


def canonical_text(manifest):
    """The text the directory hashes, for a manifest read from the packer's JSON."""
    if not isinstance(manifest, dict):
        raise ManifestError("The manifest must be a JSON object.")
    for key in ("Identifier", "Name", "Version", "Description", "SystemPlugin", "Dependencies"):
        if key not in manifest:
            raise ManifestError(f"The manifest has no {key}.")

    identifier = _text(manifest["Identifier"], "Identifier")
    name = _text(manifest["Name"], "Name")
    version = _version(manifest["Version"], "Version")
    description = _text(manifest["Description"], "Description")
    system_plugin = manifest["SystemPlugin"]
    if not isinstance(system_plugin, bool):
        raise ManifestError("SystemPlugin must be true or false.")
    dependencies = manifest["Dependencies"]
    if not isinstance(dependencies, list):
        raise ManifestError("Dependencies must be a list.")

    btcpay_conditions = 0
    lines = ["{"]
    if dependencies:
        lines.append('  "Dependencies": [')
        for index, dependency in enumerate(dependencies):
            if not isinstance(dependency, dict) or "Identifier" not in dependency or "Condition" not in dependency:
                raise ManifestError("Every dependency needs an Identifier and a Condition.")
            dependency_id = _text(dependency["Identifier"], "A dependency's Identifier")
            condition = _text(dependency["Condition"], "A dependency's Condition")
            if dependency_id == "BTCPayServer":
                btcpay_conditions += 1
                match = BTCPAY_CONDITION.match(condition)
                if not match:
                    raise ManifestError("The BTCPayServer condition must be '>= min' or '>= min && <= max'; "
                                        f"the directory refuses to build '{condition}'.")
                if match.group(2) and _as_numbers(match.group(2)) < _as_numbers(match.group(1)):
                    raise ManifestError("The highest BTCPay Server version is below the lowest one.")
            # The directory keeps the two values in this order (shorter name first).
            lines.append("    {")
            lines.append(f'      "Condition": {_quoted(condition)},')
            lines.append(f'      "Identifier": {_quoted(dependency_id)}')
            lines.append("    }," if index + 1 < len(dependencies) else "    }")
        lines.append("  ],")
    else:
        lines.append('  "Dependencies": [],')
    if btcpay_conditions > 1:
        raise ManifestError("The manifest has more than one BTCPayServer condition; the directory refuses to build it.")
    lines.append(f'  "Description": {_quoted(description)},')
    lines.append(f'  "Identifier": {_quoted(identifier)},')
    lines.append(f'  "Name": {_quoted(name)},')
    lines.append(f'  "SystemPlugin": {"true" if system_plugin else "false"},')
    lines.append(f'  "Version": {_quoted(version)}')
    lines.append("}")
    return "\n".join(lines)


def _as_numbers(version):
    parts = [int(part) for part in version.split(".")]
    return parts + [0] * (4 - len(parts))


def manifest_hash(manifest):
    return hashlib.sha256(canonical_text(manifest).encode("utf-8")).hexdigest()


# Known answers. Each was computed with the directory's own code (its manifest reader, its
# database's JSON type and its hashing helper) for a manifest in the packer's form.
SELF_TESTS = [
    (
        '{"Identifier":"BTCPayServer.Plugins.Example","Name":"Example","Version":"1.2.3",'
        '"Description":"An example: plain text, with \'quotes\' & signs <like> these / those.",'
        '"SystemPlugin":false,"Dependencies":[{"Identifier":"BTCPayServer","Condition":"\\u003E=2.5.0"}]}',
        "88b566c3fe025ac4d62098289ea9ec56bfdea64ca26cf2418a6f37ec15d59492",
    ),
    (
        '{"Identifier":"BTCPayServer.Plugins.Example","Name":"Example","Version":"2.00.0.0",'
        '"Description":"Two dependencies, one with a highest version.","SystemPlugin":true,'
        '"Dependencies":[{"Identifier":"BTCPayServer","Condition":">= 2.5.0 && <= 2.6.0"},'
        '{"Identifier":"BTCPayServer.Plugins.Other","Condition":">=1.0"}]}',
        "dc145f1600c0e3140c0582e80965e4da1918b1a0f15311d1d75cfba383e973e7",
    ),
    (
        '{"Identifier":"X.Z","Name":"None","Version":"7","Description":"No dependencies at all.",'
        '"SystemPlugin":false,"Dependencies":[]}',
        "8a1385d792582981f70a25556dcd3ae85aa25041b9eb52ca08c0d9af6c6f8cb5",
    ),
]


def self_test():
    for text, expected in SELF_TESTS:
        actual = manifest_hash(json.loads(text))
        if actual != expected:
            raise ManifestError(f"Self-test failed: expected {expected}, got {actual}.")
    for broken in (
        '{"Identifier":"A","Name":"B","Version":"1.x","Description":"C","SystemPlugin":false,"Dependencies":[]}',
        '{"Identifier":"A","Name":"B","Version":"1.0","Description":"C\\u00e9","SystemPlugin":false,"Dependencies":[]}',
        '{"Identifier":"A","Name":"B","Version":"1.0","Description":"C","SystemPlugin":false,'
        '"Dependencies":[{"Identifier":"BTCPayServer","Condition":"2.5.0"}]}',
    ):
        try:
            manifest_hash(json.loads(broken))
        except ManifestError:
            continue
        raise ManifestError("Self-test failed: a manifest that must be refused was accepted.")


def main(arguments):
    if arguments == ["--self-test"]:
        self_test()
        print("ok")
        return 0
    if not arguments or arguments[0].startswith("-"):
        sys.stderr.write(__doc__)
        return 2
    path, options = arguments[0], arguments[1:]
    with open(path, encoding="utf-8") as file:
        manifest = json.load(file)
    text = canonical_text(manifest)
    digest = hashlib.sha256(text.encode("utf-8")).hexdigest()
    if options == ["--text"]:
        print(text)
    elif len(options) == 2 and options[0] == "--write":
        target = os.path.join(options[1], f"manifest-{digest[:7]}.txt")
        # Exactly the 64 characters: the directory checks the signature over them, without a line break.
        with open(target, "w", encoding="ascii", newline="") as file:
            file.write(digest)
        print(digest)
    elif not options:
        print(digest)
    else:
        sys.stderr.write(__doc__)
        return 2
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except (ManifestError, OSError, ValueError) as error:
        sys.stderr.write(f"plugin-manifest-hash: {error}\n")
        sys.exit(1)
