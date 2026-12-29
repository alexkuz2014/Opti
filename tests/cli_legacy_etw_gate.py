"""Run only on Linux Dot Cloud against an explicitly guarded Opti.Cli DLL. No native capture.

Set OPTI_CLI_DLL to the exact built candidate. All state/profile files are synthetic temporary fixtures.
"""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

TESTS = Path(__file__).resolve().parent
CLI = Path(os.environ.get("OPTI_CLI_DLL", str(TESTS.parent / "src/Opti.Cli/bin/Debug/net10.0/opti-cli.dll"))).resolve()


@unittest.skipIf(os.name == "nt", "This suite is an offline Linux CLI check only")
class LegacyEtwGate(unittest.TestCase):
    def test_refusal_precedes_host_initialization_and_profile_fallback_is_read_only(self):
        self.assertTrue(CLI.is_file(), f"Build guarded CLI first: {CLI}")
        with tempfile.TemporaryDirectory(prefix="opti-etw-gate-") as temp:
            work = Path(temp)
            data = work / "data"
            env = dict(os.environ, OPTI_DATA_DIR=str(data), TMPDIR=temp,
                       DOTNET_EnableDiagnostics="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")

            def run(*args, expected=2):
                proc = subprocess.run(["dotnet", str(CLI), *map(str, args)], cwd=work, env=env,
                                      stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30)
                self.assertEqual(expected, proc.returncode, proc.stdout + proc.stderr)
                self.assertNotIn("Unhandled exception", proc.stdout + proc.stderr)
                self.assertNotIn("StackTrace", proc.stdout + proc.stderr)
                return proc.stdout + proc.stderr

            for command in (("latency",), ("measure", "--mode", "game", "--out", work / "capture.json"),
                            ("measure", "--out", work / "capture.json"), ("run", "--mode", "game"),
                            ("ab", "--mode", "game"),
                            ("measure", "--mode", "presentmon", "--out", work / "capture.json"),
                            ("run", "--mode", "pm"), ("ab", "--mode", "presentmon")):
                output = run(*command)
                self.assertIn("проверочной сборке", output)
                self.assertIn("владения сессией Windows", output)
                self.assertFalse(data.exists())
                self.assertEqual([], list(work.iterdir()))

            profile = work / "source.json"
            original = (TESTS / "Opti.Tests" / "Profiles" / "laptop-optimus.json").read_bytes()
            profile.write_bytes(original)
            report = work / "analysis.json"
            output = run("analyze", "--profile", profile, "--dpc", 1, "--out", report, expected=0)
            self.assertIn("запись DPC/ISR отключена", output)
            result = json.loads(report.read_bytes())
            self.assertIsNone(result["profile"].get("dpc"))
            self.assertEqual(60, result["profile"]["displays"][0]["currentHz"])
            self.assertEqual(144, result["profile"]["displays"][0]["maxHzAtCurrentResolution"])
            self.assertNotIn("DISP_LOW_HZ", [row["id"] for row in result["findings"]])
            self.assertTrue(any("DPC/ISR" in e and "отключена" in e for e in result["profile"]["collectorErrors"]))
            self.assertEqual(original, profile.read_bytes())
            self.assertEqual({profile, report}, set(work.iterdir()))
            self.assertFalse(data.exists())


if __name__ == "__main__":
    unittest.main()
