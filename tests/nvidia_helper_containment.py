"""Read-only source guard: no NVIDIA helper process or Windows API is invoked."""
from pathlib import Path
import re
import unittest

SRC = Path(__file__).resolve().parent.parent / "src"


def source(name):
    return (SRC / name).read_text(encoding="utf-8-sig")


class NvidiaHelperContainment(unittest.TestCase):
    def test_collection_only_has_an_internal_injected_runner(self):
        collector = source("Opti.Analysis/Collectors/ResizableBarCollector.cs")
        self.assertIn("private readonly IProcessRunner? _runner;", collector)
        self.assertIn("public ResizableBarCollector() { }", collector)
        self.assertIn("internal ResizableBarCollector(IProcessRunner runner) => _runner = runner;", collector)
        self.assertNotIn("ProcessRunner.Instance", collector)
        self.assertLess(collector.index("if (_runner is null ||"), collector.index('_runner.Run("nvidia-smi"'))
        self.assertEqual(2, collector.count('_runner.Run("nvidia-smi"'))
        for filename in ("Opti.Analysis/SystemAnalyzer.cs", "Opti.Workflow/OrdinaryAnalysis.cs"):
            self.assertIn("new ResizableBarCollector()", source(filename))

    def test_doctor_is_fixed_noncritical_unavailable_not_an_execution(self):
        doctor = source("Opti.Cli/Doctor.cs")
        self.assertIn('Check("nvidia-smi", () => (false, NvidiaSmiEvidencePolicy.UnavailableReason), critical: false);', doctor)
        self.assertEqual(1, doctor.casefold().count("nvidia-smi"))

    def test_measurement_production_route_is_cpu_only(self):
        probe = source("Opti.Workflow/Measuring/MeasureRunner.cs")
        self.assertIn("public void Sample() => SampleCpuOnly(CpuReadings);", probe)
        self.assertIn("Sample(() => null, cpu);", probe)
        self.assertNotIn("--query-gpu", probe)
        self.assertEqual(1, probe.casefold().count("nvidia-smi"))  # Positive fixture reason only.

    def test_legacy_dev_plan_can_never_emit_raw_nvidia_command(self):
        dev = source("Opti.Workflow/Dev/DevBundle.cs")
        self.assertNotIn("nvidia-smi", dev.casefold())
        self.assertNotIn("--query-gpu", dev)
        self.assertIn("NvidiaSmiEvidencePolicy.UnavailableReason", dev)

    def test_no_other_literal_helper_execution_or_query_arguments_in_production_sources(self):
        for path in SRC.rglob("*.cs"):
            if {"obj", "bin"}.intersection(path.parts):
                continue
            text = path.read_text(encoding="utf-8-sig")
            for line in text.splitlines():
                if not re.search(r'nvidia-smi|--query-gpu|clocks_throttle_reasons', line, re.I):
                    continue
                if re.search(r'\.Run\s*\(|Process\.Start|RunConsoleUtf8|RunPowerShell|yield return new\(', line):
                    self.assertEqual(SRC / "Opti.Analysis/Collectors/ResizableBarCollector.cs", path, line)
                    self.assertIn('_runner.Run("nvidia-smi"', line)
                if "--query-gpu" in line or "clocks_throttle_reasons" in line:
                    self.assertTrue(line.strip().startswith("///") or
                                    path == SRC / "Opti.Analysis/Collectors/ResizableBarCollector.cs", line)


if __name__ == "__main__":
    unittest.main()
