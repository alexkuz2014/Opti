#!/usr/bin/env python3
"""Offline review inventory for Opti's .NET 10 win-x64 single-file deliverables."""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import struct
import sys
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET
import zipfile
import zlib


SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
TARGET = ".NETCoreApp,Version=v10.0/win-x64"
ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,99}\Z")
TEXT = re.compile(r"(?:licen[cs]e|copying|copyright|notice|third[-_. ]?party[-_. ]?notices?|redist)(?:[._-][A-Za-z0-9_-]+)?(?:\.(?:txt|md|html|htm))?\Z", re.I)
MAX_EXECUTABLE = 256 * 1024**2
MAX_DOCUMENT = 2 * 1024**2
NAMES = {"Opti.exe": "Opti", "opti-cli.exe": "opti-cli", "Opti.Dev.exe": "Opti"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def safe_path(name):
    parts = name.split("/")
    require(all(re.fullmatch(r"[A-Za-z0-9._ +()-]+", p) and p not in {".", ".."} and p[-1] not in " ." for p in parts),
            "Unsafe or unsupported file name")
    require(not any(re.fullmatch(r"(?i)(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])", p.split(".")[0]) for p in parts),
            "Reserved Windows path")
    return PurePosixPath(name)


def package_key(key, runtime=False):
    name, separator, version = key.partition("/")
    if runtime:
        require(name.startswith("runtimepack."), "Unexpected runtime pack")
        name = name.removeprefix("runtimepack.")
    require(separator and ID.fullmatch(name) and ID.fullmatch(version), "Unsupported package identity")
    return name, version


def json_read(raw):
    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), "Duplicate key in JSON input")
        return obj
    return json.loads(raw, object_pairs_hook=unique)


def unpack_member(raw, info):
    offset, size, compressed, _ = info
    data = raw[offset:offset + (compressed or size)]
    if compressed:
        unzip = zlib.decompressobj(-15)
        data = unzip.decompress(data, size + 1)
        require(unzip.eof and not unzip.unused_data and not unzip.unconsumed_tail, "Invalid compressed member")
    require(len(data) == size, "Incorrect embedded member size")
    return data


def bundle(path, extracts=None):
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= MAX_EXECUTABLE,
            "Missing, linked or oversized executable")
    raw = path.read_bytes()
    marker = raw.find(SIGNATURE)
    pe_offset, = struct.unpack_from("<I", raw, 0x3C)
    require(raw[:2] == b"MZ" and pe_offset >= 0x40 and
            raw[pe_offset:pe_offset + 6] == b"PE\0\0\x64\x86" and
            raw[pe_offset + 24:pe_offset + 26] == b"\x0b\x02", "Not a Windows x64 PE+")
    require(marker >= 8 and raw.find(SIGNATURE, marker + 1) == -1, "Not a supported PE bundle")
    cursor, = struct.unpack_from("<Q", raw, marker - 8)
    start = cursor
    require(marker + len(SIGNATURE) <= start < len(raw), "Invalid bundle header offset")

    def read(fmt):
        nonlocal cursor
        result = struct.unpack_from("<" + fmt, raw, cursor)
        cursor += struct.calcsize("<" + fmt)
        return result

    def name():
        nonlocal cursor
        size = 0
        for shift in range(0, 35, 7):
            byte, = read("B")
            size |= (byte & 127) << shift
            if byte < 128:
                break
        else:
            raise ValueError("Invalid bundle string")
        require(0 < size <= 1024 and cursor + size <= len(raw), "Invalid bundle string length")
        string = raw[cursor:cursor + size].decode("utf-8")
        cursor += size
        return string

    major, minor, count = read("III")
    require((major, minor) == (6, 0) and 0 < count <= 4096, "Unsupported bundle version or entry count")
    name()
    do, ds, co, cs, flags = read("QQQQQ")
    require(flags == 1, "Unexpected bundle extraction flags")
    files = {}
    seen = set()
    for _ in range(count):
        offset, size, compressed, file_type = read("QQQB")
        entry = name()
        safe_path(entry)
        require(entry.casefold() not in seen and 0 < offset <= start and
                0 <= size <= MAX_EXECUTABLE and (not compressed or compressed < size) and
                offset + (compressed or size) <= start, "Invalid or duplicate bundle manifest entry")
        seen.add(entry.casefold())
        files[entry] = (offset, size, compressed, file_type)
    root = NAMES.get(path.name)
    require(root is not None, "Use only Opti.exe, Opti.Dev.exe and opti-cli.exe")
    metadata = []
    for suffix, expected in ((".deps.json", (do, ds, 3)), (".runtimeconfig.json", (co, cs, 4))):
        offset, size, compressed, file_type = files[root + suffix]
        require((offset, size, file_type) == expected and 0 < size <= MAX_DOCUMENT,
                "Embedded metadata does not match the bundle header")
        metadata.append(json_read(unpack_member(raw, files[root + suffix])))
    hashes = {}
    for member, info in files.items():
        data = unpack_member(raw, info)
        hashes[member] = digest(data)
        if extracts is not None and member in extracts:
            destination = extracts[member]
            require(not destination.exists() and not destination.is_symlink(), "Extraction destination exists")
            destination.write_bytes(data)
    if extracts is not None:
        require(set(extracts).issubset(files), "Required managed assembly is missing")
    return digest(raw), files, *metadata, hashes


def asset_names(target):
    for group in ("runtime", "native", "resources", "runtimeTargets"):
        for path, definition in target.get(group, {}).items():
            leaf = safe_path(path).name
            if group == "runtimeTargets" and definition.get("rid") not in {"win-x64", "win"}:
                continue
            if leaf != "_._":
                yield (definition["locale"] + "/" + leaf if definition.get("locale") else leaf).casefold()


def contents(exe, extracts=None):
    sha, members, deps, config, hashes = bundle(exe, extracts)
    require(deps["runtimeTarget"]["name"] == TARGET, "Unexpected runtime target")
    framework = {x["name"]: x["version"] for x in config["runtimeOptions"]["includedFrameworks"]}
    names = {"Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App"} if NAMES[exe.name] == "Opti" else {"Microsoft.NETCore.App"}
    require(set(framework) == names, "Unexpected self-contained framework declaration")
    targets = deps["targets"][TARGET]
    versions = [key.partition("/")[2] for key, desc in deps["libraries"].items()
                if desc["type"] == "project" and key.partition("/")[0] == NAMES[exe.name]]
    require(len(versions) == 1 and ID.fullmatch(versions[0]), "Missing or ambiguous application version")
    require(set(targets) == set(deps["libraries"]), "Runtime target and library list differ")
    packages, pack_ids, owners = set(), set(), {}
    for key, target in targets.items():
        kind = deps["libraries"][key]["type"]
        require(kind in {"project", "package", "runtimepack"}, "Unknown component type")
        if kind != "project":
            name, version = package_key(key, kind == "runtimepack")
            packages.add((name, version))
            if kind == "runtimepack":
                pack_ids.add((name, version))
        for filename in asset_names(target):
            owners.setdefault(filename, set()).add(key.removeprefix("runtimepack."))
    require(pack_ids == {(f"{k}.Runtime.win-x64", v) for k, v in framework.items()}, "Framework versions do not match exact runtime packs")
    license_notes = {
        "Microsoft .NET Library License": ["coreclr.dll", "microsoft.diasymreader.native.amd64.dll",
                                           "presentationnative_cor3.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll"],
        "Windows SDK License": ["d3dcompiler_47_cor3.dll"],
    }
    actual = {x.casefold(): x for x in members}
    possible = {k: [actual[n] for n in v if n in actual] for k, v in license_notes.items()}
    for suffix in (".deps.json", ".runtimeconfig.json"):
        owners[NAMES[exe.name].casefold() + suffix] = {"Opti bundle metadata"}
    files = [{"path": name, "manifestType": info[3], "manifestSize": info[1], "sha256": hashes[name],
              "metadataCandidates": sorted(owners.get(name.casefold(), set()))}
             for name, info in sorted(members.items())]
    return {"name": exe.name, "version": versions[0], "sha256": sha, "includedFrameworks": framework,
            "bundleFiles": files, "ownerMappingUnreviewed": True,
            "unmappedOrAmbiguousFiles": [r["path"] for r in files if len(r["metadataCandidates"]) != 1],
            "windowsTermsEvidence": {"singleFileHostAndRuntimeAreSeparateReview": True, **possible}}, packages


def package(cache, name, version):
    base = f"{name.lower()}.{version.lower()}.nupkg"
    matches = [p for p in (cache / base, cache / name.lower() / version.lower() / base) if p.is_file()]
    record = {"name": name, "version": version, "source": f"https://www.nuget.org/packages/{name}/{version}",
              "purl": f"pkg:nuget/{name.lower()}@{version}", "legalReview": "required", "documents": []}
    if not matches:
        record["evidence"] = "package-file-missing"
        return record, {}
    path, = matches
    require(path.resolve().is_relative_to(cache.resolve()) and not path.is_symlink() and path.stat().st_size <= MAX_EXECUTABLE,
            "Unsafe or oversized NuGet archive")
    record["nupkgSha256"] = digest(path.read_bytes())
    documents = {}
    with zipfile.ZipFile(path) as archive:
        manifest = [x for x in archive.infolist() if x.filename.count("/") == 0 and x.filename.lower().endswith(".nuspec")]
        require(len(manifest) == 1 and manifest[0].file_size <= MAX_DOCUMENT, "Missing or ambiguous NuGet manifest")
        xml = archive.read(manifest[0])
        require(not re.search(rb"<!\s*(?:DOCTYPE|ENTITY)", xml, re.I), "Unsupported NuGet manifest XML")
        meta = ET.fromstring(xml).find("{*}metadata")
        require(meta is not None and (meta.findtext("{*}id") or "").casefold() == name.casefold() and
                (meta.findtext("{*}version") or "").casefold() == version.casefold(), "NuGet identity does not match bundle")
        declared = meta.find("{*}license")
        if declared is not None:
            record["licenseDeclaration"] = {"type": declared.get("type"), "value": (declared.text or "").strip()}
        url = meta.find("{*}repository")
        if url is not None:
            origin = urlsplit(url.get("url") or "")
            if origin.scheme == "https" and origin.hostname and not (origin.username or origin.password or origin.query or origin.fragment):
                record["repository"] = origin.geturl()
                commit = url.get("commit") or ""
                if re.fullmatch(r"[0-9a-f]{40,64}", commit):
                    record["repositoryCommit"] = commit
        license_file = record.get("licenseDeclaration", {})
        explicitly_named = license_file.get("value") if license_file.get("type") == "file" else None
        found = set()
        for item in archive.infolist():
            if item.is_dir() or not (TEXT.fullmatch(PurePosixPath(item.filename).name) or item.filename == explicitly_named):
                continue
            legal = safe_path(item.filename)
            lower = str(legal).casefold()
            require(lower not in found and (item.external_attr >> 16) & 0xF000 != 0xA000 and 0 < item.file_size <= MAX_DOCUMENT,
                    "Duplicate, linked, oversized or empty legal file")
            found.add(lower)
            data = archive.read(item)
            # Do not let an archive describe arbitrary binary files as a copyable license.
            require(not legal.suffix or legal.suffix.casefold() in {".txt", ".md", ".html", ".htm", ".rst"},
                    "Unexpected legal file format")
            codec = "utf-16" if data.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
            decoded = data.decode(codec)
            require(bool(decoded.strip()) and "\0" not in decoded, "Unexpected binary or empty legal file")
            subpath = f"notices/{name.lower()}/{version.lower()}/{legal}"
            documents[subpath] = data
            role = "license-text" if item.filename == explicitly_named or re.match(r"(?i)licen[cs]e|copying", legal.name) else "notice-or-other"
            record["documents"].append({"path": subpath, "sha256": digest(data), "kind": role})
        record["documents"].sort(key=lambda row: row["path"])
        if explicitly_named and explicitly_named.casefold() not in found:
            record["evidence"] = "declared-license-file-missing"
        elif not any(row["kind"] == "license-text" for row in record["documents"]):
            record["evidence"] = "complete-license-text-not-found-in-package"
        else:
            record["evidence"] = "package-legal-files-present-not-reviewed"
    return record, documents


def cyclonedx(artifacts, packages):
    root = {"type": "application", "name": "Opti win-x64 candidate inventory", "bom-ref": "opti-win-x64"}
    components, dependencies = [], [{"ref": root["bom-ref"], "dependsOn": sorted(x["sha256"] for x in artifacts)}]
    for artifact in artifacts:
        components.append({"type": "application", "name": artifact["name"], "version": artifact["version"], "bom-ref": artifact["sha256"],
                           "hashes": [{"alg": "SHA-256", "content": artifact["sha256"]}]})
        dependencies.append({"ref": artifact["sha256"], "dependsOn": artifact["packages"]})
    for p in packages:
        c = {"type": "library", "name": p["name"], "version": p["version"], "purl": p["purl"], "bom-ref": p["purl"],
             "externalReferences": [{"type": "distribution", "url": p["source"]}]}
        declaration = p.get("licenseDeclaration", {})
        if declaration.get("type") == "expression" and declaration.get("value"):
            # Namespace and text are package declarations and never concluded rights.
            c["licenses"] = [{"expression": declaration["value"]}]
        components.append(c)
    return {"bomFormat": "CycloneDX", "specVersion": "1.5", "version": 1,
            "metadata": {"component": root}, "components": components, "dependencies": dependencies}


def write_json(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def compose(app, cli, cache, out, dev=None, extra_packages=(), extracts=None):
    require((app.name, cli.name) == ("Opti.exe", "opti-cli.exe") and (dev is None or dev.name == "Opti.Dev.exe"),
            "Inputs must be Opti.exe, opti-cli.exe, and optional Opti.Dev.exe")
    require(cache.is_dir() and not out.exists() and not out.is_symlink(), "Use a real cache and a new output directory")
    artifacts, selected = [], set(extra_packages)
    for exe in (app, cli) + ((dev,) if dev is not None else ()):
        art, packages = contents(exe, None if extracts is None else extracts.get(exe.name))
        art["packages"] = sorted(f"pkg:nuget/{name.lower()}@{version}" for name, version in packages)
        artifacts.append(art)
        selected.update(packages)
    require(len({x["version"] for x in artifacts}) == 1, "Application versions differ")
    require(len(selected) == len({(n.casefold(), v.casefold()) for n, v in selected}),
            "Duplicate case-folded package identity")
    package_entries, documents = [], {}
    for name, version in sorted(selected, key=lambda x: (x[0].lower(), x[1].lower())):
        p, docs = package(cache, name, version)
        require(not documents.keys() & docs.keys(), "Duplicate case-folded package identity")
        package_entries.append(p)
        documents.update(docs)
    checklist = ["Owner review of project terms and third-party redistribution is not supplied.",
                 "PE host and ownership of bundled files are not proved by .deps metadata.",
                 "Resolve unmapped or ambiguous bundle entries and identify exact app host build input.",
                 "Apply .NET Library and Windows SDK terms to affected files separately from NuGet declarations."]
    for item in package_entries:
        if item["evidence"] != "package-legal-files-present-not-reviewed":
            checklist.append(f"{item['name']}/{item['version']}: {item['evidence']}.")
    out.mkdir()
    for subpath, document in sorted(documents.items()):
        file = out / subpath
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(document)
    write_json(out / "review.json", {"status": "BLOCKED_PENDING_REVIEW", "scope": "exact exe fingerprints; static .NET bundle paths and declared package graph",
                                     "artifacts": artifacts, "packages": package_entries, "openChecks": checklist})
    write_json(out / "composition.cdx.json", cyclonedx(artifacts, package_entries))
    return len(checklist)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--dev", type=Path)
    parser.add_argument("--nuget-cache", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--require-cleared", action="store_true", help="Fail while legal/ownership review is outstanding; this tool does not clear rights.")
    args = parser.parse_args()
    try:
        count = compose(args.app, args.cli, args.nuget_cache, args.out, args.dev)
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError, struct.error, zlib.error, zipfile.BadZipFile) as exc:
        # Keep machine-readable outputs independent of private filesystem locations.
        print(f"Inventory failed ({type(exc).__name__}); no release is authorized.", file=sys.stderr)
        return 1
    print(f"Local inventory generated; {count} open checks. Not cleared for distribution.")
    return 2 if args.require_cleared else 0


if __name__ == "__main__":
    raise SystemExit(main())
