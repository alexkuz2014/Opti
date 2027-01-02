#!/usr/bin/env python3
"""Private static staging of complete .NET 10 win-x64 SCD folder candidates.

Does not publish, build, download, install, execute or attest host/ACL/trust.
Requires caller-owned, quiescent fresh publish outputs and a new stage directory.
Never flatten native/managed dependencies. No release approval produced.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import struct
import sys

TARGET = ".NETCoreApp,Version=v10.0/win-x64"
SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
VARIANTS = {"ordinary": "Opti", "dev": "Opti", "cli": "opti-cli"}
MAX_JSON = 4 * 1024**2
MAX_FILE = 256 * 1024**2
MAX_TOTAL = 512 * 1024**2
MAX_FILES = 4096
MAX_HOST = 4 * 1024**2
CORE = {"coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll"}
DESKTOP = {"PresentationFramework.dll", "PresentationCore.dll", "WindowsBase.dll", "wpfgfx_cor3.dll"}
NATIVE_X64 = {"coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "wpfgfx_cor3.dll"}
FORBIDDEN = {"Opti.AntiStutterCapture.Experimental.dll", "Microsoft.Diagnostics.Tracing.TraceEvent.dll"}
PATH_COMPONENT = re.compile(r"[A-Za-z0-9._+() -]{1,160}\Z")
PACKAGE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,119}/[A-Za-z0-9][A-Za-z0-9._+-]{0,99}\Z")
VERSION = re.compile(r"10\.0\.(?:0|[1-9][0-9]{0,4})\Z")


def need(ok, message):
    if not ok:
        raise ValueError(message)


def safe_relative(value):
    need(type(value) is str and 0 < len(value) <= 240, "unsafe member name")
    parts = value.split("/")
    need(all(PATH_COMPONENT.fullmatch(p) and p not in {".", ".."} and p[-1] not in " ."
             and not re.fullmatch(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])", p.split(".")[0], re.I)
             for p in parts), "unsafe Windows member name")
    return value


def ordinary(path, directory=False):
    info = path.lstat()
    need(not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
         and (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode))
         and (directory or info.st_nlink == 1), "linked, reparse, or non-ordinary path")
    return info


def directory(path):
    # Path.absolute does not canonicalize a symlink away. Refuse all ancestor reparse points.
    path = path.absolute()
    need(".." not in path.parts, "noncanonical directory")
    for ancestor in reversed([path, *path.parents]):
        ordinary(ancestor, directory=True)
    return path


def strict_json(raw):
    def pairs(items):
        out = {}
        for k, v in items:
            need(k not in out, "duplicate JSON key")
            out[k] = v
        return out
    need(0 < len(raw) <= MAX_JSON, "bounded metadata")
    return json.loads(raw.decode("utf-8-sig"), object_pairs_hook=pairs,
                      parse_constant=lambda _: need(False, "nonfinite JSON"))


def read_bounded(path, limit):
    need(0 < ordinary(path).st_size <= limit, "bounded input")
    with path.open("rb") as handle:
        raw = handle.read(limit + 1)
    need(0 < len(raw) <= limit, "bounded input")
    return raw


def pe_x64(raw):
    need(len(raw) >= 0x5a and raw[:2] == b"MZ", "native x64 PE required")
    offset = struct.unpack_from("<I", raw, 0x3c)[0]
    need(0x40 <= offset <= len(raw) - 26 and raw[offset:offset+6] == b"PE\0\0\x64\x86"
         and raw[offset+24:offset+26] == b"\x0b\x02", "native x64 PE+ required")


def apphost(path):
    raw = read_bounded(path, MAX_HOST)
    pe_x64(raw)
    marker = raw.find(SIGNATURE)
    need(marker >= 8 and raw.find(SIGNATURE, marker + 1) == -1 and
         struct.unpack_from("<Q", raw, marker - 8)[0] == 0, "non-bundled apphost marker required")


def scan(root):
    files, seen = {}, set()
    stack = [(root, "")]
    total = 0
    entries = 0
    while stack:
        folder, prefix = stack.pop()
        for child in folder.iterdir():
            entries += 1
            need(entries <= MAX_FILES, "too many staging members")
            name = safe_relative(prefix + child.name)
            key = name.casefold()
            need(key not in seen, "case-insensitive path collision")
            seen.add(key)
            info = child.lstat()
            if stat.S_ISDIR(info.st_mode):
                ordinary(child, directory=True)
                stack.append((child, name + "/"))
            else:
                info = ordinary(child)
                need(0 < info.st_size <= MAX_FILE, "bounded regular member required")
                total += info.st_size
                need(total <= MAX_TOTAL, "candidate too large")
                files[name] = child
    return files


def file_record(path, destination=None):
    # Stable held-file snapshot during copy/check; this is not Windows launch custody.
    before = ordinary(path)
    need(0 < before.st_size <= MAX_FILE, "bounded input")
    digest = hashlib.sha256()
    count = 0
    with path.open("rb") as source:
        # fstat used without path reacquisition for the opened file identity.
        opened = os.fstat(source.fileno())
        need((opened.st_dev, opened.st_ino, opened.st_size, opened.st_mtime_ns) ==
             (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns), "member changed before read")
        output = destination.open("xb") if destination else None
        try:
            while chunk := source.read(1024 * 1024):
                count += len(chunk)
                need(count <= before.st_size, "member grew while reading")
                digest.update(chunk)
                if output:
                    output.write(chunk)
        finally:
            if output:
                output.close()
        after = os.fstat(source.fileno())
    final = ordinary(path)
    key = lambda s: (s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns, s.st_ctime_ns)
    need(count == before.st_size and key(before) == key(after) == key(final), "member changed while reading")
    return {"bytes": count, "sha256": digest.hexdigest()}


def asset_names(target):
    for group in ("runtime", "native", "resources", "runtimeTargets"):
        rows = target.get(group, {})
        need(type(rows) is dict, "invalid dependency asset map")
        for path, meta in rows.items():
            safe_relative(path)
            need(type(meta) is dict, "invalid asset description")
            if group == "runtimeTargets" and meta.get("rid") not in {"win-x64", "win"}:
                continue
            leaf = path.rsplit("/", 1)[-1]
            if leaf == "_._":
                continue
            locale = meta.get("locale")
            if locale:
                need(type(locale) is str and re.fullmatch(r"[A-Za-z0-9-]{1,32}", locale), "invalid satellite locale")
                if locale.lower() not in {"ru", "en"}:
                    # Product's SatelliteResourceLanguages is ru;en. A declared but filtered
                    # satellite is not required in the output, nor is it silently copied.
                    continue
                leaf = locale + "/" + leaf
            need(leaf.casefold().endswith((".dll", ".exe")), "unexpected non-binary dependency asset")
            yield safe_relative(leaf)


def inspect(root, variant):
    stem = VARIANTS[variant]
    files = scan(root)
    required = {stem + s for s in (".exe", ".dll", ".deps.json", ".runtimeconfig.json")} | CORE
    expected_frameworks = {"Microsoft.NETCore.App"}
    if variant != "cli":
        required |= DESKTOP
        expected_frameworks.add("Microsoft.WindowsDesktop.App")
    need(required <= files.keys(), "missing required folder dependencies")
    apphost(files[stem + ".exe"])
    for name in NATIVE_X64 & required:
        # Native runtime libraries can be larger than apphosts; only inspect header bytes.
        with files[name].open("rb") as handle:
            pe_x64(handle.read(65536))
    config = strict_json(read_bounded(files[stem + ".runtimeconfig.json"], MAX_JSON))["runtimeOptions"]
    need(type(config) is dict and config.get("tfm") == "net10.0" and
         not ({"framework", "frameworks", "additionalProbingPaths"} & config.keys()), "not an isolated SCD config")
    framework_rows = config["includedFrameworks"]
    need(type(framework_rows) is list and len(framework_rows) == len(expected_frameworks), "wrong included framework count")
    framework = {}
    for row in framework_rows:
        need(type(row) is dict and set(row) == {"name", "version"} and row["name"] in expected_frameworks
             and row["name"] not in framework and type(row["version"]) is str and VERSION.fullmatch(row["version"]), "wrong included framework")
        framework[row["name"]] = row["version"]
    need(framework.keys() == expected_frameworks and len(set(framework.values())) == 1, "inconsistent runtime patch")
    deps = strict_json(read_bounded(files[stem + ".deps.json"], MAX_JSON))
    need(deps["runtimeTarget"]["name"] == TARGET, "wrong runtime target")
    libraries, targets = deps["libraries"], deps["targets"][TARGET]
    need(type(libraries) is dict and type(targets) is dict and set(libraries) == set(targets), "inconsistent dependency graph")
    runtimepacks = set()
    owners = {}
    entry_versions = []
    for package, target in targets.items():
        need(type(package) is str and PACKAGE.fullmatch(package) and type(target) is dict, "invalid dependency identity")
        kind = libraries[package]["type"]
        need(kind in {"project", "package", "runtimepack"}, "unsupported dependency kind")
        if kind == "runtimepack":
            runtimepacks.add(package)
        if kind == "project" and package.split("/")[0] == stem:
            entry_versions.append(package.split("/")[1])
        for asset in asset_names(target):
            owners.setdefault(asset.casefold(), set()).add(package)
    expected_packs = {f"runtimepack.{name}.Runtime.win-x64/{version}" for name, version in framework.items()}
    need(runtimepacks == expected_packs and len(entry_versions) == 1, "runtime pack/entry mismatch")
    need(owners.get((stem + ".dll").casefold()) == {stem + "/" + entry_versions[0]}, "entry assembly ownership mismatch")
    core_pack = f"runtimepack.Microsoft.NETCore.App.Runtime.win-x64/{framework['Microsoft.NETCore.App']}"
    need(all(owners.get(name.casefold()) == {core_pack} for name in ("coreclr.dll", "System.Private.CoreLib.dll")),
         "core runtime dependency ownership mismatch")
    if variant != "cli":
        desktop_pack = f"runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/{framework['Microsoft.WindowsDesktop.App']}"
        need(all(owners.get(name.casefold()) == {desktop_pack} for name in DESKTOP),
             "desktop runtime dependency ownership mismatch")
    lower_files = {name.casefold(): name for name in files}
    need(owners.keys() <= lower_files.keys(), "dependency assets missing from publish folder")
    forbidden = {x.casefold() for x in FORBIDDEN}
    need(not any(name.rsplit("/", 1)[-1].casefold() in forbidden for name in files), "disabled experimental asset present")
    # Unknown files are not silently distributed. Root host/config and known runtime
    # license text have distinct legal-review identities; never infer rights here.
    explicit = {x.casefold() for x in required} | {"license.txt", "thirdpartynotices.txt"}
    need(set(lower_files) <= owners.keys() | explicit, "unexpected unowned publish member")
    records = {name: dict(file_record(path), metadataOwners=sorted(owners.get(name.casefold(), set()))) for name, path in sorted(files.items())}
    return {"entryVersion": entry_versions[0], "includedFrameworks": framework,
            "files": records, "runtimePackIds": sorted(runtimepacks)}, files


def stage(ordinary_root, dev_root, cli_root, destination, source_claim):
    need(type(source_claim) is dict and source_claim.keys() == {"commit", "tree", "version", "sdk", "rid"}
         and all(type(source_claim[k]) is str and re.fullmatch(r"[0-9a-f]{40}", source_claim[k])
                 and source_claim[k] != "0" * 40 for k in ("commit", "tree"))
         and type(source_claim["version"]) is str and re.fullmatch(r"2\.4\.\d+(?:-preview\.\d+)?", source_claim["version"])
         and type(source_claim["sdk"]) is str and VERSION.fullmatch(source_claim["sdk"])
         and source_claim["rid"] == "win-x64", "invalid static source claim")
    roots = {v: directory(p) for v, p in zip(VARIANTS, (ordinary_root, dev_root, cli_root))}
    dest = destination.absolute()
    directory(dest.parent)
    need(".." not in dest.parts and not dest.exists() and not dest.is_symlink(), "stage directory already exists")
    all_roots = [*roots.values(), dest]
    for index, a in enumerate(all_roots):
        for b in all_roots[index+1:]:
            need(a != b and a not in b.parents and b not in a.parents, "overlapping roots")
    variants, inputs = {}, {}
    for variant, root in roots.items():
        variants[variant], inputs[variant] = inspect(root, variant)
    need({v["entryVersion"] for v in variants.values()} == {source_claim["version"]}, "entry version mismatch")
    need(variants["ordinary"]["includedFrameworks"] == variants["dev"]["includedFrameworks"] and
         variants["cli"]["includedFrameworks"]["Microsoft.NETCore.App"] ==
         variants["ordinary"]["includedFrameworks"]["Microsoft.NETCore.App"], "variant runtime mismatch")
    need(variants["ordinary"]["files"]["Opti.dll"]["sha256"] != variants["dev"]["files"]["Opti.dll"]["sha256"],
         "ordinary and DEV managed entry bytes identical")
    # Only create a new destination. A failed stage remains explicitly incomplete;
    # no generic recursive cleanup or overwrite of caller paths occurs.
    dest.mkdir(mode=0o700)
    for variant, files in inputs.items():
        target = dest / variant
        target.mkdir()
        records = variants[variant]["files"]
        staged_records = {}
        for name, path in files.items():
            output_name = "Opti.Dev.exe" if variant == "dev" and name == "Opti.exe" else name
            output = target / output_name
            output.parent.mkdir(parents=True, exist_ok=True)
            result = file_record(path, output)
            expected = records[name]
            need(result == {k: expected[k] for k in ("bytes", "sha256")} and file_record(output) == result,
                 "copied bytes do not match inspected input")
            staged_records[output_name] = expected
        need(set(scan(target)) == set(staged_records), "staged member set changed")
        variants[variant]["files"] = staged_records
    receipt = {"schema": "opti.scd.folder-static-candidate.v1",
               "status": "STATIC_FOLDER_CANDIDATE_ONLY_NATIVE_AND_RIGHTS_REVIEW_REQUIRED",
               "nativeProofAuthenticated": False, "retentionAllowed": False, "releaseApproved": False,
               "sourceIdentityAuthenticated": False, "sourceClaim": source_claim, "publisherTrustAuthenticated": False,
               "variants": variants}
    # Receipt exists only after all copies/rehashes pass; consumers must not treat a
    # partial directory without it as a candidate. No paths outside staged relative names.
    pending = dest / "STATIC-REVIEW.pending"
    final = dest / "STATIC-REVIEW.json"
    with pending.open("x", encoding="utf-8", newline="\n") as handle:
        json.dump(receipt, handle, sort_keys=True, indent=2)
        handle.write("\n")
        handle.flush()
        os.fsync(handle.fileno())
    need(not final.exists() and not final.is_symlink(), "receipt path unexpectedly present")
    pending.rename(final)  # same owned folder, not a durable power-loss proof
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for v in VARIANTS:
        parser.add_argument("--" + v, required=True, type=Path)
    parser.add_argument("--stage", required=True, type=Path)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--source-tree", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--sdk", required=True)
    args = parser.parse_args()
    claim = {"commit": args.source_commit, "tree": args.source_tree,
             "version": args.version, "sdk": args.sdk, "rid": "win-x64"}
    try:
        receipt = stage(args.ordinary, args.dev, args.cli, args.stage, claim)
    except (ValueError, KeyError, TypeError, AttributeError, OSError, UnicodeError, struct.error, RecursionError):
        print("SCD folder candidate refused; check static inputs and discard any incomplete owned stage.", file=sys.stderr)
        return 1
    print(receipt["status"])
    return 0


if __name__ == "__main__":
    sys.exit(main())
