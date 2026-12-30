#!/usr/bin/env python3
"""Build-only readiness gate for the disabled owned Job CPU fixture.

No execution, no process witness, no mutation of the native gate. The default
invocation performs source preflight only. Compile mode requires a separately
approved exact hosted Windows SDK/toolchain workflow; the checks here are not
authorization and do not authenticate the hosted event or SDK by themselves.
"""
from pathlib import Path
import argparse
import hashlib
import json
import os
import re
import struct
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
SOURCES = {
    "owned_job_cpu_windows.cpp": "ff2fe8403c036ae7639f1909004f6849a9c59f713aa7cbf507f6beffa89ff14a",
    "owned_job_cpu_witness.cpp": "90517caba61adc8a418d3cc17b4aab490346cd1d956e5efdabb52f2a506639a7",
    "owned_job_cpu_witness.hpp": "7f31a620b30c7255123dc9f8535d14e3266a69a26594bf9e8865fdc279cbf32b",
}
HOST = {
    "OPTI_OWNED_JOB_CPU_COMPILE_ONLY": "1",
    "GITHUB_ACTIONS": "true",
    "RUNNER_ENVIRONMENT": "github-hosted",
    "RUNNER_OS": "Windows",
    "RUNNER_ARCH": "X64",
    "GITHUB_REPOSITORY": "alexkuz2014/Opti",
    "GITHUB_REPOSITORY_ID": "1449877776",
    "VSCMD_ARG_TGT_ARCH": "x64",
}
FORBIDDEN = (
    "OpenProcess(", "AssignProcessToJobObject(", "SuspendThread(",
    "TerminateProcess(", "TerminateJobObject(", "SetProcessInformation(",
    "ProcessIdToSessionId(",
)
# CL/_CL_ and LINK/_LINK_ can inject command-line switches; never inherit them.
# Environment include/library/SDK identity still requires separate exact review.
FLAG_ENV = {"CL", "_CL_", "LINK", "_LINK_", "LINK_REPRO", "LINK_REPRO_TARGET"}

class Refused(Exception):
    pass

def sha(data):
    return hashlib.sha256(data).hexdigest()

def exact_source(root):
    copies = {}
    for name, expected in SOURCES.items():
        path = root / name
        if not path.is_file() or path.is_symlink():
            raise Refused("source-missing")
        data = path.read_bytes()
        if sha(data) != expected:
            raise Refused("source-hash")
        copies[name] = data
    native = copies["owned_job_cpu_windows.cpp"].decode("utf-8")
    if (native.count("constexpr bool NativeObservationEnabled=false;") != 1
            or native.count("CreateProcessW(") != 1
            or native.count("ResumeThread(") != 1
            or any(word in native for word in FORBIDDEN)):
        raise Refused("source-guard")
    return copies

def check_host(platform_name, environment):
    # No runtime witness opt-in is accepted on this build-only path.
    if platform_name != "nt":
        raise Refused("non-windows")
    if any(environment.get(k) != v for k, v in HOST.items()):
        raise Refused("host-scope")
    if environment.get("OPTI_OWNED_JOB_CPU_RATE_WITNESS"):
        raise Refused("runtime-gate")
    if environment.get("OPTI_ECOQOS_GUARDIAN_WINDOWS_SMOKE") or environment.get("OPTI_BRAIN_HOSTED_GPU_PREFERENCE_WITNESS"):
        raise Refused("conflicting-witness")

def sanitized_environment(environment):
    return {k: v for k, v in environment.items() if k.upper() not in FLAG_ENV}

def validate_tool(path, expected, leaf):
    if not expected or not re.fullmatch(r"[0-9a-f]{64}", expected):
        raise Refused("tool-hash-format")
    if not path or not path.is_absolute() or path.name.lower() != leaf or path.is_symlink() or not path.is_file():
        raise Refused("tool-path")
    if not 1 <= path.stat().st_size <= 64*1024*1024:
        raise Refused("tool-size")
    if sha(path.read_bytes()) != expected:
        raise Refused("tool-hash")
    return path

def compile_commands(compiler, linker):
    # Explicit separate compile and link; the fixture executable is never launched.
    common = [str(compiler), "/nologo", "/std:c++17", "/EHsc", "/W4", "/WX",
              "/permissive-", "/Zc:__cplusplus", "/Od", "/MT", "/c"]
    return [
        common + ["/Fowitness.obj", "owned_job_cpu_witness.cpp"],
        common + ["/Fonative.obj", "owned_job_cpu_windows.cpp"],
        [str(linker), "/NOLOGO", "/MACHINE:X64", "/SUBSYSTEM:CONSOLE", "/INCREMENTAL:NO",
         "/OPT:NOREF", "/OUT:owned_job_compile_only.exe", "witness.obj", "native.obj",
         "kernel32.lib", "advapi32.lib", "bcrypt.lib"],
    ]

def pe_x64_console(data):
    """Bounded PE header sanity only, not validation of every image/import."""
    if len(data) < 0x40 or len(data) > 32 * 1024 * 1024 or data[:2] != b"MZ":
        return False
    offset = struct.unpack_from("<I", data, 0x3c)[0]
    if offset < 0x40 or offset > len(data)-24 or data[offset:offset+4] != b"PE\0\0":
        return False
    machine, sections, _, _, _, optional_size, flags = struct.unpack_from("<HHIIIHH", data, offset+4)
    optional = offset+24
    if (machine != 0x8664 or not 1 <= sections <= 96 or not flags & 0x0002
            or flags & 0x2000 or optional_size < 112 or optional_size > len(data)-optional
            or sections*40 > len(data)-optional-optional_size):
        return False
    return (struct.unpack_from("<H", data, optional)[0] == 0x20b
            and struct.unpack_from("<I", data, optional+16)[0] != 0
            and struct.unpack_from("<H", data, optional+68)[0] == 3)

def diagnostic_codes(data):
    # Return only fixed MSVC diagnostic identifiers, not raw text or local paths.
    return ",".join(code.decode("ascii") for code in sorted(set(re.findall(rb"\b(?:C|LNK)[0-9]{4}\b", data[:65536])))[:12])


def compile_only(args, copies):
    check_host(os.name, os.environ)
    compiler = validate_tool(args.compiler, args.compiler_sha256, "cl.exe")
    linker = validate_tool(args.linker, args.linker_sha256, "link.exe")
    if compiler.parent != linker.parent:
        raise Refused("different-tool-directory")
    # No shell, no user command, no output execution; only three fixed build steps.
    with tempfile.TemporaryDirectory(prefix="opti-job-compile-only-") as temp:
        directory = Path(temp)
        for name, data in copies.items():
            (directory/name).write_bytes(data)
        steps = ("contract-compile", "windows-compile", "windows-link")
        for step, command in zip(steps, compile_commands(compiler, linker)):
            try:
                with tempfile.TemporaryFile() as diagnostic:
                    completed = subprocess.run(command, cwd=directory, env=sanitized_environment(os.environ),
                                               check=False, timeout=120, stdout=diagnostic, stderr=subprocess.STDOUT)
                    if completed.returncode != 0:
                        diagnostic.seek(0)
                        codes = diagnostic_codes(diagnostic.read(65536))
                        raise Refused(step + "-failed" + (":" + codes if codes else ""))
            except subprocess.TimeoutExpired:
                raise Refused(step + "-timeout") from None
            except (subprocess.SubprocessError, OSError):
                raise Refused(step + "-launch-failed") from None
        exact_source(directory)
        # Recheck source/tool bytes after build; this is not atomic toolchain custody.
        validate_tool(compiler, args.compiler_sha256, "cl.exe")
        validate_tool(linker, args.linker_sha256, "link.exe")
        output = directory/"owned_job_compile_only.exe"
        if not output.is_file() or output.is_symlink() or output.stat().st_size > 32*1024*1024:
            raise Refused("output-file")
        data = output.read_bytes()
        if not pe_x64_console(data):
            raise Refused("output-pe")
        return {"sourcePreflight": True, "compileCompleted": True, "linkedPeX64Console": True,
                "binarySha256": sha(data), "binaryBytes": len(data), "nativeRun": False,
                "production": False, "gameFps": False, "foreignQuality": False}

def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compile-only", action="store_true")
    parser.add_argument("--compiler", type=Path)
    parser.add_argument("--compiler-sha256")
    parser.add_argument("--linker", type=Path)
    parser.add_argument("--linker-sha256")
    args = parser.parse_args(argv)
    try:
        copies = exact_source(ROOT)
        if args.compile_only:
            result = compile_only(args, copies)
        else:
            if any((args.compiler, args.compiler_sha256, args.linker, args.linker_sha256)):
                raise Refused("compile-mode-required")
            result = {"sourcePreflight": True, "compileCompleted": False, "linkedPeX64Console": False,
                      "nativeRun": False, "production": False, "gameFps": False, "foreignQuality": False}
        print(json.dumps(result, sort_keys=True))
        return 0
    except (Refused, OSError, UnicodeError) as error:
        print(json.dumps({"refused": str(error) if isinstance(error, Refused) else "source-or-file-error",
                          "nativeRun": False, "production": False}, sort_keys=True))
        return 2

if __name__ == "__main__":
    raise SystemExit(main())
