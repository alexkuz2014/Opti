"""Synthetic byte fixtures only: neither actual Opti executables nor real rights decisions."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]

def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "build" / (name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

G = load("preview-release-gate")
E = load("preview-evidence")
COMMIT = "a" * 40
TREE = "b" * 40

def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding="utf-8")


class PreviewGateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve(strict=True)
        self.stage, self.policy, self.out = self.root / "stage", self.root / "control/preview-distribution-approval.json", self.root / "reviewed"
        self.evidence = self.stage / "evidence"
        self.evidence.mkdir(parents=True)
        binary = self.stage / "binaries"
        binary.mkdir()
        self.artifacts = {}
        for name in sorted(G.ARTIFACTS):
            (binary / name).write_bytes(("synthetic-not-executable:" + name).encode())
            self.artifacts[name] = G.sha(binary / name)
        self.source = {"commit": COMMIT, "tree": TREE, "version": G.VERSION, "sdk": E.SDK,
                       "flags": {"OptiBlockUnsafeLegacyEtw": True, "OptiIncludeExperimentalCapture": True,
                                 "OptiPublicUpdateChannel": False, "OptiNativeCaptureAvailable": False}}
        self.review = {"status": "BLOCKED_PENDING_REVIEW", "artifacts": [dict(name=n, sha256=h) for n, h in self.artifacts.items()],
                       "openChecks": ["fixture owner review required"], "packages": [{"purl": "pkg:nuget/fixture@1.0", "name": "fixture", "version": "1.0", "documents": []}]}
        write(self.evidence / "composition/review.json", self.review)
        write(self.evidence / "bundle-inputs.json", {v: {"allMembersMatched": True} for v in E.VARIANTS})
        for name in ("SHA256SUMS.txt", "RELEASE-NOTES.md", "THIRD-PARTY-NOTICES.md"):
            (self.evidence / name).write_text("synthetic evidence", encoding="utf-8")
        candidate = {"status": "BLOCKED_PENDING_RIGHTS_REVIEW", "source": self.source, "artifacts": self.artifacts,
                     "signature": "unsigned", "nativeAcceptance": "not-executed",
                     "evidenceFiles": {p.relative_to(self.evidence).as_posix(): G.sha(p) for p in self.evidence.rglob("*") if p.is_file()}}
        write(self.evidence / "candidate.json", candidate)
        legal = {}
        for name in G.LEGAL:
            doc = self.policy.parent / "reviewed-distribution" / name
            doc.parent.mkdir(parents=True, exist_ok=True)
            if name == "LICENSES.zip":
                with zipfile.ZipFile(doc, "w") as z:
                    for entry in ("licenses/fixture/1.0/LICENSE.txt", "terms/microsoft-dotnet-library.txt", "terms/microsoft-windows-sdk.txt"):
                        z.writestr(entry, "synthetic test document, not a license")
            else: doc.write_text("synthetic review evidence only", encoding="utf-8")
            legal[name] = {"path": "reviewed-distribution/" + name, "sha256": G.sha(doc)}
        self.policy_data = {"schema": 1, "status": "APPROVED_EXACT_PREVIEW_DISTRIBUTION", "source": self.source,
            "artifacts": self.artifacts, "candidateSha256": G.sha(self.evidence / "candidate.json"), "distributionFiles": legal,
            "rightsReview": {"reviewer": "Synthetic Fixture", "reviewedUtc": "2031-02-03T04:05:06Z",
                "decisionReferences": {k: "fixture reference" for k in ("projectRedistributionAuthority", "allRuntimeAndSingleFileHostTerms",
                    "windowsSdkRedistributionTerms", "endUserAgreementMechanism", "privacyAndThirdPartyNotices", "exactByteMapping", "unsignedPreviewAcceptance")},
                "resolvedOpenChecks": {"fixture owner review required": "synthetic reference"},
                "exactPackageDecisions": {"pkg:nuget/fixture@1.0": "synthetic reference"}}}

    def approve_fixture(self):
        write(self.policy, self.policy_data)

    def test_missing_policy_is_a_blocker_not_an_input_flag(self):
        with self.assertRaises(FileNotFoundError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_exact_review_gate_and_archive_are_fixture_only(self):
        self.approve_fixture()
        G.prepare(self.policy, self.stage, self.out, COMMIT)
        G.verify(self.policy, self.out, COMMIT)
        with zipfile.ZipFile(self.out / G.PACKAGE) as z:
            self.assertTrue(G.ARTIFACTS | G.LEGAL <= set(z.namelist()))
            for name in G.ARTIFACTS: self.assertEqual(z.read(name), (self.stage / "binaries" / name).read_bytes())
        self.assertFalse(any(self.out.glob("*.exe")))
        with self.assertRaises(ValueError): G.verify(self.policy, self.out, "c" * 40)
        with (self.out / G.PACKAGE).open("ab") as f: f.write(b"tamper")
        with self.assertRaises(ValueError): G.verify(self.policy, self.out, COMMIT)

    def test_unknown_package_decision_is_not_cleared_even_with_hashes(self):
        self.policy_data["rightsReview"]["exactPackageDecisions"] = {}
        self.approve_fixture()
        with self.assertRaises(ValueError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_exe_byte_change_blocks_before_distribution_archive(self):
        self.approve_fixture()
        (self.stage / "binaries/Opti.Dev.exe").write_bytes(b"changed fixture")
        with self.assertRaises(ValueError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_missing_input_match_cannot_clear_even_if_review_hashes_updated(self):
        p = self.evidence / "bundle-inputs.json"
        value = G.json_read(p); value["ordinary"]["allMembersMatched"] = False; write(p, value)
        cp = self.evidence / "candidate.json"
        candidate = G.json_read(cp); candidate["evidenceFiles"]["bundle-inputs.json"] = G.sha(p); write(cp, candidate)
        self.policy_data["candidateSha256"] = G.sha(cp)
        self.approve_fixture()
        with self.assertRaises(ValueError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_reviewed_archive_cannot_omit_missing_component_terms(self):
        archive = self.policy.parent / "reviewed-distribution/LICENSES.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr("terms/microsoft-dotnet-library.txt", "synthetic")
            z.writestr("terms/microsoft-windows-sdk.txt", "synthetic")
        self.policy_data["distributionFiles"]["LICENSES.zip"]["sha256"] = G.sha(archive)
        self.approve_fixture()
        with self.assertRaises(ValueError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_removed_legal_file_blocks(self):
        self.approve_fixture()
        (self.policy.parent / "reviewed-distribution/TERMS.txt").unlink()
        with self.assertRaises(ValueError): G.prepare(self.policy, self.stage, self.out, COMMIT)
        self.assertFalse(self.out.exists())

    def test_input_record_uses_exact_host_pack_and_does_not_export_absolute_paths(self):
        package = self.root / "nuget"; source = self.root / "source"; sdk = self.root / "sdk"
        host = package / "microsoft.netcore.app.host.win-x64/10.0.16/runtimes/win-x64/native/singlefilehost.exe"
        host.parent.mkdir(parents=True); host.write_bytes(b"not a host fixture")
        member = source / "src/fixture.dll"; member.parent.mkdir(parents=True); member.write_bytes(b"not an assembly fixture")
        sdk.mkdir()
        p = self.root / "inputs.txt"
        record = f"host|{host}|{G.sha(host)}\nmember|fixture.dll|{member}|{G.sha(member)}\n"
        p.write_text(record, encoding="utf-8")
        # Match production prepare(): safe_source resolves the input, so every
        # allowed root must already be canonical (including Windows short/temp paths).
        roots = {key: root.resolve(strict=True) for key, root in
                 {"source": source, "nuget": package, "sdk": sdk}.items()}
        host_row, members = E.parse_records(p, roots)
        self.assertEqual(host_row["packName"], "Microsoft.NETCore.App.Host.win-x64")
        self.assertEqual(host_row["packVersion"], "10.0.16")
        self.assertEqual(host_row["sha256"], G.sha(host))
        self.assertEqual(host_row["source"], {"root": "nuget", "relativePath": host.relative_to(package).as_posix()})
        self.assertEqual(members["fixture.dll"]["source"], {"root": "source", "relativePath": "src/fixture.dll"})
        self.assertEqual(members["fixture.dll"]["sha256"], G.sha(member))
        encoded = json.dumps([host_row, members])
        self.assertNotIn(json.dumps(str(self.root))[1:-1], encoded)
        self.assertNotIn(self.root.as_posix(), encoded)
        # A real fixture with a correct hash is still rejected outside allowed roots.
        outside = self.root / "outside.dll"
        outside.write_bytes(b"outside synthetic fixture")
        p.write_text(f"host|{host}|{G.sha(host)}\nmember|fixture.dll|{outside}|{G.sha(outside)}\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "outside the isolated source/package/SDK roots"):
            E.parse_records(p, roots)
        p.write_text(record, encoding="utf-8")
        member.write_bytes(b"changed fixture")
        with self.assertRaises(ValueError): E.parse_records(p, roots)

    def test_guarded_preview_rejects_retired_traceevent_package_or_bundle_member(self):
        review = {"packages": [{"name": "Opti.Experimental"}],
                  "artifacts": [{"bundleFiles": [{"path": "Opti.AntiStutterCapture.Experimental.dll"}]}]}
        E.require_guarded_dependencies(review)
        for name in ("Microsoft.Diagnostics.Tracing.TraceEvent", "microsoft.diagnostics.netcore.client"):
            with self.subTest(package=name), self.assertRaises(ValueError):
                E.require_guarded_dependencies({**review, "packages": [{"name": name}]})
        for path in ("amd64/KernelTraceControl.dll", "x86/KernelTraceControl.Win61.dll", "arm64/MSDIA140.dll",
                     "Dia2Lib.dll", "TraceReloggerLib.dll", "Microsoft.Diagnostics.Tracing.TraceEvent.dll",
                     "Microsoft.Diagnostics.FastSerialization.dll"):
            with self.subTest(member=path), self.assertRaises(ValueError):
                E.require_guarded_dependencies({**review, "artifacts": [{"bundleFiles": [{"path": path}]}]})

    def test_synthetic_dev_report_exact_shape_does_not_accept_raw_fields(self):
        p = self.root / "synthetic-report.json"
        report = {key: None for key in ("hardware", "collectorStatus", "diagnostics", "measurements", "actions", "syntheticDemo", "systemObservation", "analysisCollectedAtUtc")}
        report.update(schema="opti.dev.share.v1", createdAtUtc="2031-02-03T04:05:06Z", stage="startup", includedSections="all",
            build={"appVersion": G.VERSION, "sourceRevisionId": COMMIT, "devBuild": True, "legacyDevRawExportEnabled": False,
                "legacyEtwBlocked": True, "experimentalNativeControlCompiledIn": True, "includeExperimentalCapture": True,
                "nativeCaptureAvailable": False, "publicUpdateChannel": False})
        write(p, report); E.verify_dev_report(p, COMMIT)
        report["hardware"] = {"machine": "fixture-private"}; write(p, report)
        with self.assertRaises(ValueError): E.verify_dev_report(p, COMMIT)


if __name__ == "__main__":
    unittest.main()
