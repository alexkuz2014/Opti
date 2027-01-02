"""Actual MSBuild property/item regression; evaluation/metadata targets only.
No restore, build, network, Windows/native calls, package download or release.
Run with installed/cached .NET SDK, optionally OPTI_TEST_DOTNET=/path/to/dotnet.
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]
DOTNET = os.environ.get("OPTI_TEST_DOTNET") or shutil.which("dotnet")
VERSIONS = ("2.4.0", "2.4.0-preview.4", "2.4.1")
PROJECTS = (
    "src/Opti.Measure/Opti.Measure.csproj",
    "src/Opti.Workflow/Opti.Workflow.csproj",
    "src/Opti.App/Opti.App.csproj",
    "src/Opti.Cli/Opti.Cli.csproj",
    "tests/Opti.Tests/Opti.Tests.csproj",
)
PROPS = (
    "Version,OptiBlockUnsafeLegacyEtw,_OptiLegacyEtwBlocked,"
    "OptiPreviewGateRequired,OptiPublicUpdateChannel,DefineConstants,OptiIncludeExperimentalCapture"
)
ADVERSE = (
    "-p:OptiBlockUnsafeLegacyEtw=false", "-p:_OptiLegacyEtwBlocked=false",
    "-p:OptiPreviewGateRequired=false", "-p:OptiPublicUpdateChannel=true",
    "-p:OptiNativeCaptureAvailable=true", "-p:DefineConstants=OVERRIDE_TEST",
    "-p:OptiIncludeExperimentalCapture=true", "-p:DevBuild=true",
    "-p:_OptiDevBuild=false", "-p:_OptiEmbeddedCapture=false",
)


@unittest.skipUnless(DOTNET, "installed/cached .NET SDK required for actual MSBuild assertions")
class PermanentCaptureGates(unittest.TestCase):
    def invoke(self, project, version, adverse, extra=(), target=None, get=True):
        args = [DOTNET, "msbuild", project, "-nologo", "-verbosity:quiet",
                "-p:EnableWindowsTargeting=true"]
        if version is not None:
            args.append(f"-p:Version={version}")
        if adverse:
            args.extend(ADVERSE)
        args.extend(extra)
        if target:
            args.append(f"-target:{target}")
        if get:
            args.extend([f"-getProperty:{PROPS}", "-getItem:PackageReference,ProjectReference,AssemblyMetadata"])
        env = os.environ.copy()
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
        return subprocess.run(args, cwd=ROOT, env=env, text=True, capture_output=True, timeout=60, check=False)

    def test_stable_and_preview_default_and_hostile_globals(self):
        for version in VERSIONS:
            for adverse in (False, True):
                for project in PROJECTS:
                    with self.subTest(version=version, adverse=adverse, project=project):
                        entry = project.startswith(("src/Opti.App/", "src/Opti.Cli/"))
                        target = "OptiPermanentGateCheck,OptiEntryBuildIdentity" if entry else "OptiPermanentGateCheck"
                        result = self.invoke(project, version, adverse, target=target)
                        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                        data = json.loads(result.stdout)
                        props, items = data["Properties"], data["Items"]
                        self.assertEqual(version, props["Version"])
                        self.assertEqual("true", props["OptiBlockUnsafeLegacyEtw"])
                        self.assertEqual("true", props["_OptiLegacyEtwBlocked"])
                        self.assertEqual("false", props["OptiPublicUpdateChannel"])
                        self.assertEqual("true" if "-preview" in version else "false", props["OptiPreviewGateRequired"])
                        self.assertEqual("true" if adverse else "false", props["OptiIncludeExperimentalCapture"])
                        symbols = props["DefineConstants"].split(";")
                        self.assertIn("OPTI_BLOCK_UNSAFE_LEGACY_ETW", symbols)
                        if adverse:
                            self.assertIn("OVERRIDE_TEST", symbols)
                        self.assertFalse(any(row["Identity"] == "Microsoft.Diagnostics.Tracing.TraceEvent"
                                             for row in items["PackageReference"]))
                        if project.startswith("src/Opti.Workflow/"):
                            fixture_refs = [r for r in items["ProjectReference"] if
                                            "Opti.AntiStutterCapture.Experimental.csproj" in r["Identity"]]
                            self.assertEqual(1 if adverse else 0, len(fixture_refs))
                            self.assertEqual(adverse, "OPTI_EXPERIMENTAL_CAPTURE" in symbols)
                        metadata = {row["Identity"]: row["Value"] for row in items["AssemblyMetadata"]}
                        if entry or project.startswith("src/Opti.Workflow/"):
                            self.assertEqual("false", metadata["OptiPublicUpdateChannel"])
                        if entry:
                            self.assertEqual("true", metadata["OptiLegacyEtwBlocked"])
                            self.assertEqual("false", metadata["OptiNativeCaptureAvailable"])
                            self.assertEqual("false", metadata["OptiLegacyDevRawExportEnabled"])
                            self.assertEqual("true" if adverse else "false",
                                             metadata["OptiExperimentalNativeControlCompiledIn"])
                            self.assertEqual("true" if adverse else "false",
                                             metadata["OptiIncludeExperimentalCapture"])
                            self.assertEqual("true" if adverse and project.startswith("src/Opti.App/") else "false",
                                             metadata["OptiDevBuild"])

    def test_current_source_default_version_keeps_release_safety_gates(self):
        for project in PROJECTS:
            with self.subTest(project=project):
                entry = project.startswith(("src/Opti.App/", "src/Opti.Cli/"))
                target = "OptiPermanentGateCheck,OptiEntryBuildIdentity" if entry else "OptiPermanentGateCheck"
                result = self.invoke(project, None, False, target=target)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                data = json.loads(result.stdout)
                props, items = data["Properties"], data["Items"]
                self.assertEqual("2.4.1", props["Version"])
                self.assertEqual("true", props["OptiBlockUnsafeLegacyEtw"])
                self.assertEqual("true", props["_OptiLegacyEtwBlocked"])
                self.assertEqual("false", props["OptiPreviewGateRequired"])
                self.assertEqual("false", props["OptiPublicUpdateChannel"])
                self.assertEqual("false", props["OptiIncludeExperimentalCapture"])
                self.assertIn("OPTI_BLOCK_UNSAFE_LEGACY_ETW", props["DefineConstants"].split(";"))
                metadata = {row["Identity"]: row["Value"] for row in items["AssemblyMetadata"]}
                if entry:
                    self.assertEqual("false", metadata["OptiNativeCaptureAvailable"])
                    self.assertEqual("false", metadata["OptiExperimentalNativeControlCompiledIn"])
                    self.assertEqual("false", metadata["OptiPublicUpdateChannel"])

    def test_missing_props_cannot_pass_late_policy_target(self):
        result = self.invoke(PROJECTS[0], VERSIONS[0], True,
                             extra=("-p:ImportDirectoryBuildProps=false", "-p:TargetFramework=net10.0"),
                             target="OptiPermanentGateCheck", get=False)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Opti safety policy must block", result.stdout + result.stderr)

    def test_missing_compiler_symbol_cannot_pass_late_policy_target(self):
        result = self.invoke(PROJECTS[0], VERSIONS[0], False,
                             extra=("-p:ImportDirectoryBuildProps=false", "-p:TargetFramework=net10.0",
                                    "-p:OptiBlockUnsafeLegacyEtw=true", "-p:_OptiLegacyEtwBlocked=true",
                                    "-p:OptiPublicUpdateChannel=false", "-p:DefineConstants=NOT_THE_GUARD"),
                             target="OptiPermanentGateCheck", get=False)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Opti permanent legacy ETW compiler guard is missing", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
