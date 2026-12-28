"""Bounded, static-only provenance of the existing TerminateProcess denial.

No fixture execution, raw tool output, binary upload or admission decision. The
caller still executes the original deny predicate independently of this receipt.
"""
from __future__ import annotations

import argparse
import bisect
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import stat
import subprocess
import time

CAP = 64 * 1024 * 1024
MAX_RECORDS = 16
DEADLINE_SECONDS = 180
TERM = re.compile(r"(?i)(?<![A-Za-z0-9_])(?:__imp_)?TerminateProcess(?![A-Za-z0-9_])")
SELF = re.compile(r"(?i)(?<![A-Za-z0-9_])(?:__imp_)?GetCurrentProcess(?![A-Za-z0-9_])")
MEMBER = re.compile(r"[A-Za-z0-9_.-]{1,94}\.obj", re.I)
CRT_LIBS = {"libcmt.lib", "libvcruntime.lib", "libcpmt.lib", "libucrt.lib"}
KNOWN_LIBS = CRT_LIBS | {"kernel32.lib"}
# Only candidate CRT member names, and only if independently reported by the
# exact link as a referent and uniquely listed by that official installed lib.
EXTRACT_NAMES = {stem + ext for stem in (
    "invalid_parameter", "invoke_watson", "gs_report", "gs_support", "gs_failure",
    "abort", "exit", "cexit", "terminate", "startup", "dll_dllmain", "exe_common",
    "utility", "miscwinsupp", "winapi_thunks", "security_check_cookie", "purevirt",
) for ext in (".obj", ".c.obj", ".cpp.obj")}
PUBLIC_LABELS = {"_invoke_watson", "_invalid_parameter_noinfo_noreturn", "_exit", "abort",
                 "_cexit", "_c_exit", "__report_gsfailure", "__scrt_fastfail",
                 "_crt_terminate_process", "__security_check_cookie"}


def name_only(value: str) -> str:
    return re.split(r"[/\\]", value.strip().strip('"'))[-1]


def classify_member(value: str, expected: dict[str, str]) -> dict:
    # The raw trace can contain full paths; return only approved library name and
    # validated member basename, or a fixed unknown category. Never echo input.
    m = re.search(r"(?i)([A-Za-z0-9_.-]+\.lib)\(([^()\r\n]+)\)\s*$", value.strip())
    if m:
        lib = m.group(1).lower()
        member = name_only(m.group(2))
        if lib == "kernel32.lib" and member.lower() == "kernel32.dll":
            return {"kind": "known-kernel-import-member", "library": lib, "member": "kernel32.dll"}
        if lib in KNOWN_LIBS and MEMBER.fullmatch(member):
            return {"kind": "known-library-member", "library": lib, "member": member}
        return {"kind": "unknown-library-or-member"}
    member = name_only(value)
    if member.lower() in expected:
        return {"kind": "locked-adapter-object", "object": expected[member.lower()]}
    return {"kind": "unclassified-reference"}


def link_groups(text: str, expected: dict[str, str]) -> dict:
    lines = text.splitlines()
    groups = 0
    refs, loads = [], []
    for i, line in enumerate(lines):
        if not re.search(r"(?i)\bFound\s+(?:__imp_)?TerminateProcess\b", line):
            continue
        groups += 1
        if groups > MAX_RECORDS:
            continue
        for following in lines[i + 1:i + 17]:
            if re.search(r"(?i)\b(?:Found|Searching)\s+", following):
                break
            m = re.search(r"(?i)\b(Referenced in|Loaded)\s+(.+)$", following)
            if m:
                destination = refs if m.group(1).lower() == "referenced in" else loads
                if len(destination) < MAX_RECORDS:
                    destination.append(classify_member(m.group(2), expected))
    return {"foundGroups": min(groups, 1000000), "groupsTruncated": groups > MAX_RECORDS,
            "referents": refs, "loaded": loads}


def safe_file(path: Path, limit: int = CAP) -> Path:
    s = path.lstat()
    if (not stat.S_ISREG(s.st_mode) or path.is_symlink() or
            getattr(s, "st_file_attributes", 0) & 0x400 or s.st_size > limit):
        raise ValueError("unsafe-or-oversized-static-input")
    return path.resolve(strict=True)


def read_text(path: Path) -> str:
    return safe_file(path).read_bytes().decode("utf-8-sig", errors="replace")


def digest(path: Path) -> str:
    p = safe_file(path, 256 * 1024 * 1024)
    h = hashlib.sha256()
    with p.open("rb") as f:
        while data := f.read(1024 * 1024):
            h.update(data)
    return h.hexdigest()


class StaticTools:
    def __init__(self, work: Path, dumpbin: Path, lib: Path):
        self.work = work
        self.dumpbin = safe_file(dumpbin)
        self.lib = safe_file(lib)
        if self.dumpbin.name.lower() != "dumpbin.exe" or self.lib.name.lower() != "lib.exe" or self.dumpbin.parent != self.lib.parent:
            raise ValueError("unexpected-static-tool")
        self.end = time.monotonic() + DEADLINE_SECONDS
        self.number = 0

    def capture(self, tool: Path, args: list[str]) -> str | None:
        if tool not in (self.dumpbin, self.lib) or self.number >= 84:
            raise ValueError("static-tool-limit")
        time_left = self.end - time.monotonic()
        if time_left <= 0:
            return None
        self.number += 1
        out = self.work / f"static-{self.number:03}.txt"
        try:
            with out.open("xb") as f:
                r = subprocess.run([str(tool), *args], cwd=self.work, stdin=subprocess.DEVNULL,
                                   stdout=f, stderr=subprocess.STDOUT, timeout=min(25, time_left), check=False)
            if r.returncode != 0:
                return None
            return read_text(out)
        except (OSError, ValueError, subprocess.TimeoutExpired):
            return None
        finally:
            out.unlink(missing_ok=True)

    def object_receipt(self, obj: Path) -> dict:
        p = safe_file(obj)
        symbols = self.capture(self.dumpbin, ["/nologo", "/SYMBOLS", str(p)])
        reloc = self.capture(self.dumpbin, ["/nologo", "/RELOCATIONS", str(p)])
        if symbols is None or reloc is None:
            return {"status": "unresolved-static-object"}
        undef = sum(bool(TERM.search(line)) and bool(re.search(r"\bUNDEF\b", line)) for line in symbols.splitlines())
        term = sum(bool(TERM.search(line)) for line in reloc.splitlines())
        self_ref = sum(bool(SELF.search(line)) for line in reloc.splitlines())
        return {"status": "inspected", "undefinedTerminationSymbols": min(undef, 1000000),
                "terminationRelocationLines": min(term, 1000000), "currentProcessRelocationLines": min(self_ref, 1000000)}


def compiled_objects(build: Path, expected: dict[str, str], tools: StaticTools) -> dict:
    root = build / "adapter-obj"
    actual = {p.name.lower(): p for p in root.glob("*.obj")}
    if set(actual) != set(expected):
        return {"status": "unresolved-object-set", "expected": len(expected), "observed": len(actual)}
    hits = []
    inspected = 0
    unresolved = 0
    for key in sorted(expected):
        p = actual[key]
        try:
            r = tools.object_receipt(p)
        except (OSError, ValueError):
            r = {"status": "unresolved-static-object"}
        if r["status"] != "inspected":
            unresolved += 1
            continue
        inspected += 1
        if r["undefinedTerminationSymbols"] or r["terminationRelocationLines"]:
            if len(hits) < MAX_RECORDS:
                hits.append({"object": expected[key], "sha256": digest(p), **r})
    return {"status": "inspected" if unresolved == 0 else "incomplete", "expected": len(expected),
            "inspected": inspected, "unresolved": unresolved, "referents": hits}


def extract_report(referents: list[dict], tools: StaticTools, vc_lib: Path, sdk_ucrt: Path) -> list[dict]:
    reports = []
    seen = set()
    for ref in referents:
        if ref.get("kind") != "known-library-member" or ref["library"] not in CRT_LIBS:
            continue
        lib, member = ref["library"], ref["member"]
        key = (lib, member.lower())
        if key in seen or len(reports) >= 4:
            continue
        seen.add(key)
        item = {"library": lib, "member": member}
        reports.append(item)
        if member.lower() not in EXTRACT_NAMES:
            item["status"] = "member-not-in-fixed-extraction-set"
            continue
        try:
            archive = safe_file((sdk_ucrt if lib == "libucrt.lib" else vc_lib) / lib, 256 * 1024 * 1024)
            item["librarySha256"] = digest(archive)
            listed = tools.capture(tools.lib, ["/nologo", "/LIST", str(archive)])
            names = [] if listed is None else [x.strip() for x in listed.splitlines() if name_only(x).lower() == member.lower()]
            # The full case-sensitive member name comes only from the verified
            # installed library's listing. No arbitrary path to extract or output.
            if (len(names) != 1 or not re.fullmatch(r"[A-Za-z0-9_. :/\\-]{1,240}", names[0]) or
                    ".." in re.split(r"[/\\]", names[0])):
                item["status"] = "unresolved-member-list"
                continue
            out = tools.work / f"crt-member-{len(reports):02}.obj"
            if out.exists():
                item["status"] = "refused-existing-output"
                continue
            ran = tools.capture(tools.lib, ["/nologo", str(archive), f"/EXTRACT:{names[0]}", f"/OUT:{out}"])
            if ran is None or not out.is_file():
                item["status"] = "unresolved-member-extraction"
                continue
            item["memberSha256"] = digest(out)
            item.update(tools.object_receipt(out))
            out.unlink(missing_ok=True)
        except (ValueError, OSError):
            item["status"] = "unresolved-library-member"
    return reports


MAPLINE = re.compile(r"^\s*[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8,16}\s+(\S+)\s+([0-9A-Fa-f]{8,16})\s+(.+)$")


def map_owner(value: str, expected: dict[str, str]) -> dict:
    tail = value.split()[-1] if value.split() else ""
    m = re.fullmatch(r"(?i)([A-Za-z0-9_.-]+):([A-Za-z0-9_.-]+\.obj)", tail)
    if m:
        lib = m.group(1).lower()
        if not lib.endswith(".lib"):
            lib += ".lib"
        if lib in KNOWN_LIBS and MEMBER.fullmatch(m.group(2)):
            return {"kind": "known-library-member", "library": lib, "member": m.group(2)}
    return classify_member(tail, expected)


def iat_crossrefs(map_text: str, disasm: str | None, expected: dict[str, str]) -> dict:
    entries = []
    targets = set()
    target_labels = set()
    for line in map_text.splitlines():
        m = MAPLINE.match(line)
        if not m:
            continue
        symbol, hex_addr, owner = m.groups()
        addr = int(hex_addr, 16)
        if symbol.lower() in ("__imp_terminateprocess", "terminateprocess"):
            targets.add(addr)
            target_labels.add("iat" if symbol.lower().startswith("__imp_") else "thunk")
        if len(entries) < 500000:
            entries.append((addr, symbol, owner))
    entries.sort(key=lambda t: t[0])
    addresses = [t[0] for t in entries]
    result = {"mapTargetLabels": sorted(target_labels), "mapTargetCount": len(targets),
              "status": "unresolved-static-xrefs", "callOrJumpMatches": 0, "nearestPublicLabels": []}
    if disasm is None:
        return result
    hits = []
    count = 0
    for line in disasm.splitlines():
        m = re.match(r"(?i)^\s*([0-9A-F]{8,16}):\s*(call|jmp)\s+(.+)$", line)
        if not m:
            continue
        addr, opcode, operand = m.groups()
        op_addresses = {int(x, 16) for x in re.findall(r"(?i)(?<![A-Za-z0-9_])(?:0x)?([0-9A-F]{8,16})(?:h)?(?![A-Za-z0-9_])", operand)}
        if not TERM.search(operand) and not (targets & op_addresses):
            continue
        count += 1
        if len(hits) >= MAX_RECORDS:
            continue
        pos = bisect.bisect_right(addresses, int(addr, 16)) - 1
        if pos < 0:
            hits.append({"kind": "unclassified-nearest-label"})
            continue
        a, symbol, owner = entries[pos]
        ties = bisect.bisect_right(addresses, a) - bisect.bisect_left(addresses, a)
        hits.append({"kind": "nearest-public-label-not-reachability-proof", "label": symbol if symbol in PUBLIC_LABELS else "unclassified",
                     "sameAddressAmbiguous": ties != 1, "owner": map_owner(owner, expected)})
    result.update(callOrJumpMatches=min(count, 1000000), nearestPublicLabels=hits)
    if count > 0:
        result["status"] = "observed-static-call-or-jump-reference-only"
    return result


def main() -> None:
    parser = argparse.ArgumentParser()
    for x in ("work", "build", "dumpbin", "lib", "vc-lib", "sdk-ucrt", "verbose", "source-lock", "head"):
        parser.add_argument("--" + x, required=True)
    a = parser.parse_args()
    result = {"schema": "presentdata-link-provenance-v1", "head": a.head if re.fullmatch(r"[0-9a-f]{40}", a.head) else "invalid",
              "fixtureExecuted": False, "captureExecuted": False, "handleOriginProven": False, "status": "unresolved"}
    try:
        work = Path(a.work).resolve(strict=True)
        build = Path(a.build).resolve(strict=True)
        if build.parent != work or result["head"] == "invalid":
            raise ValueError("unexpected-work-scope")
        audit = work / "static-provenance"
        audit.mkdir(exist_ok=False)
        tools = StaticTools(audit, Path(a.dumpbin), Path(a.lib))
        lock = json.loads(read_text(Path(a.source_lock)))
        names = [PurePosixPath(f["path"]).stem + ".obj" for f in lock["files"] if f["role"] == "translation-unit"] + ["opti_pm_fixture.obj"]
        expected = {x.lower(): x for x in names if MEMBER.fullmatch(x)}
        if len(names) != 33 or len(expected) != 33:
            raise ValueError("unexpected-locked-objects")
        adapter = build / "fixture" / "PrivatePresentDataAdapter.dll"
        map_path = build / "fixture" / "PrivatePresentDataAdapter.map"
        verbose = link_groups(read_text(Path(a.verbose)), expected)
        result["adapterSha256"] = digest(adapter)
        result["linkTrace"] = verbose
        result["crtMembers"] = extract_report(verbose["referents"], tools, Path(a.vc_lib), Path(a.sdk_ucrt))
        disasm = tools.capture(tools.dumpbin, ["/nologo", "/DISASM:NOBYTES", str(safe_file(adapter))])
        result["iatCrossrefs"] = iat_crossrefs(read_text(map_path), disasm, expected)
        result["adapterObjects"] = compiled_objects(build, expected, tools)
        result["status"] = "static-receipt-only-no-admission"
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
        result["status"] = "unresolved-static-provenance"
    print("PRESENTDATA_LINK_PROVENANCE_RECEIPT " + json.dumps(result, separators=(",", ":"), ensure_ascii=True))


if __name__ == "__main__":
    main()
