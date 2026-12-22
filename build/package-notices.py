"""Collect shipped dependency notices from a resolved NuGet asset graph (no network)."""
import argparse
import json
from pathlib import Path
import re
import shutil


COMPONENT = re.compile(r"[A-Za-z0-9._+-]+")
NOTICE = re.compile(r"(license|notice|third[-_ ]?party[-_ ]?notices?)(?:\.(?:txt|md|html))?", re.IGNORECASE)


def key_parts(key):
    package, slash, version = key.partition("/")
    if not slash or not all(COMPONENT.fullmatch(part) and part not in {".", ".."} for part in (package, version)):
        raise ValueError(f"Unexpected package identity: {key!r}")
    return package.lower(), version.lower()


def collect(assets, destination):
    graph = json.loads(assets.read_text(encoding="utf-8-sig"))
    resolved = set()
    for target, libraries in graph["targets"].items():
        if target.endswith("/win-x64"):
            resolved.update(key for key, details in libraries.items() if details.get("type") == "package")
    if not resolved:
        raise ValueError("The assets graph contains no resolved Windows x64 packages.")
    for framework in graph.get("project", {}).get("frameworks", {}).values():
        for package in framework.get("downloadDependencies", []):
            pkg, version = package["name"], package["version"]
            if pkg.endswith(".win-x64"):
                # NuGet may serialize an exact version as [x] or [x, x].
                literal = version.strip()
                if literal.startswith("[") and literal.endswith("]"):
                    ends = [part.strip() for part in literal[1:-1].split(",")]
                    if len(ends) not in (1, 2) or ends[0] != ends[-1]:
                        continue
                    literal = ends[0]
                if COMPONENT.fullmatch(literal):
                    resolved.add(f"{pkg}/{literal}")
    roots = [Path(path).resolve() for path in graph["packageFolders"]]
    destination.mkdir(parents=True, exist_ok=True)
    records = []
    supplied = 0
    for key in sorted(resolved, key=str.casefold):
        package, version = key_parts(key)
        paths = [(root / package / version).resolve() for root in roots]
        directory = next((path for root, path in zip(roots, paths) if path.is_relative_to(root) and path.is_dir()), None)
        files = []
        if directory is not None:
            for src in sorted(directory.iterdir(), key=lambda p: p.name.casefold()):
                if NOTICE.fullmatch(src.name) and not src.is_symlink() and src.is_file():
                    relative = Path(package, version, src.name)
                    target = destination / relative
                    target.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(src, target)
                    files.append(str(relative))
                    supplied += 1
        records.append(f"{key}\t" + (", ".join(files) or "No standalone top-level notice in resolved package"))
    if supplied == 0:
        raise ValueError("No dependency notices were discovered in the resolved package cache.")
    (destination / "INDEX.txt").write_text(
        "Resolved Windows x64 packages and notice files included in this archive.\n"
        "A missing notice file here does not imply the package has no license.\n\n"
        + "\n".join(records) + "\n",
        encoding="utf-8",
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assets", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    collect(args.assets, args.destination)
