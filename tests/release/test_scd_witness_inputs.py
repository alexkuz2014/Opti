import hashlib
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile

from test_scd_folder_candidate import fixture, pe, CLAIM, PATCH

SCRIPT = Path(__file__).resolve().parents[2] / "build" / "scd-witness-inputs.py"
spec = importlib.util.spec_from_file_location("witness_inputs", SCRIPT)
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)


def digest(raw): return hashlib.sha256(raw).hexdigest()
def record(raw): return {"bytes": len(raw), "sha256": digest(raw)}


def write_zip(path, members):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for name, value in members.items(): z.writestr(name, value)
    return digest(path.read_bytes())


class WitnessInputTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        inputs = tuple(self.root / ("input-" + v) for v in m.HOSTS)
        for variant, path in zip(m.HOSTS, inputs):
            fixture(path, variant)
            # Ordinary and DEV can have identical apphosts, as both embed "Opti.dll".
            # The prior fixture already gives distinct actual managed entry bytes.
            if variant == "cli":
                host = path / "opti-cli.exe"
                host.write_bytes(host.read_bytes() + b"cli")
        self.stage = self.root / "stage"
        m.S.stage(*inputs, self.stage, CLAIM)
        self.scd = self.root / "scd.zip"
        self.scd_members = {f"{v}/{f.relative_to(self.stage / v).as_posix()}": f.read_bytes()
                            for v in m.HOSTS for f in (self.stage / v).rglob("*") if f.is_file()}
        self.fdd = self.root / "fdd.zip"
        legal_path = "licenses/package/demo/1.0.0/LICENSE.txt"
        license_raw = b"synthetic license text"
        self.fdd_members = {"Opti.exe": pe(192, True) + b"ordinary-fdd", "Opti.Dev.exe": pe(192, True) + b"dev-fdd",
                            "START-HERE.txt": b"synthetic prerequisite", "PRIVACY-NOTICE.txt": b"synthetic privacy",
                            "RELEASE-NOTES.md": b"synthetic release notes", "THIRD-PARTY-NOTICES.md": b"synthetic notices",
                            legal_path: license_raw, "NOTICE-MANIFEST.json": json.dumps({"documents": {legal_path: record(license_raw)}}).encode()}
        self.fdd_members["SHA256SUMS.txt"] = "".join(f"{digest(raw)}  {name}\n" for name, raw in sorted(self.fdd_members.items())).encode()
        self.packs = self.root / "packs"; self.packs.mkdir()
        self.evidence = self.root / "review"; self.evidence.mkdir()
        self.pack_members = {}
        pack_pins = {}
        for key, name in m.PACKS.items():
            members = {f"{name}.nuspec": f'<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{name}</id><version>{PATCH}</version><license type="expression">MIT</license></metadata></package>'.encode(),
                       ".signature.p7s": b"synthetic signature bytes, NOT A SIGNATURE", "LICENSE.TXT": b"Synthetic test license text only", "THIRD-PARTY-NOTICES.TXT": b"Synthetic test notices only", "[Content_Types].xml": b"synthetic"}
            if key == "apphost": members["runtimes/win-x64/native/apphost.exe"] = pe(bundled_marker=True)
            else:
                for leaf in (m.S.CORE if key == "core" else m.S.DESKTOP):
                    prefix = "native/" if leaf in m.S.NATIVE_X64 else "lib/net10.0/"
                    members["runtimes/win-x64/" + prefix + leaf] = self.scd_members["ordinary/" + leaf]
            self.pack_members[key] = members.copy()
            archive = self.packs / f"{name.lower()}.{PATCH}.nupkg"
            pins = {"sha256": write_zip(archive, members)}
            for k in ("signature", "rights"):
                # Opaque fake record: binder must not claim any authenticity even if pinned.
                raw = f'{{"fixture":"{key}-{k}","authenticated":false}}'.encode()
                (self.evidence / f"{key}.{k}-review.json").write_bytes(raw)
                pins[f"{k}ReviewSha256"] = digest(raw)
            pack_pins[key] = pins
        raw = b'{"fixture":"fdd source claim", "authenticated":false}'
        (self.evidence / "fdd.source-review.json").write_bytes(raw)
        self.review = {"schema": m.PIN_SCHEMA, "source": dict(CLAIM), "stageReceiptSha256": digest((self.stage / "STATIC-REVIEW.json").read_bytes()),
                       "scdPackageSha256": write_zip(self.scd, self.scd_members), "fddPackageSha256": write_zip(self.fdd, self.fdd_members),
                       "fddMembers": {k: record(v) for k,v in self.fdd_members.items()}, "fddSourceReviewSha256": digest(raw), "runtimePacks": pack_pins}

    def tearDown(self): self.temp.cleanup()
    def verify(self): return m.verify(self.review, self.stage, self.scd, self.fdd, self.packs, self.evidence)
    def refused(self):
        with self.assertRaises((ValueError, KeyError, TypeError, OSError, zipfile.BadZipFile)): self.verify()
    def rewrite_pack(self, key):
        self.review["runtimePacks"][key]["sha256"] = write_zip(self.packs / f"{m.PACKS[key].lower()}.{PATCH}.nupkg", self.pack_members[key])

    def test_exact_input_binding_uses_previous_contract_and_never_authenticates(self):
        result = self.verify()
        pins = result["folderCleanHostInputPins"]
        m.verify_folder_pins(pins)
        with self.assertRaises(ValueError): m.C.verify_pins(pins)
        self.assertIs(result["v1BundleWitnessCompatible"], False)
        self.assertIs(result["folderNativeWitnessRequired"], True)
        self.assertEqual(pins["variants"]["ordinary"]["scdExeSha256"], pins["variants"]["dev"]["scdExeSha256"])
        self.assertNotEqual(pins["variants"]["ordinary"]["scdEntryDllSha256"], pins["variants"]["dev"]["scdEntryDllSha256"])
        self.assertNotEqual(pins["variants"]["ordinary"]["scdFolderManifestSha256"], pins["variants"]["dev"]["scdFolderManifestSha256"])
        self.assertEqual(pins["variants"]["cli"]["scdExeSha256"], digest(self.scd_members["cli/opti-cli.exe"]))
        self.assertEqual(result["scdMembers"], {k: record(v) for k,v in self.scd_members.items()})
        for key in ("nativeProofAuthenticated", "sourceIdentityAuthenticated", "signatureVerified", "rightsApproved", "retentionAllowed", "releaseApproved"):
            self.assertIs(result[key], False)
        self.assertIs(result["cliNativeWitnessRequired"], True)
        for key, pack in result["runtimePacks"].items():
            self.assertEqual(pack["archiveSha256"], self.review["runtimePacks"][key]["sha256"])
            self.assertIs(pack["signatureVerified"], False)
            self.assertIs(pack["rightsApproved"], False)
            self.assertIs(pack["transformedApphostAuthenticated"], False)
            self.assertTrue(pack["legalDocuments"])
            self.assertTrue(pack["matchedRuntimeLeaves"])
        encoded = json.dumps(result)
        self.assertNotIn(str(self.root), encoded)
        self.assertNotIn("NOT A SIGNATURE", encoded)
        self.assertNotIn("Synthetic test license text", encoded)

    def test_folder_pin_requires_distinct_managed_variant_and_full_inventory(self):
        pins = self.verify()["folderCleanHostInputPins"]
        ordinary, dev = (pins["variants"][v] for v in ("ordinary", "dev"))
        dev["scdEntryDllSha256"] = ordinary["scdEntryDllSha256"]
        with self.assertRaises(ValueError): m.verify_folder_pins(pins)
        pins = self.verify()["folderCleanHostInputPins"]
        del pins["variants"]["dev"]["scdFolderManifestSha256"]
        with self.assertRaises(ValueError): m.verify_folder_pins(pins)

    def test_tampered_staged_member(self):
        (self.stage / "ordinary/Opti.dll").write_bytes(b"changed")
        self.refused()

    def test_wrong_stage_receipt_pin(self):
        self.review["stageReceiptSha256"] = "e" * 64
        self.refused()

    def test_extra_scd_report_even_when_zip_repin(self):
        self.scd_members["ordinary/report.json"] = b"synthetic private report"
        self.review["scdPackageSha256"] = write_zip(self.scd, self.scd_members)
        self.refused()

    def test_missing_scd_cli_even_when_zip_repin(self):
        del self.scd_members["cli/opti-cli.exe"]
        self.review["scdPackageSha256"] = write_zip(self.scd, self.scd_members)
        self.refused()

    def test_changed_fdd_package_pin(self):
        self.review["fddPackageSha256"] = "e" * 64
        self.refused()

    def test_extra_fdd_executable_even_if_repin(self):
        self.fdd_members["another.exe"] = pe(199, True)
        self.review["fddPackageSha256"] = write_zip(self.fdd, self.fdd_members)
        self.review["fddMembers"]["another.exe"] = record(self.fdd_members["another.exe"])
        self.refused()

    def rewrite_fdd(self):
        self.fdd_members.pop("SHA256SUMS.txt", None)
        self.fdd_members["SHA256SUMS.txt"] = "".join(f"{digest(raw)}  {name}\n" for name, raw in sorted(self.fdd_members.items())).encode()
        self.review["fddPackageSha256"] = write_zip(self.fdd, self.fdd_members)
        self.review["fddMembers"] = {n: record(b) for n, b in self.fdd_members.items()}

    def test_fdd_extra_report_even_with_manifest_repin(self):
        self.fdd_members["extra.json"] = b"synthetic private report"
        self.rewrite_fdd()
        self.refused()

    def test_fdd_legal_leaf_replaced_even_with_checksums_repin(self):
        self.fdd_members["licenses/package/demo/1.0.0/LICENSE.txt"] = b"different license"
        self.rewrite_fdd()
        self.refused()

    def test_fdd_unbundled_host_rejected(self):
        self.fdd_members["Opti.exe"] = pe(bundled_marker=True)
        self.rewrite_fdd()
        self.refused()

    def test_review_record_swap(self):
        (self.evidence / "core.signature-review.json").write_bytes((self.evidence / "desktop.signature-review.json").read_bytes())
        self.refused()

    def test_missing_signature_presence_not_trust(self):
        del self.pack_members["core"][".signature.p7s"]
        self.rewrite_pack("core")
        self.refused()

    def test_runtime_pack_member_substitution_even_if_archive_repin(self):
        self.pack_members["core"]["runtimes/win-x64/native/coreclr.dll"] += b"changed"
        self.rewrite_pack("core")
        self.refused()

    def test_wrong_nuspec_version_even_if_archive_repin(self):
        key = f"{m.PACKS['desktop']}.nuspec"
        self.pack_members["desktop"][key] = self.pack_members["desktop"][key].replace(PATCH.encode(), b"10.0.15")
        self.rewrite_pack("desktop")
        self.refused()

    def test_nuspec_doctype_even_if_archive_repin(self):
        key = f"{m.PACKS['core']}.nuspec"
        self.pack_members["core"][key] = b'<!DOCTYPE package [<!ENTITY x "synthetic">]>' + self.pack_members["core"][key]
        self.rewrite_pack("core")
        self.refused()

    def test_missing_license_evidence(self):
        del self.pack_members["apphost"]["LICENSE.TXT"]
        self.rewrite_pack("apphost")
        self.refused()

    def test_archive_path_traversal_and_case_collision(self):
        for name in ("../escape.txt", "ordinary/opti.exe", "ordinary/Opti.dll/evil.txt"):
            with self.subTest(name=name):
                members = dict(self.scd_members); members[name] = b"synthetic"
                self.review["scdPackageSha256"] = write_zip(self.scd, members)
                self.refused()

    def test_linked_pack_file_rejected(self):
        path = self.packs / f"{m.PACKS['core'].lower()}.{PATCH}.nupkg"
        other = self.root / "other.nupkg"
        path.rename(other); path.symlink_to(other)
        self.refused()

    def test_real_cli_success_and_generic_no_path_refusal(self):
        path = self.root / "pins.json"; path.write_text(json.dumps(self.review))
        args = [sys.executable, "-B", str(SCRIPT), "--review", str(path), "--stage", str(self.stage), "--scd-zip", str(self.scd),
                "--fdd-zip", str(self.fdd), "--packs-dir", str(self.packs), "--evidence-dir", str(self.evidence)]
        ok = subprocess.run(args, capture_output=True, text=True, check=False)
        self.assertEqual(ok.returncode, 0, ok.stderr)
        self.assertEqual(json.loads(ok.stdout)["status"], m.RESULT)
        (self.stage / "ordinary/Opti.dll").write_bytes(b"tampered")
        bad = subprocess.run(args, capture_output=True, text=True, check=False)
        self.assertEqual(bad.returncode, 2)
        self.assertEqual(bad.stdout, "")
        self.assertNotIn(str(self.root), bad.stderr)


if __name__ == "__main__": unittest.main()
