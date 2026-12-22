"""Offline CSV regression: dotnet build src/Opti.Cli -c Release && python3 tests/cli_frame_csv.py"""
import csv
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
CLI = Path(os.getenv("OPTI_CLI_DLL", ROOT / "src/Opti.Cli/bin/Release/net10.0/opti-cli.dll")).resolve()


@unittest.skipIf(os.name == "nt", "Offline non-Windows CLI test")
class FrameCsv(unittest.TestCase):
    def test_compare_preserves_raw_intervals_and_indices(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-frame-csv-") as tmp:
            work = Path(tmp)
            output = work / "frames.csv"
            sets = {"before": [[0.0004, 1000 / 60], [], [16.0001, 16.0002]],
                    "after": [[10, 1 / 3, 0.00001]]}
            expected = []
            for name, runs in sets.items():
                payload = [{"label": "private-run", "source": "ETW", "frameTimesMs": frames,
                            "conditions": {"processName": "private-game", "onAcPower": True}}
                           for frames in runs]
                (work / f"{name}.json").write_text(json.dumps(payload), encoding="utf-8")
                for run, frames in enumerate(runs, 1):
                    expected.extend((name, run, i, ms) for i, ms in enumerate(frames))

            proc = subprocess.run(
                ["dotnet", CLI, "compare", "before.json", "after.json", "--csv", output],
                cwd=tmp, stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30,
                env=dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                         DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1"))
            self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
            with output.open(encoding="utf-8", newline="") as stream:
                rows = csv.reader(stream)
                self.assertEqual(next(rows), ["set", "run", "frame", "frametime_ms"])
                actual = [(name, int(run), int(i), float(ms)) for name, run, i, ms in rows]
            self.assertEqual(expected, actual)
            self.assertEqual(set(work.iterdir()), {work / "before.json", work / "after.json", output})


    def test_require_evidence_changes_exit_only_and_preserves_requested_report(self):
        self.assertTrue(CLI.is_file(), f"Build Opti.Cli first or set OPTI_CLI_DLL: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-compare-exit-") as tmp:
            work = Path(tmp)
            env = dict(os.environ, OPTI_DATA_DIR=str(work / "data"), TMPDIR=tmp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def payload(count, frame_time):
                return [{"label": f"fixture-{run}", "source": "ETW", "frameTimesMs": [frame_time] * count,
                         "conditions": {"processName": "fixture-game", "onAcPower": True}}
                        for run in (1, 2)]

            (work / "before.json").write_text(json.dumps(payload(500, 20)), encoding="utf-8")
            (work / "short.json").write_text("[]", encoding="utf-8")
            (work / "after.json").write_text(json.dumps(payload(625, 16)), encoding="utf-8")

            def compare(after, *options):
                return subprocess.run(
                    ["dotnet", CLI, "compare", "before.json", after, *options],
                    cwd=tmp, stdin=subprocess.DEVNULL, capture_output=True,
                    encoding="utf-8", timeout=30, env=env)

            strict = compare("short.json", "--require-evidence", "--csv", "insufficient.csv")
            self.assertEqual(strict.returncode, 3, strict.stderr + strict.stdout)
            self.assertIn("недостаточно данных", strict.stdout)
            with (work / "insufficient.csv").open(newline="", encoding="utf-8") as stream:
                self.assertEqual(sum(1 for _ in stream), 1001)
            legacy = compare("short.json")
            self.assertEqual(legacy.returncode, 0, legacy.stderr + legacy.stdout)
            complete = compare("after.json", "--require-evidence")
            self.assertEqual(complete.returncode, 0, complete.stderr + complete.stdout)
            self.assertIn("стало лучше", complete.stdout)


if __name__ == "__main__":
    unittest.main()
