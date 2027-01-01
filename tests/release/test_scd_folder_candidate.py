import hashlib
import importlib.util
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[2] / "build" / "scd-folder-candidate.py"
spec = importlib.util.spec_from_file_location("scd_folder", SCRIPT)
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)
CLAIM = {"commit": "1" * 40, "tree": "2" * 40, "version": "2.4.0", "sdk": "10.0.405", "rid": "win-x64"}
PATCH = "10.0.16"


def pe(bundle_offset=0, bundled_marker=False):
    # Explicit synthetic file shape, not an actual Windows native executable.
    raw = bytearray(256)
    raw[:2] = b"MZ"
    struct.pack_into("<I", raw, 0x3c, 0x40)
    raw[0x40:0x46] = b"PE\0\0\x64\x86"
    raw[0x58:0x5a] = b"\x0b\x02"
    if bundled_marker:
        struct.pack_into("<Q", raw, 0x80, bundle_offset)
        raw[0x88:0x88+len(m.SIGNATURE)] = m.SIGNATURE
    return bytes(raw)


def dump(path, data):
    path.write_text(json.dumps(data), encoding="utf-8")


def fixture(root, variant):
    root.mkdir()
    stem = m.VARIANTS[variant]
    (root/(stem+".exe")).write_bytes(pe(bundled_marker=True))
    (root/(stem+".dll")).write_bytes(("synthetic " + variant).encode())
    core = "Microsoft.NETCore.App"
    framework = {core: PATCH}
    for name in m.CORE:
        (root/name).write_bytes(pe() if name in m.NATIVE_X64 else b"synthetic managed")
    targets = {stem+"/2.4.0": {"runtime": {stem+".dll": {}}},
               f"runtimepack.{core}.Runtime.win-x64/{PATCH}": {
                   "runtime": {"lib/net10.0/System.Private.CoreLib.dll": {}},
                   "native": {"runtimes/win-x64/native/coreclr.dll": {}}}}
    if variant != "cli":
        desktop = "Microsoft.WindowsDesktop.App"
        framework[desktop] = PATCH
        for name in m.DESKTOP:
            (root/name).write_bytes(pe() if name in m.NATIVE_X64 else b"synthetic managed")
        targets[f"runtimepack.{desktop}.Runtime.win-x64/{PATCH}"] = {
            "runtime": {f"lib/net10.0/{n}": {} for n in m.DESKTOP - m.NATIVE_X64},
            "native": {"runtimes/win-x64/native/wpfgfx_cor3.dll": {}}}
    # These bytes must survive; a locale may be declared but excluded deliberately.
    targets["Demo.Native/1.0.0"] = {"native": {"runtimes/win-x64/native/demo.dll": {}},
        "resources": {"lib/net10.0/ru/Demo.resources.dll": {"locale": "ru"},
                      "lib/net10.0/fr/Demo.resources.dll": {"locale": "fr"}}}
    (root/"demo.dll").write_bytes(b"synthetic native helper")
    (root/"ru").mkdir()
    (root/"ru"/"Demo.resources.dll").write_bytes(b"synthetic satellite")
    libraries = {id: {"type": "runtimepack" if id.startswith("runtimepack.") else
                        "project" if id.startswith(stem+"/") else "package"} for id in targets}
    dump(root/(stem+".deps.json"), {"runtimeTarget": {"name": m.TARGET}, "targets": {m.TARGET: targets}, "libraries": libraries})
    dump(root/(stem+".runtimeconfig.json"), {"runtimeOptions": {"tfm": "net10.0", "includedFrameworks": [
        {"name": name, "version": version} for name,version in framework.items()]}})


class FolderCandidateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.inputs = tuple(self.root / v for v in m.VARIANTS)
        self.output = self.root / "stage"
        for variant, path in zip(m.VARIANTS, self.inputs):
            fixture(path, variant)

    def tearDown(self):
        self.temp.cleanup()

    def stage(self, **kw):
        return m.stage(*self.inputs, self.output, kw.get("claim", CLAIM))

    def refused(self):
        with self.assertRaises((ValueError, KeyError, TypeError, OSError)):
            self.stage()
        self.assertFalse((self.output/"STATIC-REVIEW.json").exists())

    def test_exact_staging_preserves_dependencies_and_dev_host_name(self):
        receipt = self.stage()
        self.assertEqual(receipt, json.loads((self.output/"STATIC-REVIEW.json").read_text()))
        for key in ("nativeProofAuthenticated", "retentionAllowed", "releaseApproved", "sourceIdentityAuthenticated", "publisherTrustAuthenticated"):
            self.assertIs(receipt[key], False)
        for v, source in zip(m.VARIANTS, self.inputs):
            expected = {str(f.relative_to(source)): f.read_bytes() for f in source.rglob("*") if f.is_file()}
            if v == "dev":
                expected["Opti.Dev.exe"] = expected.pop("Opti.exe")
                self.assertTrue((source/"Opti.exe").is_file())
                self.assertFalse((source/"Opti.Dev.exe").exists())
            actual = {str(f.relative_to(self.output/v)): f.read_bytes() for f in (self.output/v).rglob("*") if f.is_file()}
            self.assertEqual(actual, expected)
            self.assertEqual(set(actual), set(receipt["variants"][v]["files"]))
            for name, data in actual.items():
                self.assertEqual(receipt["variants"][v]["files"][name]["sha256"], hashlib.sha256(data).hexdigest())
        self.assertNotIn(str(self.root), json.dumps(receipt))

    def test_fdd_config_rejected(self):
        dump(self.inputs[0]/"Opti.runtimeconfig.json", {"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.WindowsDesktop.App", "version": PATCH}}})
        self.refused()

    def test_missing_native_dependency_rejected(self):
        (self.inputs[1]/"demo.dll").unlink()
        self.refused()

    def test_missing_runtime_rejected(self):
        (self.inputs[0]/"hostfxr.dll").unlink()
        self.refused()

    def test_single_file_host_rejected(self):
        (self.inputs[0]/"Opti.exe").write_bytes(pe(256, True))
        self.refused()

    def test_wrong_native_arch_rejected(self):
        raw = bytearray(pe())
        raw[0x44:0x46] = b"\x4c\x01"
        (self.inputs[0]/"coreclr.dll").write_bytes(raw)
        self.refused()

    def test_stale_dev_same_dll_rejected(self):
        (self.inputs[1]/"Opti.dll").write_bytes((self.inputs[0]/"Opti.dll").read_bytes())
        self.refused()

    def test_runtime_pack_mismatch_rejected(self):
        path = self.inputs[1]/"Opti.runtimeconfig.json"
        config = json.loads(path.read_text())
        config["runtimeOptions"]["includedFrameworks"][0]["version"] = "10.0.15"
        dump(path, config)
        self.refused()

    def test_unknown_report_or_secret_not_staged(self):
        (self.inputs[0]/"report.json").write_text("synthetic secret")
        self.refused()

    def test_reparse_ancestor_rejected(self):
        link = self.root/"linked"
        link.symlink_to(self.inputs[0], target_is_directory=True)
        with self.assertRaises((ValueError, OSError)):
            m.stage(link, *self.inputs[1:], self.output, CLAIM)
        self.assertFalse(self.output.exists())

    def test_hardlinked_dependency_rejected(self):
        import os
        os.link(self.inputs[0]/"demo.dll", self.root/"other")
        self.refused()

    def test_windows_case_collision_rejected_on_case_sensitive_host(self):
        collision = self.inputs[0]/"DEMO.DLL"
        if collision.exists():
            # Native case-insensitive host cannot represent this collision; check direct path rule.
            self.assertEqual("demo.dll".casefold(), "DEMO.DLL".casefold())
            return
        collision.write_bytes(b"extra")
        self.refused()

    def test_declared_nonbinary_report_rejected(self):
        path = self.inputs[0]/"Opti.deps.json"
        value = json.loads(path.read_text())
        value["targets"][m.TARGET]["Opti/2.4.0"]["runtime"]["report.json"] = {}
        dump(path, value)
        (self.inputs[0]/"report.json").write_text("synthetic secret")
        self.refused()

    def test_existing_destination_untouched(self):
        self.output.mkdir()
        marker = self.output/"keep.txt"
        marker.write_text("keep")
        self.refused()
        self.assertEqual(marker.read_text(), "keep")

    def test_duplicate_json_keys_rejected(self):
        (self.inputs[0]/"Opti.runtimeconfig.json").write_text('{"runtimeOptions":{},"runtimeOptions":{}}')
        self.refused()

    def test_unsafe_windows_names_rejected(self):
        for name in ("x/../y", "x/NUL.dll", "x/a:stream", "x/ending.", "../x"):
            with self.subTest(name=name), self.assertRaises(ValueError):
                m.safe_relative(name)

    def test_mutated_source_during_copy_never_completes_receipt(self):
        original = m.file_record
        def mutate(path, destination=None):
            if destination is not None and path.name == "Opti.dll":
                path.write_bytes(b"changed synthetic")
            return original(path, destination)
        with patch.object(m, "file_record", side_effect=mutate):
            self.refused()
        self.assertTrue(self.output.is_dir())

    def test_partial_receipt_write_is_not_a_completed_receipt(self):
        def interrupted(_, handle, **kwargs):
            handle.write("partial")
            raise OSError("synthetic disk failure")
        with patch.object(m.json, "dump", side_effect=interrupted):
            self.refused()
        self.assertTrue((self.output/"STATIC-REVIEW.pending").exists())

    def test_exact_cli_entry_point_success_and_refusal(self):
        args = [sys.executable, "-B", str(SCRIPT), "--ordinary", str(self.inputs[0]), "--dev", str(self.inputs[1]),
                "--cli", str(self.inputs[2]), "--stage", str(self.output), "--source-commit", CLAIM["commit"],
                "--source-tree", CLAIM["tree"], "--version", CLAIM["version"], "--sdk", CLAIM["sdk"]]
        ok = subprocess.run(args, capture_output=True, text=True, check=False)
        self.assertEqual(ok.returncode, 0)
        self.assertEqual(ok.stdout.strip(), "STATIC_FOLDER_CANDIDATE_ONLY_NATIVE_AND_RIGHTS_REVIEW_REQUIRED")
        denied = subprocess.run(args, capture_output=True, text=True, check=False)
        self.assertEqual(denied.returncode, 1)
        self.assertNotIn(str(self.root), denied.stderr)


if __name__ == "__main__":
    unittest.main()
