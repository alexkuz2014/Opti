"""Structural guardrails, not a replacement for the real Windows SDK fixture."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "experiments/AntiStutterCapture/NativeSmoke"
CPP = (NATIVE / "owned_marker_smoke.cpp").read_text(encoding="utf-8")
PS = (ROOT / "tests/windows-owned-etw-smoke.ps1").read_text(encoding="utf-8")
CODE = re.sub(r"//[^\n]*", "", CPP)
METADATA = CODE.split("int describe_dxgi_manifest_only()", 1)[1].split("int run_smoke()", 1)[0]


class NativeFixtureSourceContract(unittest.TestCase):
    def test_only_acquired_control_handle_with_known_identity(self):
        self.assertIn("StartTraceW(&h,name(),&p.p)", CODE)
        self.assertEqual(len(re.findall(r"\bControlTraceW\(", CODE)), 2)
        self.assertIn("ControlTraceW(handle_,nullptr,&q.p,EVENT_TRACE_CONTROL_QUERY)", CODE)
        self.assertIn("ControlTraceW(handle_,nullptr,&after.p,EVENT_TRACE_CONTROL_STOP)", CODE)
        self.assertIn("if(!before_exact)", CODE)
        self.assertIn("stop_attempted_=true", CODE)
        self.assertIn("guid_equal(q.p.Wnode.Guid,id_)", CODE)
        for token in ("EVENT_TRACE_PRIVATE_LOGGER_MODE", "EVENT_TRACE_SYSTEM_LOGGER_MODE",
                      "EVENT_TRACE_KERNEL_LOGGER_MODE", "KERNEL_LOGGER_NAME",
                      "TraceSetInformation(", "TerminateProcess(", "TerminateThread("):
            self.assertNotIn(token, CODE)

    def test_only_ephemeral_fixture_provider_and_processing_handle(self):
        self.assertEqual(CODE.count("EnableTraceEx2("), 1)
        self.assertIn("EnableTraceEx2(own.control(),&provider,", CODE)
        self.assertIn("EventRegister(&provider,nullptr,nullptr,&registration)", CODE)
        self.assertIn("filter.Type=EVENT_FILTER_TYPE_PID", CODE)
        self.assertIn("GetProcessTimes(process.value,", CODE)
        self.assertIn("PROC_THREAD_ATTRIBUTE_HANDLE_LIST", CODE)
        self.assertIn("guid_equal(record->EventHeader.ProviderId,c->provider)", CODE)
        self.assertIn("guid_equal(marker,c->nonce)", CODE)
        self.assertEqual(set(re.findall(r"CloseTrace\((.*?)\)", CODE)), {"work_->handle"})
        self.assertIn("result==ERROR_SUCCESS", CODE)
        self.assertIn("late==0", CODE)
        self.assertIn("sentinel.inspect()", CODE)

    def test_metadata_only_path_has_no_capture_or_provider_activation(self):
        self.assertIn("0xca11c036", METADATA)
        self.assertIn("event_id=42", METADATA)
        self.assertIn("TdhEnumerateManifestProviderEvents(", METADATA)
        self.assertIn("TdhGetManifestEventInformation(", METADATA)
        self.assertIn("metadata_size>max_bytes", METADATA)
        self.assertIn("same_descriptor(info->EventDescriptor,event)", METADATA)
        for token in ("StartTrace", "ControlTrace", "EnableTraceEx2", "EventRegister",
                      "OpenTrace", "ProcessTrace", "UserData", "CreateProcess"):
            self.assertNotIn(token, METADATA)

    def test_fixture_explicit_host_guard_and_no_product_linkage(self):
        self.assertIn('RUNNER_ENVIRONMENT -cne \'github-hosted\'', PS)
        self.assertIn('OPTI_NATIVE_ETW_SMOKE_AUTHORIZED -cne \'1\'', PS)
        self.assertIn("WaitForExit(120000)", PS)
        self.assertIn("WaitForExit(30000)", PS)
        self.assertIn("exit 77", PS)
        self.assertIn("Get-FileHash", PS)
        self.assertNotIn("Invoke-WebRequest", PS)
        self.assertNotIn("Stop-Process", PS)
        for path in ROOT.rglob("*.csproj"):
            if not any(seg in {"obj", "bin", ".git"} for seg in path.parts):
                self.assertNotIn("NativeSmoke", path.read_text(encoding="utf-8-sig"), str(path))


if __name__ == "__main__":
    unittest.main()
