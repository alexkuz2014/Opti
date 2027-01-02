#!/usr/bin/env python3
"""Offline shape/identity gate for a future isolated Windows SCD qualification.

This never inspects the running host, launches EXEs, installs runtimes, restores
packages, contacts a service, or authorizes retention/publication. A structurally
consistent receipt is NOT authenticated proof that the described run happened.
"""

import argparse
import hashlib
import json
from pathlib import Path
import re
import sys

MAX_JSON = 128 * 1024
PIN_SCHEMA = "opti.scd.clean-host-pins.v1"
RECEIPT_SCHEMA = "opti.scd.clean-host-receipt.v1"
RESULT = "STRUCTURE_AND_PIN_MATCH_ONLY_NATIVE_PROOF_REVIEW_REQUIRED"
MISSING_HOST_CODES = {"0x80008083", "0x80008096"}
VARIANTS = {"ordinary", "dev"}


def need(condition, reason):
    if not condition:
        raise ValueError(reason)


def exact(obj, keys, reason):
    need(type(obj) is dict and obj.keys() == set(keys), reason)


def is_hex(value, length):
    return type(value) is str and re.fullmatch(r"[0-9a-f]{%d}" % length, value) is not None


def hash64(value, reason):
    need(is_hex(value, 64) and value != "0" * 64, reason)


def strict_json(raw):
    def pairs(items):
        data = {}
        for k, v in items:
            need(k not in data, "duplicate JSON key")
            data[k] = v
        return data

    need(type(raw) is bytes and 0 < len(raw) <= MAX_JSON, "receipt size")
    return json.loads(raw.decode("utf-8"), object_pairs_hook=pairs,
                      parse_constant=lambda _: need(False, "nonfinite JSON"))


def source_identity(obj):
    exact(obj, {"commit", "tree", "version", "sdk", "rid"}, "source fields")
    need(all(is_hex(obj[k], 40) and obj[k] != "0" * 40 for k in ("commit", "tree")), "source identity")
    need(type(obj["version"]) is str and re.fullmatch(r"2\.4\.\d+(?:-preview\.\d+)?", obj["version"]) is not None,
         "candidate version")
    need(type(obj["sdk"]) is str and re.fullmatch(r"10\.0\.\d+", obj["sdk"]) is not None
         and obj["rid"] == "win-x64", "SDK/RID")


def verify_pins(pins):
    exact(pins, {"schema", "source", "scdPackageSha256", "fddPackageSha256", "variants"}, "pin fields")
    need(pins["schema"] == PIN_SCHEMA, "pin schema")
    source_identity(pins["source"])
    hash64(pins["scdPackageSha256"], "SCD package digest")
    hash64(pins["fddPackageSha256"], "FDD package digest")
    need(pins["scdPackageSha256"] != pins["fddPackageSha256"], "separate package identities")
    exact(pins["variants"], VARIANTS, "variant pin set")
    payloads = []
    for variant in VARIANTS:
        p = pins["variants"][variant]
        exact(p, {"scdExeSha256", "fddExeSha256"}, "variant pin fields")
        for k in ("scdExeSha256", "fddExeSha256"):
            hash64(p[k], "variant binary digest")
            payloads.append(p[k])
    need(len(set(payloads)) == 4, "distinct variant and FDD/SCD binaries")


def only_true(obj, keys, reason):
    exact(obj, keys, reason)
    need(all(v is True for v in obj.values()), reason)


def runtime_absent(obj):
    # Absence requires complete read-only inventory of registration, known roots,
    # hostfxr and relevant environment. Unknown or access-denied must not pass.
    only_true(obj, {"inventoryComplete", "registeredHostAbsent", "coreFrameworksAbsent",
                    "desktopFrameworksAbsent", "alternateRootsAbsent", "hostfxrAbsent",
                    "runtimeResolutionOverridesAbsent"}, "complete runtime absence")


def negative_fdd(obj, expected):
    exact(obj, {"exeSha256", "heldProcessExitObserved", "exitCodeHex", "hostDiagnostic", "appEntryReached"},
          "FDD negative control fields")
    need(obj["exeSha256"] == expected and obj["heldProcessExitObserved"] is True
         and obj["appEntryReached"] is False, "exact FDD negative control")
    need(obj["exitCodeHex"] in MISSING_HOST_CODES and obj["hostDiagnostic"] == "missing-runtime-or-host",
         "FDD must fail with documented missing host/framework, not timeout or generic crash")


def verify_variant(row, pins, variant):
    exact(row, {"snapshotToken", "host", "runtimeBefore", "fddBefore", "scd", "fddAfter", "runtimeAfter"},
          "variant evidence fields")
    hash64(row["snapshotToken"], "anonymous snapshot token")
    host = row["host"]
    exact(host, {"isolatedFreshSnapshot", "networkIsolated", "nativeArch", "osFamily", "build",
                 "supportedEditionReviewed", "runtimeInstallerExecuted", "systemRuntimeChanged"}, "host fields")
    # This first qualification deliberately targets only the previously selected
    # native Windows 11 25H2 build family. It is not a general support matrix.
    need(host == {"isolatedFreshSnapshot": True, "networkIsolated": True, "nativeArch": "AMD64",
                  "osFamily": "Windows 11", "build": 26200, "supportedEditionReviewed": True,
                  "runtimeInstallerExecuted": False, "systemRuntimeChanged": False}
         and type(host["build"]) is int and all(type(host[k]) is bool for k in (
             "isolatedFreshSnapshot", "networkIsolated", "supportedEditionReviewed",
             "runtimeInstallerExecuted", "systemRuntimeChanged")), "isolated supported no-install host")
    runtime_absent(row["runtimeBefore"])
    runtime_absent(row["runtimeAfter"])
    p = pins["variants"][variant]
    negative_fdd(row["fddBefore"], p["fddExeSha256"])
    negative_fdd(row["fddAfter"], p["fddExeSha256"])
    scd = row["scd"]
    exact(scd, {"exeSha256", "sourceRevisionId", "variant", "appEntryReached", "mainWindowReady",
                "heldProcessExitObserved", "exitCode", "runtimePromptObserved", "installerLaunched",
                "nativeCaptureAvailable", "publicUpdateChannel", "experimentalNativeControlCompiledIn",
                "legacyDevRawExportEnabled", "extraction", "devReport"}, "SCD evidence fields")
    need(scd["exeSha256"] == p["scdExeSha256"] and scd["sourceRevisionId"] == pins["source"]["commit"]
         and scd["variant"] == variant and scd["appEntryReached"] is True and scd["mainWindowReady"] is True
         and scd["heldProcessExitObserved"] is True and type(scd["exitCode"]) is int and scd["exitCode"] == 0,
         "exact owned SCD launch and exit")
    need(all(scd[k] is False for k in ("runtimePromptObserved", "installerLaunched", "nativeCaptureAvailable",
                                      "publicUpdateChannel", "experimentalNativeControlCompiledIn",
                                      "legacyDevRawExportEnabled")), "runtime and safety gates")
    # Elevated payload requires real independent ACL/ancestor and attachment
    # review, regardless of this verifier's structurally consistent verdict.
    only_true(scd["extraction"], {"protectedDirectory", "canonicalNonReparseAncestors", "ownerAndAclVerified",
                                  "normalUacObserved", "loadedOwnExactBytes"}, "extraction custody")
    report = scd["devReport"]
    exact(report, {"createdAdjacent", "syntheticStartupOnly", "sha256"}, "DEV report fields")
    if variant == "dev":
        need(report["createdAdjacent"] is True and report["syntheticStartupOnly"] is True, "DEV report startup only")
        hash64(report["sha256"], "DEV report digest")
    else:
        need(report["createdAdjacent"] is False and report["syntheticStartupOnly"] is False
             and report["sha256"] is None, "no ordinary DEV report")


def verify_receipt(pins, receipt):
    verify_pins(pins)
    exact(receipt, {"schema", "source", "scdPackageSha256", "fddPackageSha256", "variants",
                    "retentionAllowed", "releaseApproved", "publicUpdateAllowed"}, "receipt fields")
    need(receipt["schema"] == RECEIPT_SCHEMA and receipt["source"] == pins["source"]
         and receipt["scdPackageSha256"] == pins["scdPackageSha256"]
         and receipt["fddPackageSha256"] == pins["fddPackageSha256"], "exact receipt pins")
    need(all(receipt[k] is False for k in ("retentionAllowed", "releaseApproved", "publicUpdateAllowed")),
         "nonpublishing receipt")
    exact(receipt["variants"], VARIANTS, "variant evidence set")
    for variant in VARIANTS:
        verify_variant(receipt["variants"][variant], pins, variant)
    need(receipt["variants"]["ordinary"]["snapshotToken"] != receipt["variants"]["dev"]["snapshotToken"],
         "independent fresh snapshots")
    return {"status": RESULT, "sourceCommit": pins["source"]["commit"], "variants": 2,
            "nativeProofAuthenticated": False, "retentionAllowed": False, "releaseApproved": False}


def read_bounded(path):
    # Operator supplies review files, not user machine reports. Nothing is written.
    need(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= MAX_JSON, "bounded input file")
    with path.open("rb") as stream:
        raw = stream.read(MAX_JSON + 1)
    return raw


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--pins", required=True, type=Path)
    p.add_argument("--receipt", required=True, type=Path)
    args = p.parse_args(argv)
    try:
        raw_pins, raw_receipt = read_bounded(args.pins), read_bounded(args.receipt)
        verdict = verify_receipt(strict_json(raw_pins), strict_json(raw_receipt))
        verdict.update(pinsSha256=hashlib.sha256(raw_pins).hexdigest(),
                       receiptSha256=hashlib.sha256(raw_receipt).hexdigest())
    except (ValueError, TypeError, KeyError, OSError, UnicodeError) as error:
        print("SCD receipt refused: " + str(error), file=sys.stderr)
        return 2
    print(json.dumps(verdict, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
