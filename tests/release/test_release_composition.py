"""Static composer tests using small synthetic, never-executable content."""
import importlib.util
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
import zipfile
import zlib


ROOT = Path(__file__).resolve().parents[2]
TOOL = ROOT / "build" / "release-composition.py"
SPEC = importlib.util.spec_from_file_location("composition", TOOL)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def bundle(path, bad_header=False):
    app = path.name in ("Opti.exe", "Opti.Dev.exe")
    ident = "Opti" if app else "opti-cli"
    framework = [{"name": "Microsoft.NETCore.App", "version": "10.0.16"}]
    if app:
        framework.append({"name": "Microsoft.WindowsDesktop.App", "version": "10.0.16"})
    packs = ["runtimepack." + x["name"] + ".Runtime.win-x64/" + x["version"] for x in framework]
    entries = {p: {"runtime": {"lib/System.Example.dll": {}}} for p in packs}
    entries[f"{ident}/2.1.0"] = {}
    entries["Example.Package/1.0.0"] = {"runtime": {"runtime/example.dll": {}}}
    deps = {"runtimeTarget": {"name": MODULE.TARGET}, "targets": {MODULE.TARGET: entries},
            "libraries": {n: {"type": "runtimepack" if n in packs else ("project" if n.startswith(ident + "/") else "package")} for n in entries}}
    config = {"runtimeOptions": {"includedFrameworks": framework}}
    def name(s):
        encoded = s.encode()
        assert len(encoded) < 128
        return bytes([len(encoded)]) + encoded
    files = [
        (ident + ".deps.json", json.dumps(deps).encode(), 3, True),
        (ident + ".runtimeconfig.json", json.dumps(config).encode(), 4, False),
        ("example.dll", b"non-executable fixture", 1, False),
        ("System.Example.dll", b"non-executable fixture", 1, False),
        ("native-unmapped.dll", b"unclassified fixture", 2, False),
    ]
    if app:
        files += [("D3DCompiler_47_cor3.dll", b"unclassified fixture", 2, False)]
    pe = bytearray(b"\0" * 160)
    pe[:2] = b"MZ"
    struct.pack_into("<I", pe, 0x3C, 0x40)
    pe[0x40:0x46] = b"PE\0\0\x64\x86"
    pe[0x58:0x5A] = b"\x0b\x02"
    data = bytes(pe) + b"\0" * 8 + MODULE.SIGNATURE
    index = b""
    descriptions = []
    for path_in_bundle, raw, typ, compressed in files:
        compressor = zlib.compressobj(9, zlib.DEFLATED, -15)
        payload = compressor.compress(raw) + compressor.flush() if compressed else raw
        offset = len(data)
        index += struct.pack("<QQQB", offset, len(raw), len(payload) if compressed else 0, typ) + name(path_in_bundle)
        descriptions.extend((offset, len(raw)))
        data += payload
    marker_offset = len(data)
    if bad_header:
        descriptions[0] += 1
    header = struct.pack("<III", 6, 0, len(files)) + name("fixture")
    header += struct.pack("<QQQQQ", *descriptions[:4], 1)
    path.write_bytes(data[:len(pe)] + struct.pack("<Q", marker_offset) + data[len(pe) + 8:] + header + index)


def nupkg(cache, identity, version, files, declaration='type="expression">MIT'):
    name = f"{identity.lower()}.{version}.nupkg"
    with zipfile.ZipFile(cache / name, "w") as archive:
        manifest = (f'<package xmlns="urn:nuget"><metadata><id>{identity}</id><version>{version}</version>'
                    f'<license {declaration}</license></metadata></package>')
        archive.writestr(f"{identity}.nuspec", manifest)
        for key, value in files:
            archive.writestr(key, value)


class ReleaseCompositionTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.app, self.cli = self.root / "Opti.exe", self.root / "opti-cli.exe"
        self.cache, self.out = self.root / "cache", self.root / "evidence"
        self.cache.mkdir()
        bundle(self.app)
        bundle(self.cli)

    def cli_result(self, *args):
        return subprocess.run([sys.executable, "-B", str(TOOL), "--app", str(self.app), "--cli", str(self.cli),
                               "--nuget-cache", str(self.cache), "--out", str(self.out), *args],
                              capture_output=True, check=False)

    def report(self):
        return json.loads((self.out / "review.json").read_text(encoding="utf-8"))

    def test_exact_inputs_nested_declared_text_and_document_bytes_preserved(self):
        nupkg(self.cache, "Example.Package", "1.0.0", [
            ("docs/terms.txt", b"example exact terms\r\n"),
            ("docs/NOTE.txt", b"not a required notice"),
            ("NOTICE", b"example exact notice\n"),
            ("lib/unrelated.dll", b"must not copy")],
            'type="file">docs/terms.txt')
        self.assertEqual(self.cli_result().returncode, 0)
        data = self.report()
        self.assertEqual(data["status"], "BLOCKED_PENDING_REVIEW")
        self.assertEqual(data["artifacts"][0]["sha256"], MODULE.digest(self.app.read_bytes()))
        self.assertEqual(data["artifacts"][0]["windowsTermsEvidence"]["Windows SDK License"], ["D3DCompiler_47_cor3.dll"])
        self.assertIn("native-unmapped.dll", data["artifacts"][0]["unmappedOrAmbiguousFiles"])
        evidence = next(p for p in data["packages"] if p["name"] == "Example.Package")
        self.assertEqual(evidence["evidence"], "package-legal-files-present-not-reviewed")
        self.assertEqual([(x["kind"], (self.out / x["path"]).read_bytes()) for x in evidence["documents"]],
                         [("notice-or-other", b"example exact notice\n"), ("license-text", b"example exact terms\r\n")])
        self.assertFalse(any(self.out.rglob("*.exe")))
        self.assertFalse(any(self.out.rglob("*.dll")))
        self.assertEqual(self.cli_result().returncode, 1)  # Existing output is never overwritten.

    def test_declaration_alone_never_claims_rights_or_full_text(self):
        nupkg(self.cache, "Example.Package", "1.0.0", [("NOTICE.txt", b"third-party notice")])
        result = self.cli_result("--require-cleared")
        self.assertEqual(result.returncode, 2, result.stderr)
        evidence = next(p for p in self.report()["packages"] if p["name"] == "Example.Package")
        self.assertEqual(evidence["licenseDeclaration"]["value"], "MIT")
        self.assertEqual(evidence["evidence"], "complete-license-text-not-found-in-package")
        self.assertEqual(evidence["legalReview"], "required")
        self.assertTrue(any(p["evidence"] == "package-file-missing" for p in self.report()["packages"]))

    def test_declared_file_missing_is_not_resolved_by_another_text(self):
        nupkg(self.cache, "Example.Package", "1.0.0", [("LICENSE.txt", b"placeholder")],
              'type="file">docs/required.txt')
        self.assertEqual(self.cli_result().returncode, 0)
        evidence = next(p for p in self.report()["packages"] if p["name"] == "Example.Package")
        self.assertEqual(evidence["evidence"], "declared-license-file-missing")

    def test_dev_bundle_is_independently_fingerprinted(self):
        dev = self.root / "Opti.Dev.exe"
        bundle(dev)
        result = self.cli_result("--dev", str(dev))
        self.assertEqual(result.returncode, 0, result.stderr)
        data = self.report()
        by_name = {item["name"]: item for item in data["artifacts"]}
        self.assertEqual(set(by_name), {"Opti.exe", "Opti.Dev.exe", "opti-cli.exe"})
        self.assertEqual(by_name["Opti.Dev.exe"]["sha256"], MODULE.digest(dev.read_bytes()))
        self.assertEqual(by_name["Opti.Dev.exe"]["includedFrameworks"], by_name["Opti.exe"]["includedFrameworks"])
        member = next(m for m in by_name["Opti.Dev.exe"]["bundleFiles"] if m["path"] == "example.dll")
        self.assertEqual(member["sha256"], MODULE.digest(b"non-executable fixture"))

    def test_metadata_mismatch_makes_no_output(self):
        bundle(self.app, bad_header=True)
        self.assertEqual(self.cli_result().returncode, 1)
        self.assertFalse(self.out.exists())

    def test_case_duplicate_legal_texts_are_not_silently_replaced(self):
        nupkg(self.cache, "Example.Package", "1.0.0", [("LICENSE.txt", b"first"), ("License.txt", b"second")])
        self.assertEqual(self.cli_result().returncode, 1)
        self.assertFalse(self.out.exists())


if __name__ == "__main__":
    unittest.main()
