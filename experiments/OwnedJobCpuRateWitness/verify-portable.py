#!/usr/bin/env python3
"""Portable supplied-observation contract + native source guard check. No Windows/native launch."""
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parent
native = (root / "owned_job_cpu_windows.cpp").read_text(encoding="utf-8")
assert "constexpr bool NativeObservationEnabled=false;" in native
assert native.count("CreateProcessW(") == 1
assert native.count("ResumeThread(") == 1
for forbidden in ("OpenProcess(", "AssignProcessToJobObject(", "SuspendThread(", "TerminateProcess(", "TerminateJobObject(", "SetProcessInformation(", "ProcessIdToSessionId("):
    assert forbidden not in native, forbidden
assert "PROC_THREAD_ATTRIBUTE_JOB_LIST" in native and "PROC_THREAD_ATTRIBUTE_HANDLE_LIST" in native
assert "TokenSessionId" in native and "JobObjectCpuRateControlInformation" in native
assert "GetProcessTimes" in native and "membership(GetCurrentProcess(),job_.h,false)" in native
with tempfile.TemporaryDirectory(prefix="opti-owned-job-cpu-contract-") as temp:
    binary = Path(temp) / "contract"
    subprocess.run(["g++", "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pedantic", "-fsanitize=undefined",
                    "-fno-sanitize-recover=all", str(root / "owned_job_cpu_witness.cpp"),
                    str(root / "owned_job_cpu_witness_test.cpp"), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True)
print("OWNED_JOB_CPU_NATIVE_SOURCE_GUARDS passed; native_compile=0 native_run=0")
