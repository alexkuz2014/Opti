import copy
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "build/scd-clean-host-contract.py"
SPEC = importlib.util.spec_from_file_location("scd_clean_contract", SCRIPT)
C = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(C)


def fixture():
    pins = {
        "schema": C.PIN_SCHEMA,
        "source": {"commit": "1" * 40, "tree": "2" * 40, "version": "2.4.0", "sdk": "10.0.405", "rid": "win-x64"},
        "scdPackageSha256": "3" * 64, "fddPackageSha256": "4" * 64,
        "variants": {"ordinary": {"scdExeSha256": "5" * 64, "fddExeSha256": "6" * 64},
                     "dev": {"scdExeSha256": "7" * 64, "fddExeSha256": "8" * 64}},
    }
    host = {"isolatedFreshSnapshot": True, "networkIsolated": True, "nativeArch": "AMD64",
            "osFamily": "Windows 11", "build": 26200, "supportedEditionReviewed": True,
            "runtimeInstallerExecuted": False, "systemRuntimeChanged": False}
    absent = dict.fromkeys(("inventoryComplete", "registeredHostAbsent", "coreFrameworksAbsent",
                            "desktopFrameworksAbsent", "alternateRootsAbsent", "hostfxrAbsent",
                            "runtimeResolutionOverridesAbsent"), True)
    receipt = {"schema": C.RECEIPT_SCHEMA, "source": copy.deepcopy(pins["source"]),
               "scdPackageSha256": pins["scdPackageSha256"], "fddPackageSha256": pins["fddPackageSha256"],
               "variants": {}, "retentionAllowed": False, "releaseApproved": False, "publicUpdateAllowed": False}
    for variant, token in (("ordinary", "9"), ("dev", "a")):
        pp = pins["variants"][variant]
        negative = {"exeSha256": pp["fddExeSha256"], "heldProcessExitObserved": True,
                    "exitCodeHex": "0x80008083", "hostDiagnostic": "missing-runtime-or-host", "appEntryReached": False}
        is_dev = variant == "dev"
        receipt["variants"][variant] = {"snapshotToken": token * 64, "host": host.copy(),
            "runtimeBefore": absent.copy(), "runtimeAfter": absent.copy(), "fddBefore": negative.copy(),
            "fddAfter": dict(negative, exitCodeHex="0x80008096"),
            "scd": {"exeSha256": pp["scdExeSha256"], "sourceRevisionId": pins["source"]["commit"], "variant": variant,
                    "appEntryReached": True, "mainWindowReady": True, "heldProcessExitObserved": True, "exitCode": 0,
                    "runtimePromptObserved": False, "installerLaunched": False, "nativeCaptureAvailable": False,
                    "publicUpdateChannel": False, "experimentalNativeControlCompiledIn": False,
                    "legacyDevRawExportEnabled": False,
                    "extraction": dict.fromkeys(("protectedDirectory", "canonicalNonReparseAncestors",
                                                 "ownerAndAclVerified", "normalUacObserved", "loadedOwnExactBytes"), True),
                    "devReport": {"createdAdjacent": is_dev, "syntheticStartupOnly": is_dev,
                                  "sha256": "b" * 64 if is_dev else None}}}
    return pins, receipt


class CleanHostContractTests(unittest.TestCase):
    def test_synthetic_receipt_is_never_native_or_release_proof(self):
        p, r = fixture()
        verdict = C.verify_receipt(p, r)
        self.assertEqual(verdict["status"], C.RESULT)
        self.assertEqual(verdict["variants"], 2)
        self.assertIs(verdict["nativeProofAuthenticated"], False)
        self.assertIs(verdict["retentionAllowed"], False)
        self.assertIs(verdict["releaseApproved"], False)

    def test_declared_authority_is_never_accepted(self):
        for field in ("retentionAllowed", "releaseApproved", "publicUpdateAllowed"):
            for value in (True, 0, None):
                with self.subTest(field=field, value=value):
                    p, r = fixture(); r[field] = value
                    with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_source_bundle_and_variant_mismatch(self):
        for change in (lambda p, r: r["source"].update(commit="c" * 40),
                       lambda p, r: r.update(scdPackageSha256="d" * 64),
                       lambda p, r: p.update(fddPackageSha256=p["scdPackageSha256"]),
                       lambda p, r: p["variants"]["dev"].update(scdExeSha256=p["variants"]["ordinary"]["scdExeSha256"]),
                       lambda p, r: r["variants"]["dev"]["scd"].update(exeSha256=p["variants"]["ordinary"]["scdExeSha256"]),
                       lambda p, r: r["variants"]["dev"]["fddBefore"].update(exeSha256=p["variants"]["ordinary"]["fddExeSha256"])):
            p, r = fixture(); change(p, r)
            with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_same_vm_snapshot_cannot_qualify_both(self):
        p, r = fixture(); r["variants"]["ordinary"]["snapshotToken"] = r["variants"]["dev"]["snapshotToken"]
        with self.assertRaisesRegex(ValueError, "independent fresh snapshots"): C.verify_receipt(p, r)

    def test_negative_controls_must_both_be_missing_host_and_actual_exit(self):
        for position in ("fddBefore", "fddAfter"):
            for field, value in (("exitCodeHex", "0x00000000"), ("exitCodeHex", "0x80008082"),
                                 ("heldProcessExitObserved", False), ("appEntryReached", True),
                                 ("hostDiagnostic", "timeout")):
                with self.subTest(position=position, field=field):
                    p, r = fixture(); r["variants"]["dev"][position][field] = value
                    with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_unknown_runtime_or_host_environment_fails(self):
        for position in ("runtimeBefore", "runtimeAfter"):
            for key in fixture()[1]["variants"]["ordinary"][position]:
                p, r = fixture(); r["variants"]["ordinary"][position][key] = None
                with self.assertRaises(ValueError): C.verify_receipt(p, r)
        for key, value in (("networkIsolated", False), ("runtimeInstallerExecuted", True),
                           ("systemRuntimeChanged", True), ("build", 26100), ("nativeArch", "ARM64"),
                           ("supportedEditionReviewed", False), ("isolatedFreshSnapshot", 1)):
            p, r = fixture(); r["variants"]["ordinary"]["host"][key] = value
            with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_scd_startup_gate_and_extraction_custody(self):
        for key, value in (("appEntryReached", False), ("mainWindowReady", False), ("heldProcessExitObserved", False),
                           ("exitCode", False), ("exitCode", 1), ("runtimePromptObserved", True), ("installerLaunched", True),
                           ("nativeCaptureAvailable", True), ("publicUpdateChannel", True),
                           ("experimentalNativeControlCompiledIn", True), ("legacyDevRawExportEnabled", True)):
            p, r = fixture(); r["variants"]["ordinary"]["scd"][key] = value
            with self.assertRaises(ValueError): C.verify_receipt(p, r)
        for key in fixture()[1]["variants"]["ordinary"]["scd"]["extraction"]:
            p, r = fixture(); r["variants"]["ordinary"]["scd"]["extraction"][key] = False
            with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_report_isolation_and_unknown_fields(self):
        p, r = fixture(); r["variants"]["ordinary"]["scd"]["devReport"] = copy.deepcopy(r["variants"]["dev"]["scd"]["devReport"])
        with self.assertRaises(ValueError): C.verify_receipt(p, r)
        p, r = fixture(); r["variants"]["dev"]["scd"]["devReport"]["sha256"] = None
        with self.assertRaises(ValueError): C.verify_receipt(p, r)
        p, r = fixture(); r["variants"]["ordinary"]["host"]["machineName"] = "not retained"
        with self.assertRaises(ValueError): C.verify_receipt(p, r)
        p, r = fixture(); del r["variants"]["dev"]
        with self.assertRaises(ValueError): C.verify_receipt(p, r)

    def test_strict_json(self):
        for bad in (b'{"a":1,"a":2}', b'{"a":NaN}', b'', b' ' * (C.MAX_JSON + 1)):
            with self.assertRaises(ValueError): C.strict_json(bad)

    def test_cli_returns_bounded_nonpublishing_verdict_and_refuses_bad_receipt(self):
        p, r = fixture()
        with tempfile.TemporaryDirectory() as root:
            a, b = Path(root) / "pins.json", Path(root) / "receipt.json"
            a.write_text(json.dumps(p), encoding="utf-8"); b.write_text(json.dumps(r), encoding="utf-8")
            args = [sys.executable, "-B", str(SCRIPT), "--pins", str(a), "--receipt", str(b)]
            good = subprocess.run(args, capture_output=True, check=True, text=True)
            data = json.loads(good.stdout)
            self.assertEqual(data["status"], C.RESULT)
            self.assertIs(data["releaseApproved"], False)
            self.assertEqual(len(data["receiptSha256"]), 64)
            self.assertEqual(good.stderr, "")
            r["variants"]["dev"]["host"]["networkIsolated"] = False
            b.write_text(json.dumps(r), encoding="utf-8")
            bad = subprocess.run(args, capture_output=True, check=False, text=True)
            self.assertEqual(bad.returncode, 2)
            self.assertEqual(bad.stdout, "")
            self.assertIn("receipt refused", bad.stderr)


if __name__ == "__main__":
    unittest.main()
