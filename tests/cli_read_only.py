"""Non-Windows smoke test: dotnet build src/Opti.Cli -c Release && python3 tests/cli_read_only.py

Set OPTI_CLI_DLL for a build with a custom artifacts path. No live collectors or write commands.
"""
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
            self.assertIn("DISP_LOW_HZ", [f["id"] for f in result["findings"]])

            # Both accepted inputs must project the same still-pending 60 → 144 Hz change.
            for source in (profile, report):
                output = cli("plan", "--profile", source, "--goal", "fps")
                choices, marker, preview = output.partition("эмуляция")
                self.assertTrue(marker, "Expected a profile-only preview")
                self.assertIn("DISP_MAX_HZ", preview)
                self.assertIn("String:60 → String:144", preview)
                self.assertIn("POWER_THROTTLING_OFF", choices)
                self.assertNotIn("POWER_THROTTLING_OFF", preview)
                self.assertEqual(report.read_bytes(), analyzed)


if __name__ == "__main__":
    unittest.main()
