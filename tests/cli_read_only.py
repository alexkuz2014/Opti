"""Non-Windows smoke test: dotnet build src/Opti.Cli -c Release && python3 tests/cli_read_only.py

Set OPTI_CLI_DLL for a build with a custom artifacts path. For a separately
built engineering controller artifact, set OPTI_EXPECT_EXPERIMENTAL_CAPTURE=1;
the expected marker is false by default. No live collectors or write commands.
"""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


TESTS = Path(__file__).resolve().parent
CLI = Path(os.getenv("OPTI_CLI_DLL", TESTS.parent / "src/Opti.Cli/bin/Release/net10.0/opti-cli.dll")).resolve()


@unittest.skipIf(os.name == "nt", "Offline non-Windows CLI test")
class ReadOnlyCli(unittest.TestCase):
    def test_analyze_and_plan_only_write_the_requested_report(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-cli-") as tmp:
            work = Path(tmp)
            original = (TESTS / "Opti.Tests/Profiles/laptop-optimus.json").read_bytes()
            profile, report = work / "source.json", work / "analysis.json"
            profile.write_bytes(original)
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def cli(*args):
                proc = subprocess.run(["dotnet", CLI, *args], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True,
                                      encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
                self.assertEqual(profile.read_bytes(), original)
                # A real apply creates a session, a persistent journal and potentially backups.
                self.assertEqual(set(work.iterdir()), {profile, report})
                return proc.stdout

            cli("analyze", "--profile", profile, "--out", report)
            analyzed = report.read_bytes()
            result = json.loads(analyzed)
            self.assertEqual(result["profile"]["displays"][0]["currentHz"], 60)
            self.assertEqual(result["profile"]["displays"][0]["maxHzAtCurrentResolution"], 144)
            self.assertNotIn("DISP_LOW_HZ", [f["id"] for f in result["findings"]])

            # Old profiles preserve historical numbers but lack compatible local enumeration evidence.
            # Even profile-only planning must not advertise a new refresh action.
            for source in (profile, report):
                output = cli("plan", "--profile", source, "--goal", "fps")
                choices, marker, preview = output.partition("эмуляция")
                self.assertTrue(marker, "Expected a profile-only preview")
                self.assertNotIn("DISP_MAX_HZ", preview)
                self.assertNotIn("String:60 → String:144", preview)
                self.assertIn("перед сменой частоты заново проверьте", choices)
                self.assertIn("POWER_THROTTLING_OFF", choices)
                self.assertNotIn("POWER_THROTTLING_OFF", preview)
                self.assertEqual(report.read_bytes(), analyzed)


    def test_imported_compatible_display_observation_is_historical_even_with_local_flag(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-display-import-") as tmp:
            work = Path(tmp)
            profile, report = work / "source.json", work / "analysis.json"
            source = json.loads((TESTS / "Opti.Tests/Profiles/laptop-optimus.json").read_bytes())
            mode = source["displays"][0]
            mode.update(compatibleRefreshModeBitsPerPixel=32, hasLocalCompatibleRefreshObservation=True)
            original = json.dumps(source, ensure_ascii=False).encode()
            profile.write_bytes(original)
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def run(*args):
                result = subprocess.run(["dotnet", CLI, *args], env=env, cwd=work,
                                        stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
                self.assertEqual(profile.read_bytes(), original)
                self.assertFalse((work / "data").exists())
                return result.stdout

            run("analyze", "--profile", profile, "--out", report)
            result = json.loads(report.read_bytes())
            mode = result["profile"]["displays"][0]
            self.assertEqual(32, mode["compatibleRefreshModeBitsPerPixel"])
            self.assertNotIn("hasLocalCompatibleRefreshObservation", mode)
            finding = next(f for f in result["findings"] if f["id"] == "DISP_LOW_HZ")
            self.assertEqual("Advice", finding["severity"])
            self.assertEqual([], finding["fixIds"])
            self.assertIn("заново проверьте", finding["explanation"])
            for path in (profile, report):
                output = run("plan", "--profile", path, "--goal", "fps")
                choices, marker, preview = output.partition("эмуляция")
                self.assertTrue(marker)
                self.assertNotIn("DISP_MAX_HZ", preview)
                self.assertNotIn("String:60 → String:144", preview)
                self.assertIn("перед сменой частоты заново проверьте", choices)
            self.assertEqual({profile, report}, set(work.iterdir()))


    def test_stutter_import_remains_passive_and_exposes_only_aggregate_fields(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-stutter-cli-") as tmp:
            work = Path(tmp)
            valid, malformed, old = (work / name for name in ("private-report.json", "broken.json", "unsupported.json"))
            # Exercise the actual CLI with a structured synthetic session above the superseded 8 MiB limit.
            detail = {"window": "synthetic private window", "note": "report text only",
                      "samples": [{"interval_ms": 16.67, "state": "synthetic sample", "counter": 2}] * 420}
            reports = [detail for _ in range(500)]
            files = {
                valid: json.dumps({
                    "session_schema": "1.1", "tool_version": "0.16.2", "exported_utc": "2025-01-02T03:04:05Z",
                    "reports": reports, "benchmark_summary": {"schema_version": "1.5", "total_triggers": 496,
                                                                 "total_frames": 0, "duration_ms": 0.0, "target_pid": 0,
                            "target_process": "synthetic private target", "audio_glitches_detected": 2, "judder_episodes": 1,
                            "culprits": [{"hypothesis": "gpu_pipeline_stall", "count": 16, "top_driver": "synthetic private driver"},
                                         {"hypothesis": "dpc_isr_spike", "count": 2},
                                         {"hypothesis": "private-unrecognized", "count": 1}],
                            "tag_stats": [{"tag": "GAME_ENGINE", "count": 16}, {"tag": "EXTERNAL_CONTENTION", "count": 2}]},
                }).encode(),
                malformed: b'{"session_schema":"1.1","reports":[',
                old: b'{"session_schema":"0.9","reports":[]}',
            }
            self.assertGreater(len(files[valid]), 10 * 1024 * 1024)
            for path, content in files.items():
                path.write_bytes(content)
            state = work / "data"
            env = dict(os.environ, OPTI_DATA_DIR=str(state), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def run(*args, expected=0, existing_state=False):
                proc = subprocess.run(["dotnet", CLI, "stutter-import", *args], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True,
                                      encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, expected, proc.stderr + proc.stdout)
                for path, content in files.items():
                    self.assertEqual(path.read_bytes(), content)
                    self.assertNotIn(path.name, proc.stderr + proc.stdout)
                self.assertNotIn("synthetic private window", proc.stdout + proc.stderr)
                self.assertNotIn("report text only", proc.stdout + proc.stderr)
                for marker in ("synthetic private target", "synthetic private driver", "private-unrecognized", "target_pid", "top_driver"):
                    self.assertNotIn(marker, proc.stdout + proc.stderr)
                self.assertEqual(set(work.iterdir()), set(files) | ({state} if existing_state else set()))
                if existing_state:
                    self.assertEqual(set(state.iterdir()), {state / "sentinel.txt"})
                    self.assertEqual((state / "sentinel.txt").read_bytes(), b"synthetic existing state")
                return proc.stdout

            self.assertEqual(json.loads(run(valid)), {
                "source": "Stuttometer", "schemaVersion": "1.1", "toolVersion": "0.16.2",
                "exportedUtc": "2025-01-02T03:04:05+00:00", "detailCount": 500,
                "detailCountKind": "exportedReportObjects", "summaryCount": 496,
                "summaryCountKind": "reportedStutterTriggers", "isPartial": None,
                "framesPerSecond": None, "diagnosticsOnly": True,
                "reportedBenchmark": {
                    "targetScope": "noFixedTarget", "frameCount": 0, "frameSeriesDurationMs": None,
                    "audioGlitchCount": 2, "judderEpisodeCount": 1,
                    "hypotheses": {"status": "reported", "rows": [
                        {"category": "gpuPipelineStall", "count": 16}, {"category": "dpcIsrSpike", "count": 2}
                    ], "omittedUnknownRows": 1},
                    "attributions": {"status": "reported", "rows": [
                        {"category": "gameEngine", "count": 16}, {"category": "externalContention", "count": 2}
                    ], "omittedUnknownRows": 0},
                },
                "detailBreakdown": {
                    "frameLikeReports": 0, "audioReports": 0, "otherOrUnrecognizedReports": 500,
                    "namedFrameReports": 0, "unattributedFrameReports": 0, "omittedFrameReports": 0,
                    "audioRowsWithKnownGlitchCount": 0, "sumReportedGlitchCount": None,
                    "audioEvidence": None, "detailTimestampsKnown": 0, "observedDetailSpanSeconds": None,
                    "suggestedFocus": "ambiguousOrIncomplete", "suggestedOrdinal": None,
                    "isVerifiedTarget": False, "processRows": [],
                },
            })
            for args in ((malformed,), (old,), (), (valid, "--apply")):
                self.assertEqual(run(*args, expected=2), "")
            state.mkdir()
            (state / "sentinel.txt").write_bytes(b"synthetic existing state")
            self.assertEqual(json.loads(run(valid, existing_state=True))["detailCount"], 500)


    def test_stutter_import_exact_64mib_and_one_byte_over_are_distinct(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-stutter-boundary-") as tmp:
            work = Path(tmp)
            report = work / "synthetic-boundary.json"
            state = work / "data"
            # Structurally valid small report followed by legal JSON whitespace. No oversized token.
            prefix = b'{"session_schema":"1.1","reports":[{},{}],"benchmark_summary":{"schema_version":"1.5","total_triggers":1}}'
            cap = 64 * 1024 * 1024
            padding = b" " * (64 * 1024)
            with report.open("xb") as f:
                f.write(prefix)
                left = cap - len(prefix)
                while left:
                    amount = min(len(padding), left)
                    f.write(padding[:amount])
                    left -= amount
            env = dict(os.environ, OPTI_DATA_DIR=str(state), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def digest():
                with report.open("rb") as f:
                    sha = hashlib.sha256()
                    for chunk in iter(lambda: f.read(1024 * 1024), b""):
                        sha.update(chunk)
                    return sha.hexdigest()

            def run(expected, size):
                self.assertEqual(report.stat().st_size, size)
                original = digest()
                proc = subprocess.run(["dotnet", CLI, "stutter-import", report], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True,
                                      encoding="utf-8", timeout=60)
                self.assertEqual(proc.returncode, expected, proc.stderr + proc.stdout)
                self.assertEqual(digest(), original)
                self.assertEqual(set(work.iterdir()), {report})
                self.assertNotIn(report.name, proc.stderr + proc.stdout)
                return proc

            accepted = json.loads(run(0, cap).stdout)
            self.assertEqual(accepted["detailCount"], 2)
            self.assertEqual(accepted["summaryCount"], 1)
            self.assertIsNone(accepted["isPartial"])
            self.assertIsNone(accepted["framesPerSecond"])
            with report.open("ab") as f:
                f.write(b" ")
            oversized = run(2, cap + 1)
            self.assertEqual(oversized.stdout, "")
            self.assertIn("64 МиБ", oversized.stderr)

    def test_built_in_stutter_demo_does_not_create_state_or_fetch_any_tool(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-stutter-demo-") as tmp:
            work = Path(tmp)
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
            for mode in ("game", "app", "pc"):
                proc = subprocess.run(["dotnet", CLI, "stutter-demo", mode], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, 0, proc.stderr)
                self.assertEqual(proc.stderr, "")
                result = json.loads(proc.stdout)
                self.assertEqual(result["mode"], mode)
                self.assertTrue(result["synthetic"])
                self.assertFalse(result["nativeCaptureAvailable"])
                # Ordinary builds omit the controller; a separately selected engineering
                # build contains it, but neither build may activate the unvalidated path.
                engineering = os.getenv("OPTI_EXPECT_EXPERIMENTAL_CAPTURE", "0")
                self.assertIn(engineering, ("0", "1"))
                self.assertEqual(result["experimentalNativeControlCompiledIn"], engineering == "1")
                self.assertFalse(result["hasNativeEvidence"])
                self.assertFalse(result["comparable"])
                self.assertGreater(result["reportedObservations"], 0)
                if mode == "pc":
                    self.assertIsNone(result["observedIntervals"])
                else:
                    self.assertGreater(result["observedIntervals"], 0)
                self.assertEqual(result["syntheticGpuAlignedWindows"], 3 if mode == "game" else None)
                self.assertEqual(result["syntheticLongEpisodeCount"], None if mode == "pc" else 3)
                self.assertIn("не измерение вашего ПК", result["summary"])
                self.assertEqual(list(work.iterdir()), [])
            for args in (("unknown",), (), ("game", "--apply")):
                proc = subprocess.run(["dotnet", CLI, "stutter-demo", *args], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, 2)
                self.assertEqual(proc.stdout, "")
                self.assertEqual(list(work.iterdir()), [])


    def test_ndjson_import_never_projects_raw_identity_or_creates_state(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-events-import-") as tmp:
            work = Path(tmp)
            valid, malformed = work / "synthetic.ndjson", work / "broken.ndjson"
            meta = {"v":3, "type":"meta", "time_domain":"qpc", "qpc_freq":1000000, "sync_qpc":1234,
                    "sync_utc":132000000000000000}
            evt = {"v":3, "ts_qpc":2000, "cat":"DXGI", "id":42, "op":1, "pid":735123, "tid":981234,
                   "cpu":0, "dur_us":16667, "aux":0, "flags":0, "p":735123981234}
            extra = dict(evt, ts_qpc=3000, cat="fixture-private-unknown-name")
            valid.write_text("\n".join(json.dumps(row, separators=(",", ":")) for row in (meta, evt, extra)) + "\n", encoding="utf-8")
            malformed.write_text('{"v":3,', encoding="utf-8")
            original = {f: f.read_bytes() for f in (valid, malformed)}
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
            for path, code in ((valid, 0), (malformed, 2)):
                proc = subprocess.run(["dotnet", CLI, "stutter-events", path], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, code, proc.stderr)
                self.assertEqual(set(work.iterdir()), set(original))
                for f, data in original.items():
                    self.assertEqual(f.read_bytes(), data)
                    self.assertNotIn(f.name, proc.stdout + proc.stderr)
                for value in ("735123", "981234", "fixture-private-unknown-name"):
                    self.assertNotIn(value, proc.stdout + proc.stderr)
                if code == 0:
                    result = json.loads(proc.stdout)
                    self.assertEqual(result["schemaVersion"], 3)
                    self.assertEqual(result["metadataRows"], 1)
                    self.assertEqual(result["eventRows"], 2)
                    self.assertEqual(result["unknownCategoryRows"], 1)
                    self.assertEqual(result["categoryCounts"], [{"category":"DXGI", "recordCount":1}])
                    self.assertIsNone(result["captureComplete"])
                    self.assertIsNone(result["reportedLostEvents"])
                    self.assertIsNone(result["framesPerSecond"])
                    self.assertFalse(result["canAuthorizeActions"])
                    self.assertEqual(proc.stderr, "")
                else:
                    self.assertEqual(proc.stdout, "")


    def test_trial_demo_exposes_distinct_receipts_without_system_actions(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-trial-demo-") as tmp:
            work = Path(tmp)
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
            for scenario in ("improved", "unchanged", "incomplete", "conflict", "cancelled"):
                proc = subprocess.run(["dotnet", CLI, "stutter-trial-demo", scenario], env=env, cwd=work,
                                      stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(proc.returncode, 0, proc.stderr)
                result = json.loads(proc.stdout)
                self.assertTrue(result["simulated"])
                self.assertFalse(result["nativeEvidence"])
                self.assertFalse(result["comparable"])
                if scenario == "improved":
                    self.assertEqual(result["outcome"], "TrialEffectObservedAndReverted")
                    self.assertTrue(result["intentConfirmed"])
                    self.assertTrue(result["applyReadbackVerified"])
                    self.assertTrue(result["rollbackReadbackVerified"])
                    self.assertTrue(result["journalRetired"])
                elif scenario == "incomplete":
                    self.assertEqual(result["outcome"], "RecommendationOnly")
                    self.assertFalse(result["intentConfirmed"])
                elif scenario == "conflict":
                    self.assertEqual(result["outcome"], "RecoveryReviewRequired")
                    self.assertFalse(result["rollbackReadbackVerified"])
                self.assertEqual(list(work.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
