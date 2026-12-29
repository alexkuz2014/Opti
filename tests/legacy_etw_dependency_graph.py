"""Offline check of the guarded legacy ETW exclusion in generated .NET manifests/output.

No capture is started and no assembly is loaded. Supply fresh, exact builds, not a
stale bin directory. The actual published Windows bundle and redistribution rights
require separate artifact/compliance checks.
"""
import argparse
import json
from pathlib import Path
import sys

# Exact package and payload names from the pinned TraceEvent 3.1.16 package.
PACKAGES = {"microsoft.diagnostics.tracing.traceevent", "microsoft.diagnostics.netcore.client"}
MANAGED = {"dia2lib.dll", "tracereloggerlib.dll", "microsoft.diagnostics.tracing.traceevent.dll",
           "microsoft.diagnostics.fastserialization.dll"}
NATIVE = {"kerneltracecontrol.dll", "kerneltracecontrol.win61.dll", "msdia140.dll"}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def load_manifest(path, root):
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 4 * 1024**2,
            "Missing or unsupported deps manifest")

    def unique_pairs(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate manifest key")
            result[key] = value
        return result

    data = json.loads(path.read_bytes(), object_pairs_hook=unique_pairs)
    target = data["targets"][data["runtimeTarget"]["name"]]
    libraries = data["libraries"]
    require(len([key for key, value in libraries.items() if key.partition("/")[0].casefold() == root.casefold()
                 and value["type"] == "project"]) == 1, "Expected application project in manifest")
    require(set(target) <= set(libraries), "Runtime entries missing from libraries")
    packages = {key.partition("/")[0].casefold() for key in libraries}
    for value in target.values():
        packages.update(key.casefold() for key in value.get("dependencies", {}))
    assets = {Path(key.replace("\\", "/")).name.casefold()
              for value in target.values() for group in ("runtime", "native", "runtimeTargets", "resources")
              for key in value.get(group, {})}
    return packages, assets


def check_guarded(path, root, output):
    packages, assets = load_manifest(path, root)
    require(not (packages & PACKAGES), "Guarded manifest still includes legacy TraceEvent package edge")
    require(not (assets & (MANAGED | NATIVE)), "Guarded manifest includes legacy TraceEvent payload")
    require(output.is_dir() and not output.is_symlink(), "Expected independently built output directory")
    names = {path.name.casefold() for path in output.rglob("*") if path.is_file() or path.is_symlink()}
    require(not (names & (MANAGED | NATIVE)), "Guarded output contains legacy TraceEvent payload, perhaps stale output")


def check_stable(path, root):
    packages, assets = load_manifest(path, root)
    require(not (packages & PACKAGES), "Stable manifest still includes legacy TraceEvent package edge")
    require(not (assets & (MANAGED | NATIVE)), "Stable manifest includes legacy TraceEvent payload")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for root in ("app", "cli"):
        parser.add_argument("--guarded-" + root, required=True, type=Path)
        parser.add_argument("--guarded-" + root + "-output", required=True, type=Path)
        parser.add_argument("--stable-" + root, type=Path)
    args = parser.parse_args()
    try:
        check_guarded(args.guarded_app, "Opti", args.guarded_app_output)
        check_guarded(args.guarded_cli, "opti-cli", args.guarded_cli_output)
        require(bool(args.stable_app) == bool(args.stable_cli), "Supply both stable manifests or neither")
        if args.stable_app:
            check_stable(args.stable_app, "Opti")
            check_stable(args.stable_cli, "opti-cli")
        print("Guarded App/CLI legacy TraceEvent dependency/payload absence PASS" +
              ("; stable graph also permanently blocked PASS" if args.stable_app else ""))
        return 0
    except (ValueError, KeyError, TypeError, OSError) as exc:
        print("Legacy ETW graph check failed: " + str(exc), file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
