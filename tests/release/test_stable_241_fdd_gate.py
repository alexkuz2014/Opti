import copy
import importlib.util
import io
import json
from pathlib import Path
import unittest
import zipfile

spec = importlib.util.spec_from_file_location("gate", Path(__file__).parents[2] / "build/stable-241-fdd-gate.py")
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


class GateTests(unittest.TestCase):
    def setUp(self):
        self.source = {"version": "2.4.1", "commit": "a"*40, "tree": "b"*40, "sdk": "10.0.405"}
        self.ci = {"repositoryId": "1449877776", "runId": "42", "runAttempt": "1", "controlCommit": "c"*40, "controlTree": "d"*40}
        self.owner = {"source": self.source, "ci": self.ci}
        self.files = {k: b"mock" for k in gate.PACKAGE - {"SHA256SUMS.txt"}}
        self.files["Opti.exe"] = b"ordinary"
        self.files["Opti.Dev.exe"] = b"dev"
        name = "licenses/package/example/1.0/LICENSE"
        self.files[name] = b"license fixture"
        self.files["NOTICE-MANIFEST.json"] = json.dumps({"documents": {name: {
            "sha256": gate.digest(self.files[name]), "bytes": len(self.files[name])}}}).encode()
        info = "2.4.1+" + self.source["commit"]
        self.e = {}
        for variant in ("ordinary", "dev"):
            self.e["metadata-" + variant + ".json"] = {
                "variant": variant, "version": "2.4.1", "sourceRevisionId": self.source["commit"],
                "assemblies": {"Opti": {"InformationalVersion": info, "OptiSourceRevisionId": self.source["commit"],
                    "OptiDevBuild": "true" if variant == "dev" else "false",
                    "OptiLegacyDevRawExportEnabled": "false", "OptiLegacyEtwBlocked": "true",
                    "OptiExperimentalNativeControlCompiledIn": "false", "OptiIncludeExperimentalCapture": "false",
                    "OptiNativeCaptureAvailable": "false", "OptiPublicUpdateChannel": "false"},
                "Opti.Measure": {"InformationalVersion": info},
                "Opti.Workflow": {"InformationalVersion": info, "OptiPublicUpdateChannel": "false",
                                  "OptiIncludeExperimentalCapture": "false"}}}
        self.e["smoke.json"] = dict(self.owner, ordinarySha256=gate.digest(b"ordinary"), devSha256=gate.digest(b"dev"),
            ordinaryHiddenUiPassed=True, devHiddenUiPassed=True, desktopRuntimeVerified=True,
            devSyntheticReportPassed=True, ordinaryDevReportRefused=True, nativeCaptureRan=False)
        self.e["qualification.json"] = dict(self.owner, verifyResult="success", nativeResult="success",
            nativeCoverage="typed-results-reviewed-separately")
        self.e["fdd-inventory.json"] = dict(self.owner, runtimePacksIncluded=False, legacyTraceEventIncluded=False,
            experimentalCaptureIncluded=False, noticeInputsSha256={n: gate.digest(self.files[n])
                for n in ("NOTICE-MANIFEST.json", "THIRD-PARTY-NOTICES.md")})

    def inputs(self):
        f = dict(self.files)
        f["SHA256SUMS.txt"] = ("\n".join(gate.digest(b) + "  " + n for n,b in f.items()) + "\n").encode()
        out = io.BytesIO()
        with zipfile.ZipFile(out, "w") as z:
            for n,b in f.items():
                z.writestr(n,b)
        package = out.getvalue()
        e = {k: json.dumps(v).encode() for k,v in self.e.items()}
        pins = dict(self.owner, artifactId="43", evidenceSha256={k: gate.digest(v) for k,v in e.items()},
                    packageSha256=gate.digest(package))
        return copy.deepcopy(pins), e, package

    def reject(self):
        with self.assertRaises(ValueError):
            gate.verify_candidate(*self.inputs())

    def test_candidate_remains_not_approval(self):
        r = gate.verify_candidate(*self.inputs())
        self.assertEqual(r["status"], gate.STATUS)
        self.assertIs(r["releaseApproved"], False)
        self.assertIn("required", r["rightsReview"])

    def test_negative_hard_off_fields(self):
        for key in ("OptiLegacyEtwBlocked", "OptiLegacyDevRawExportEnabled", "OptiNativeCaptureAvailable",
                    "OptiPublicUpdateChannel", "OptiIncludeExperimentalCapture", "OptiExperimentalNativeControlCompiledIn"):
            with self.subTest(key=key):
                self.setUp()
                a = self.e["metadata-ordinary.json"]["assemblies"]["Opti"]
                a[key] = "false" if a[key] == "true" else "true"
                self.reject()

    def test_negative_missing_positive(self):
        for k in ("ordinaryHiddenUiPassed", "devSyntheticReportPassed", "desktopRuntimeVerified", "ordinaryDevReportRefused"):
            with self.subTest(k=k):
                self.setUp()
                self.e["smoke.json"][k] = 1
                self.reject()

    def test_preview_not_relabelled(self):
        self.source["version"] = "2.4.1-preview.4"
        self.reject()

    def test_other_run_rejected(self):
        self.e["qualification.json"]["ci"] = dict(self.ci, runId="99")
        self.reject()

    def test_unqualified_dependency(self):
        for field in ("verifyResult", "nativeResult"):
            with self.subTest(field=field):
                self.setUp(); self.e["qualification.json"][field] = "skipped"; self.reject()

    def test_no_fabricated_native_positive(self):
        self.e["qualification.json"]["nativeCoverage"] = "all-native-positive"
        self.reject()

    def test_other_control_commit_rejected(self):
        self.e["qualification.json"]["ci"] = dict(self.ci, controlCommit="e"*40)
        self.reject()

    def test_changed_evidence_pin(self):
        p,e,b = self.inputs()
        e["smoke.json"] += b" "
        with self.assertRaises(ValueError):
            gate.verify_candidate(p,e,b)

    def test_incomplete_notice(self):
        self.files.pop("licenses/package/example/1.0/LICENSE")
        self.reject()

    def test_tampered_license(self):
        self.files["licenses/package/example/1.0/LICENSE"] = b"bad"
        self.reject()

    def test_no_runtime_pack(self):
        self.e["fdd-inventory.json"]["runtimePacksIncluded"] = True
        self.reject()

    def test_uninspected_cli_refused(self):
        self.files["opti-cli.exe"] = b"uninspected"
        self.reject()

    def test_release_notes_required(self):
        self.files.pop("RELEASE-NOTES.md")
        self.reject()

    def test_wrong_package_hash(self):
        p,e,b = self.inputs()
        with self.assertRaises(ValueError):
            gate.verify_candidate(p,e,b+b"x")


if __name__ == "__main__":
    unittest.main()
