"""Review the two independently built .NET dependency graphs before native acceptance.

Read generated manifests only. This does not inspect a Windows executable, run a
provider, prove licensing, or validate a native capture. The default artifact
must omit the experimental controller, while the engineering artifact adds
exactly that own project and no third-party dependency.
"""

import argparse
import copy
import json
from pathlib import Path
import sys

ENGINE = "Opti.AntiStutterCapture.Experimental"
WORKFLOW = "Opti.Workflow"


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def load_manifest(path):
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 4 * 1024**2,
            "Missing or unsupported deps manifest")

    def unique_pairs(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate dependency metadata key")
            result[key] = value
        return result

    data = json.loads(path.read_bytes(), object_pairs_hook=unique_pairs)
    runtime = data["runtimeTarget"]["name"]
    return runtime, data["targets"][runtime], data["libraries"]


def project_key(libraries, name):
    matches = [key for key, value in libraries.items()
               if key.partition("/")[0].casefold() == name.casefold()]
    require(len(matches) == 1 and libraries[matches[0]]["type"] == "project",
            "Expected exactly one identified project")
    return matches[0]


def validate_pair(normal, engineering, root):
    rt, entries, libraries = load_manifest(normal)
    alt_rt, alt_entries, alt_libraries = load_manifest(engineering)
    require(rt == alt_rt, "Cannot compare different runtime targets")
    require(root in {"Opti", "opti-cli"}, "Unrecognized application")
    require(project_key(libraries, root) == project_key(alt_libraries, root),
            "Application versions differ")
    workflow = project_key(libraries, WORKFLOW)
    require(workflow == project_key(alt_libraries, WORKFLOW), "Workflow versions differ")
    require(set(entries) <= set(libraries) and set(alt_entries) <= set(alt_libraries),
            "Runtime entries not represented in libraries")
    engine = project_key(alt_libraries, ENGINE)
    require(not any(k.partition("/")[0].casefold() == ENGINE.casefold() for k in libraries),
            "Ordinary graph includes the experimental controller")
    require(not any("stuttometer" in k.casefold() for k in (*libraries, *alt_libraries)),
            "Graph includes externally named Stuttometer component")
    require(set(alt_libraries) - set(libraries) == {engine}
            and set(alt_entries) - set(entries) == {engine},
            "Unexpected engineering dependencies")
    normalized_libraries = dict(alt_libraries)
    del normalized_libraries[engine]
    require(normalized_libraries == libraries, "Ordinary dependency inventory changed")
    engine_entry = alt_entries[engine]
    require(not engine_entry.get("dependencies")
            and set(engine_entry.get("runtime", {})) == {ENGINE + ".dll"}
            and not any(engine_entry.get(k) for k in ("native", "runtimeTargets", "resources")),
            "Experimental project includes unexpected dependency or payload")
    normalized = copy.deepcopy(alt_entries)
    del normalized[engine]
    edge = normalized[workflow]["dependencies"].pop(ENGINE, None)
    require(edge == engine.partition("/")[2], "Missing or incorrect Workflow reference")
    require(normalized == entries, "Difference outside the expected project and edge")
    return engine


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("normal-app", "engineering-app", "normal-cli", "engineering-cli"):
        parser.add_argument("--" + key, required=True, type=Path)
    args = parser.parse_args()
    try:
        app = validate_pair(args.normal_app, args.engineering_app, "Opti")
        cli = validate_pair(args.normal_cli, args.engineering_cli, "opti-cli")
        require(app == cli, "App and CLI include different experimental project versions")
    except (OSError, KeyError, TypeError, ValueError, UnicodeError) as error:
        # Fixed category instead of echoing arbitrary manifest values.
        if isinstance(error, ValueError) and not isinstance(error, (json.JSONDecodeError, UnicodeError)):
            print("Anti-Stutter build graph check failed: " + str(error), file=sys.stderr)
        else:
            print("Anti-Stutter build graph check failed: invalid manifest", file=sys.stderr)
        return 2
    print("Both dependency graphs differ only by the intended Opti experimental project and Workflow reference.")
    print("Native activation, actual single-file packaging and distribution remain unverified.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
