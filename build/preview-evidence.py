#!/usr/bin/env python3
"""Static, preview-only build input/member evidence. Never publish or execute product bytes."""
import argparse
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys

VERSION = "2.2.0-preview"
SDK = "10.0.405"
VARIANTS = {"ordinary": "Opti.exe", "dev": "Opti.Dev.exe", "cli": "opti-cli.exe"}
SHA = re.compile(r"[0-9a-f]{64}\Z")
COMMIT = re.compile(r"[0-9a-f]{40}\Z")
SPEC = importlib.util.spec_from_file_location("composition", Path(__file__).with_name("release-composition.py"))
C = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(C)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(path):
    require(path.is_file() and not path.is_symlink(), "Missing/linked file")
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write(path, obj):
    require(not path.exists(), "Evidence path already exists")
    path.write_text(json.dumps(obj, indent=2, ensure_ascii=False, sort_keys=True) + "\n", encoding="utf-8")


def safe_source(path, roots):
    p = Path(path).resolve(strict=True)
    for key, root in roots.items():
        if p.is_relative_to(root):
            return p, {"root": key, "relativePath": p.relative_to(root).as_posix()}
    # Never carry a raw machine-local absolute path into the evidence artifact.
    raise ValueError("An input lies outside the isolated source/package/SDK roots")


def host_pack(path):
    parts = path.parts
    hits = [i for i, part in enumerate(parts[:-1]) if part.casefold() == "microsoft.netcore.app.host.win-x64"]
    require(len(hits) == 1, "Host pack identity missing/ambiguous")
    at = hits[0]
    version = parts[at + 1]
    require(C.ID.fullmatch(version) and path.name.casefold() == "singlefilehost.exe", "Unexpected selected host input")
    return ("Microsoft.NETCore.App.Host.win-x64", version)


def parse_records(path, roots):
    host = None
    inputs = {}
    for row in path.read_text(encoding="utf-8-sig").splitlines():
        if not row:
            continue
        columns = row.split("|")
        if len(columns) == 3 and columns[0] == "host":
            require(host is None, "Duplicate host input")
            src, origin = safe_source(columns[1], roots)
            digest = columns[2].lower()
            require(SHA.fullmatch(digest) and sha(src) == digest, "Selected host bytes changed")
            pack, version = host_pack(src)
            host = {"packName": pack, "packVersion": version, "sha256": digest, "source": origin}
        elif len(columns) == 4 and columns[0] == "member":
            member = columns[1].replace("\\", "/")
            C.safe_path(member)
            src, origin = safe_source(columns[2], roots)
            digest = columns[3].lower()
            require(member.casefold() not in inputs and SHA.fullmatch(digest) and sha(src) == digest,
                    "Duplicate or changed bundle input")
            inputs[member.casefold()] = {"path": member, "sha256": digest, "source": origin}
        else:
            raise ValueError("Unexpected input-record shape")
    require(host is not None and inputs, "No single-file build input evidence")
    return host, inputs


def require_guarded_dependencies(review):
    # Exact package/runtime names from the retired legacy TraceEvent 3.1.16 graph.
    # The dormant Opti experiment is independent and must not reintroduce these binaries.
    excluded_packages = {"microsoft.diagnostics.tracing.traceevent", "microsoft.diagnostics.netcore.client"}
    excluded_members = {"dia2lib.dll", "tracereloggerlib.dll", "microsoft.diagnostics.tracing.traceevent.dll",
                        "microsoft.diagnostics.fastserialization.dll", "kerneltracecontrol.dll",
                        "kerneltracecontrol.win61.dll", "msdia140.dll"}
    require(not any(item["name"].casefold() in excluded_packages for item in review["packages"]),
            "Guarded preview retains an excluded legacy ETW package")
    require(not any(member["path"].replace("\\", "/").split("/")[-1].casefold() in excluded_members
                    for art in review["artifacts"] for member in art["bundleFiles"]),
            "Guarded preview retains an excluded legacy ETW member")


def prepare(root, cache, sdk_root, commit, tree):
    require(COMMIT.fullmatch(commit) and COMMIT.fullmatch(tree), "Invalid source identity")
    evidence = root / "evidence"
    evidence.mkdir()
    inspect = root / "inspect"
    inspect.mkdir()
    names = {"ordinary": "Opti", "dev": "Opti", "cli": "opti-cli"}
    extracts, variants, extra = {}, {}, set()
    for variant, name in VARIANTS.items():
        folder = inspect / variant
        folder.mkdir()
        extracts[name] = {assembly + ".dll": folder / (assembly + ".dll")
                          for assembly in (names[variant], "Opti.Workflow", "Opti.Measure", "Opti.AntiStutterCapture.Experimental")}
        roots = {"source": (root / "sources" / variant).resolve(), "nuget": cache.resolve(), "sdk": sdk_root.resolve()}
        host, inputs = parse_records(root / "input-records" / (variant + ".txt"), roots)
        variants[variant] = {"host": host, "inputs": inputs}
        extra.add((host["packName"], host["packVersion"]))
    C.compose(root / "binaries" / VARIANTS["ordinary"], root / "binaries" / VARIANTS["cli"], cache,
              evidence / "composition", root / "binaries" / VARIANTS["dev"], extra, extracts)
    review = C.json_read((evidence / "composition" / "review.json").read_bytes())
    require_guarded_dependencies(review)
    report = {}
    for art in review["artifacts"]:
        variant = next(key for key, value in VARIANTS.items() if value == art["name"])
        require(art["version"] == VERSION, "Wrong artifact version")
        host = variants[variant]["host"]
        inputs = variants[variant]["inputs"]
        rows = []
        for member in art["bundleFiles"]:
            source = inputs.pop(member["path"].casefold(), None)
            rows.append({"path": member["path"], "bundleSha256": member["sha256"], "input": source,
                         "identicalToInput": source is not None and source["sha256"] == member["sha256"]})
        # The SDK may also include the modified intermediate PE host in FilesToBundle; it is not an embedded member.
        report[variant] = {"artifact": art["name"], "sha256": art["sha256"], "selectedSingleFileHost": host,
                           "members": rows, "otherPublishInputs": sorted(inputs.values(), key=lambda x: x["path"]),
                           "allMembersMatched": all(row["identicalToInput"] for row in rows),
                           "ownershipReview": "required"}
    write(evidence / "bundle-inputs.json", report)
    write(evidence / "source.json", {"commit": commit, "tree": tree, "version": VERSION, "sdk": SDK,
          "flags": {"OptiBlockUnsafeLegacyEtw": True, "OptiIncludeExperimentalCapture": True,
                    "OptiPublicUpdateChannel": False, "OptiNativeCaptureAvailable": False}})


def finalize(root):
    evidence = root / "evidence"
    source = C.json_read((evidence / "source.json").read_bytes())
    artifacts = {}
    for variant, name in VARIANTS.items():
        record = C.json_read((evidence / ("metadata-" + variant + ".json")).read_bytes())
        require(record["variant"] == variant and record["version"] == VERSION and record["sourceRevisionId"] == source["commit"], "Metadata provenance mismatch")
        artifacts[name] = sha(root / "binaries" / name)
    smoke = C.json_read((evidence / "smoke.json").read_bytes())
    require(smoke["ordinarySha256"] == artifacts["Opti.exe"] and smoke["devSha256"] == artifacts["Opti.Dev.exe"],
            "Smoke candidate bytes differ")
    require(all(smoke[key] is True for key in ("ordinaryHiddenUiPassed", "devHiddenUiPassed", "devSyntheticReportPassed", "ordinaryDevReportRefused",
            "productTestsPassed", "experimentTestsPassed", "staticTestsPassed")) and smoke["nativeCaptureRan"] is False, "Missing preview smoke evidence")
    review = C.json_read((evidence / "composition" / "review.json").read_bytes())
    require_guarded_dependencies(review)
    require({x["name"]: x["sha256"] for x in review["artifacts"]} == artifacts, "Inventory artifact bytes differ")
    (evidence / "SHA256SUMS.txt").write_text("".join(f"{h}  {n}\n" for n, h in sorted(artifacts.items())), encoding="utf-8")
    files = {path.relative_to(evidence).as_posix(): sha(path) for path in evidence.rglob("*") if path.is_file()}
    write(evidence / "candidate.json", {"status": "BLOCKED_PENDING_RIGHTS_REVIEW", "source": source,
          "artifacts": artifacts, "evidenceFiles": files, "signature": "unsigned", "nativeAcceptance": "not-executed"})


def verify_dev_report(path, expected_commit):
    require(COMMIT.fullmatch(expected_commit), "Invalid source identity")
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 64 * 1024, "Missing or oversized synthetic report")
    value = C.json_read(path.read_bytes())
    absent = {"hardware", "collectorStatus", "diagnostics", "measurements", "actions", "syntheticDemo", "systemObservation", "analysisCollectedAtUtc"}
    require(set(value) == absent | {"schema", "createdAtUtc", "stage", "build", "includedSections"}
            and all(value[key] is None for key in absent) and value["schema"] == "opti.dev.share.v1"
            and value["stage"] == "startup" and value["includedSections"] == "all", "Startup report not strictly bounded synthetic shape")
    created = datetime.fromisoformat(value["createdAtUtc"].replace("Z", "+00:00"))
    require(created.utcoffset() == timezone.utc.utcoffset(created), "Report UTC timestamp required")
    require(value["build"] == {"appVersion": VERSION, "sourceRevisionId": expected_commit, "devBuild": True,
            "legacyDevRawExportEnabled": False, "legacyEtwBlocked": True, "experimentalNativeControlCompiledIn": True,
            "includeExperimentalCapture": True, "nativeCaptureAvailable": False, "publicUpdateChannel": False}, "DEV report metadata mismatch")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    sub = p.add_subparsers(dest="command", required=True)
    prep = sub.add_parser("prepare")
    for n in ("root", "nuget-cache", "sdk-root"):
        prep.add_argument("--" + n, type=Path, required=True)
    prep.add_argument("--commit", required=True)
    prep.add_argument("--tree", required=True)
    fin = sub.add_parser("finalize")
    fin.add_argument("--root", type=Path, required=True)
    smoke = sub.add_parser("verify-dev-report")
    smoke.add_argument("--report", type=Path, required=True)
    smoke.add_argument("--commit", required=True)
    a = p.parse_args()
    try:
        if a.command == "prepare": prepare(a.root, a.nuget_cache, a.sdk_root, a.commit, a.tree)
        elif a.command == "finalize": finalize(a.root)
        else: verify_dev_report(a.report, a.commit)
        return 0
    except (OSError, ValueError, KeyError, TypeError, IndexError, C.ET.ParseError, C.struct.error, C.zlib.error, C.zipfile.BadZipFile) as exc:
        print(f"Preview evidence failed ({type(exc).__name__}); no release is authorized.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
