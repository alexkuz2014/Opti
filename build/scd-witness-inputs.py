#!/usr/bin/env python3
"""Bind exact private SCD/FDD witness inputs; NOT a trust, rights or native proof.

Read-only, offline, no executable launch, extraction, download or retention.
Caller owns quiescent stage/package/evidence files. All independent review
records remain opaque bytes; matching their digests authenticates nothing.
"""
import argparse
from contextlib import contextmanager
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import stat
import os
import struct
import sys
import xml.etree.ElementTree as ET
import zipfile


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


S = load("scd_folder", "scd-folder-candidate.py")
C = load("scd_clean_contract", "scd-clean-host-contract.py")
F = load("stable_fdd_gate", "stable-fdd-candidate-gate.py")
need, exact, hash64 = C.need, C.exact, C.hash64
PIN_SCHEMA = "opti.scd.witness-review-inputs.v1"
FOLDER_PIN_SCHEMA = "opti.scd.clean-host-folder-pins.v2"
RESULT = "EXACT_BYTES_BOUND_ONLY_INDEPENDENT_REVIEW_AND_NATIVE_PROOF_REQUIRED"
HOSTS = {"ordinary": "Opti.exe", "dev": "Opti.Dev.exe", "cli": "opti-cli.exe"}
PACKS = {"core": "Microsoft.NETCore.App.Runtime.win-x64",
         "desktop": "Microsoft.WindowsDesktop.App.Runtime.win-x64",
         "apphost": "Microsoft.NETCore.App.Host.win-x64"}
MAX_ARCHIVE = 2 * 1024**3
MAX_EVIDENCE = 1024 * 1024
CHUNK = 1024 * 1024
MAX_MEMBERS = 16000


def digest(data):
    return hashlib.sha256(data).hexdigest()


def file_key(info):
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def read_local(path, maximum):
    S.directory(path.parent)
    return S.read_bounded(path, maximum)


def read_json(path):
    return S.strict_json(read_local(path, S.MAX_JSON))


def record_shape(row):
    exact(row, {"bytes", "sha256"}, "member record")
    need(type(row["bytes"]) is int and 0 < row["bytes"] <= S.MAX_FILE, "member length")
    hash64(row["sha256"], "member digest")


def records_shape(rows):
    need(type(rows) is dict and 0 < len(rows) <= MAX_MEMBERS, "member set")
    seen = set()
    for name, row in rows.items():
        S.safe_relative(name)
        need(name.casefold() not in seen, "case-insensitive member collision")
        seen.add(name.casefold())
        record_shape(row)


def stream_record(stream, maximum):
    sha = hashlib.sha256(); count = 0
    while chunk := stream.read(CHUNK):
        count += len(chunk)
        need(count <= maximum, "bounded stream")
        sha.update(chunk)
    return {"bytes": count, "sha256": sha.hexdigest()}


@contextmanager
def held_archive(path, expected_sha, package=False):
    hash64(expected_sha, "archive pin")
    S.directory(path.parent)
    before = S.ordinary(path)
    need(0 < before.st_size <= MAX_ARCHIVE, "bounded archive")
    with path.open("rb") as handle:
        need(file_key(os.fstat(handle.fileno())) == file_key(before), "archive identity changed")
        first = stream_record(handle, MAX_ARCHIVE)
        need(first == {"bytes": before.st_size, "sha256": expected_sha}, "archive digest mismatch")
        handle.seek(0)
        with zipfile.ZipFile(handle) as archive:
            entries = archive.infolist()
            need(0 < len(entries) <= MAX_MEMBERS, "bounded zip entries")
            seen = set(); files = {}; total = 0
            for row in entries:
                name = row.filename
                # OPC NuGet has this one bracketed root member; it is not an output path.
                if not (package and name == "[Content_Types].xml"):
                    S.safe_relative(name)
                mode = (row.external_attr >> 16) & 0xF000
                need(row.orig_filename == name and not row.is_dir() and mode in (0, stat.S_IFREG)
                     and not row.external_attr & 0x400 and not row.flag_bits & 1
                     and row.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                     and 0 < row.file_size <= S.MAX_FILE, "unsafe zip entry")
                need(name.casefold() not in seen, "duplicate/colliding zip entry")
                seen.add(name.casefold()); files[name] = row
                total += row.file_size
                need(total <= MAX_ARCHIVE, "bounded archive expansion")
            # Refuse path-prefix collisions such as a file 'dir' plus 'dir/file'.
            for name in files:
                parts = name.casefold().split("/")
                need(not any("/".join(parts[:i]) in seen for i in range(1, len(parts))), "zip file-prefix collision")
            yield archive, files
        handle.seek(0)
        need(stream_record(handle, MAX_ARCHIVE) == first and
             file_key(os.fstat(handle.fileno())) == file_key(before) == file_key(S.ordinary(path)),
             "archive changed during verification")


def zip_records(archive, files):
    records = {}
    for name, entry in sorted(files.items()):
        with archive.open(entry) as stream:
            record = stream_record(stream, entry.file_size)
        need(record["bytes"] == entry.file_size, "zip length mismatch")
        records[name] = record
    return records


def bounded_member(archive, entry, maximum):
    need(entry.file_size <= maximum, "bounded metadata member")
    with archive.open(entry) as stream:
        raw = stream.read(maximum + 1)
    need(len(raw) == entry.file_size, "metadata length mismatch")
    return raw


def verify_stage(stage, source, expected_sha):
    stage = S.directory(stage)
    need({p.name for p in stage.iterdir()} == set(HOSTS) | {"STATIC-REVIEW.json"}, "unexpected stage root member")
    raw = read_local(stage / "STATIC-REVIEW.json", S.MAX_JSON)
    need(digest(raw) == expected_sha, "stage receipt digest mismatch")
    receipt = S.strict_json(raw)
    false_flags = {"nativeProofAuthenticated", "retentionAllowed", "releaseApproved", "sourceIdentityAuthenticated", "publisherTrustAuthenticated"}
    exact(receipt, false_flags | {"schema", "status", "sourceClaim", "variants"}, "static receipt shape")
    need(receipt["schema"] == "opti.scd.folder-static-candidate.v1" and
         receipt["status"] == "STATIC_FOLDER_CANDIDATE_ONLY_NATIVE_AND_RIGHTS_REVIEW_REQUIRED"
         and receipt["sourceClaim"] == source and all(receipt[k] is False for k in false_flags), "stage context")
    exact(receipt["variants"], HOSTS, "stage variant set")
    all_files = {}; runtime_leaves = {}; patch = None
    for variant, host in HOSTS.items():
        row = receipt["variants"][variant]
        exact(row, {"entryVersion", "includedFrameworks", "files", "runtimePackIds"}, "stage variant shape")
        frameworks = {"Microsoft.NETCore.App"} | ({"Microsoft.WindowsDesktop.App"} if variant != "cli" else set())
        exact(row["includedFrameworks"], frameworks, "stage framework set")
        versions = set(row["includedFrameworks"].values())
        current_patch = row["includedFrameworks"]["Microsoft.NETCore.App"]
        need(len(versions) == 1 and type(current_patch) is str and S.VERSION.fullmatch(current_patch)
             and row["entryVersion"] == source["version"], "stage runtime version")
        need(patch is None or patch == current_patch, "stage variant patch drift")
        patch = current_patch
        expected_packs = {f"runtimepack.{name}.Runtime.win-x64/{patch}" for name in frameworks}
        need(type(row["runtimePackIds"]) is list and sorted(row["runtimePackIds"]) == sorted(expected_packs), "stage runtime package set")
        files = S.scan(S.directory(stage / variant))
        need(type(row["files"]) is dict and set(files) == set(row["files"]), "stage file set changed")
        need(host in files, "stage executable missing")
        need(("Opti.dll" if variant != "cli" else "opti-cli.dll") in files, "stage entry DLL missing")
        required = S.CORE | (S.DESKTOP if variant != "cli" else set())
        need(required <= files.keys(), "stage runtime dependency missing")
        S.apphost(files[host])
        for name, path in files.items():
            item = row["files"][name]
            exact(item, {"bytes", "sha256", "metadataOwners"}, "stage file record")
            expected = {k: item[k] for k in ("bytes", "sha256")}; record_shape(expected)
            need(S.file_record(path) == expected, "stage member changed")
            owners = item["metadataOwners"]
            need(type(owners) is list and len(owners) == len(set(owners)) and
                 all(type(o) is str and S.PACKAGE.fullmatch(o) for o in owners), "stage owner shape")
            runtime_owners = {o for o in owners if o.startswith("runtimepack.")}
            need(runtime_owners <= expected_packs and len(runtime_owners) <= 1, "stage runtime member owner")
            # Core hostfxr/hostpolicy may not be listed in deps, but must be bound to exact runtime bytes.
            if name in S.CORE:
                owner = f"runtimepack.{PACKS['core']}/{patch}"
                need(not runtime_owners or runtime_owners == {owner}, "core owner mismatch")
                runtime_owners = {owner}
            elif name in S.DESKTOP:
                owner = f"runtimepack.{PACKS['desktop']}/{patch}"
                need(runtime_owners == {owner}, "desktop owner mismatch")
            if runtime_owners:
                owner, = runtime_owners
                key = "core" if owner == f"runtimepack.{PACKS['core']}/{patch}" else "desktop"
                existing = runtime_leaves.setdefault((key, name.casefold()), expected)
                need(existing == expected, "variant runtime leaf bytes differ")
            all_files[f"{variant}/{name}"] = expected
    need(all_files["ordinary/Opti.dll"] != all_files["dev/Opti.dll"], "ordinary/DEV entry identical")
    return patch, all_files, runtime_leaves


LEGAL = re.compile(r"(?i)(?:licen[cs]e|copying|third[-_ ]?party[-_ ]?notices?|notice)(?:[._ -][A-Za-z0-9._ -]*)?(?:\.(?:txt|md|html|htm|rst))?\Z")


def inspect_pack(path, key, patch, pins, evidence_dir, runtime_leaves):
    exact(pins, {"sha256", "signatureReviewSha256", "rightsReviewSha256"}, "runtime pack pin fields")
    for value in pins.values(): hash64(value, "runtime pack pin")
    # These are caller-approved review record digest references, not verification results.
    for kind in ("signature", "rights"):
        raw = read_local(evidence_dir / f"{key}.{kind}-review.json", MAX_EVIDENCE)
        need(digest(raw) == pins[f"{kind}ReviewSha256"], "review record digest mismatch")
    with held_archive(path, pins["sha256"], package=True) as (archive, files):
        records = zip_records(archive, files)
        nuspec = [n for n in files if "/" not in n and n.lower().endswith(".nuspec")]
        need(len(nuspec) == 1 and ".signature.p7s" in files, "package identity/signature member missing")
        raw = bounded_member(archive, files[nuspec[0]], MAX_EVIDENCE)
        # Explicit UTF-8 only; no DTD/entity or binary encoded bypass.
        text = raw.decode("utf-8-sig")
        need("\0" not in text and re.search(r"<!\s*(?:DOCTYPE|ENTITY)", text, re.I) is None, "unsafe nuspec XML")
        root = ET.fromstring(text)
        metadata = root.findall("{*}metadata")
        need(root.tag.rsplit("}", 1)[-1] == "package" and len(metadata) == 1, "nuspec structure")
        id_rows = metadata[0].findall("{*}id"); version_rows = metadata[0].findall("{*}version")
        need(len(id_rows) == len(version_rows) == 1 and id_rows[0].text == PACKS[key]
             and version_rows[0].text == patch, "wrong runtime pack identity")
        declarations = metadata[0].findall("{*}license")
        need(len(declarations) <= 1, "ambiguous license declaration")
        explicit = None
        if declarations and declarations[0].get("type") == "file":
            explicit = S.safe_relative(declarations[0].text or "")
            need(explicit in files, "declared license file absent")
        legal = {}
        for name, entry in files.items():
            if LEGAL.fullmatch(name.rsplit("/", 1)[-1]) or name == explicit:
                raw = bounded_member(archive, entry, MAX_EVIDENCE)
                decoded = raw.decode("utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig")
                need("\0" not in decoded and decoded.strip(), "invalid legal text")
                legal[name] = records[name]
        need(any("license" in n.lower() or "licence" in n.lower() or "copying" in n.lower() or n == explicit for n in legal), "license text absent")
        matches = {}
        prefix = ("runtimes/win-x64/native/", "runtimes/win-x64/lib/net10.0/")
        for (owner, leaf), expected in runtime_leaves.items():
            if owner != key: continue
            options = [name for name, record in records.items() if any(name.startswith(p) and name[len(p):].casefold() == leaf for p in prefix) and record == expected]
            need(len(options) == 1, "runtime leaf not uniquely bound to pinned pack")
            matches[leaf] = options[0]
        if key == "apphost":
            raw_host = "runtimes/win-x64/native/apphost.exe"
            need(raw_host in files, "apphost pack missing native apphost")
            host = bounded_member(archive, files[raw_host], S.MAX_HOST); S.pe_x64(host)
            matches["rawApphost"] = raw_host  # no transformed executable provenance claim
        else:
            need(bool(matches), "runtime pack lacks matched staged members")
        return {"id": PACKS[key], "version": patch, "archiveSha256": pins["sha256"],
                "manifest": records[nuspec[0]], "signatureMember": records[".signature.p7s"],
                "legalDocuments": legal, "matchedRuntimeLeaves": matches,
                "reviewRecordDigests": {k: pins[k] for k in ("signatureReviewSha256", "rightsReviewSha256")},
                "signatureVerified": False, "rightsApproved": False, "transformedApphostAuthenticated": False}


def canonical_members_hash(rows):
    # Exact canonical digest includes relative path, byte length and SHA-256 for
    # every leaf in the individual folder, not merely its (possibly shared) host.
    return digest(json.dumps(rows, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii"))


def verify_folder_pins(pins):
    exact(pins, {"schema", "source", "scdPackageSha256", "fddPackageSha256", "stageReceiptSha256", "variants"}, "folder pin fields")
    need(pins["schema"] == FOLDER_PIN_SCHEMA, "folder pin schema")
    C.source_identity(pins["source"])
    for key in ("scdPackageSha256", "fddPackageSha256", "stageReceiptSha256"):
        hash64(pins[key], "folder input pin digest")
    need(pins["scdPackageSha256"] != pins["fddPackageSha256"], "separate package identities")
    exact(pins["variants"], HOSTS, "folder pin variants")
    for variant, row in pins["variants"].items():
        exact(row, {"scdExeSha256", "scdEntryDllSha256", "scdFolderManifestSha256"} |
              ({"fddExeSha256"} if variant != "cli" else set()), "folder variant pins")
        for value in row.values(): hash64(value, "folder variant digest")
    ordinary, dev = (pins["variants"][v] for v in ("ordinary", "dev"))
    need(ordinary["fddExeSha256"] != dev["fddExeSha256"] and
         ordinary["scdEntryDllSha256"] != dev["scdEntryDllSha256"] and
         len({row["scdFolderManifestSha256"] for row in pins["variants"].values()}) == 3,
         "distinct complete variant custody")
    # SDK apphosts may embed the same 'Opti.dll' for ordinary/DEV. Identity is
    # the complete folder and managed entry, not an artificial distinct EXE.
    for source_variant in (ordinary, dev):
        need(source_variant["fddExeSha256"] not in {v["scdExeSha256"] for v in pins["variants"].values()},
             "FDD negative host differs from SCD apphosts")


def verify(review, stage, scd_zip, fdd_zip, packs_dir, evidence_dir):
    exact(review, {"schema", "source", "stageReceiptSha256", "scdPackageSha256", "fddPackageSha256", "fddMembers", "fddSourceReviewSha256", "runtimePacks"}, "caller review fields")
    need(review["schema"] == PIN_SCHEMA, "caller review schema")
    C.source_identity(review["source"])
    for k in ("stageReceiptSha256", "scdPackageSha256", "fddPackageSha256", "fddSourceReviewSha256"): hash64(review[k], "review digest")
    records_shape(review["fddMembers"])
    exact(review["runtimePacks"], PACKS, "runtime pack pins")
    patch, scd_files, runtime_leaves = verify_stage(stage, review["source"], review["stageReceiptSha256"])
    with held_archive(scd_zip, review["scdPackageSha256"]) as (z, files):
        need(zip_records(z, files) == scd_files, "SCD ZIP differs from stage exact member inventory")
    evidence_dir = S.directory(evidence_dir)
    need({p.name for p in evidence_dir.iterdir()} == {"fdd.source-review.json"} |
         {f"{key}.{kind}-review.json" for key in PACKS for kind in ("signature", "rights")}, "exact review record set")
    need(digest(read_local(evidence_dir / "fdd.source-review.json", MAX_EVIDENCE)) == review["fddSourceReviewSha256"], "FDD review reference mismatch")
    with held_archive(fdd_zip, review["fddPackageSha256"]) as (z, files):
        fdd_files = zip_records(z, files)
        legal_names = {n for n in files if re.fullmatch(r"licenses/(?:[A-Za-z0-9._-]+/)+[A-Za-z0-9._-]+", n)
                       and all(c not in {".", ".."} for c in n.split("/"))}
        need(fdd_files == review["fddMembers"] and F.PACKAGE <= files.keys() <= F.PACKAGE | legal_names
             and legal_names and len(files) <= 32 and sum(r["bytes"] for r in fdd_files.values()) <= 100 * 1024**2
             and {name for name in files if name.lower().endswith(".exe")} == {HOSTS["ordinary"], HOSTS["dev"]}, "FDD ZIP member mismatch")
        notice = S.strict_json(bounded_member(z, files["NOTICE-MANIFEST.json"], MAX_EVIDENCE))
        need(type(notice) is dict and type(notice.get("documents")) is dict and set(notice["documents"]) == legal_names,
             "FDD notice member set")
        for name, row in notice["documents"].items():
            need(type(row) is dict and type(row.get("bytes")) is int and row["bytes"] == fdd_files[name]["bytes"]
                 and row.get("sha256") == fdd_files[name]["sha256"], "FDD legal member identity")
        checksums = bounded_member(z, files["SHA256SUMS.txt"], MAX_EVIDENCE).decode("ascii").splitlines()
        need(len(checksums) == len(files) - 1 and set(checksums) ==
             {r["sha256"] + "  " + n for n, r in fdd_files.items() if n != "SHA256SUMS.txt"}, "FDD checksum set")
        for variant in ("ordinary", "dev"):
            row = files[HOSTS[variant]]
            with z.open(row) as stream: prefix = stream.read(S.MAX_HOST)
            S.pe_x64(prefix)
            marker = prefix.find(S.SIGNATURE)
            need(marker >= 8 and prefix.find(S.SIGNATURE, marker + 1) == -1 and
                 0 < struct.unpack_from("<Q", prefix, marker - 8)[0] < row.file_size, "FDD bundle shape required")
    packs_dir = S.directory(packs_dir)
    pack_files = {k: packs_dir / f"{name.lower()}.{patch}.nupkg" for k, name in PACKS.items()}
    need({p.name for p in packs_dir.iterdir()} == {p.name for p in pack_files.values()}, "exact runtime pack input set")
    runtime = {k: inspect_pack(p, k, patch, review["runtimePacks"][k], evidence_dir, runtime_leaves) for k, p in pack_files.items()}
    variants = {}
    for v, host in HOSTS.items():
        prefix = v + "/"
        members = {n[len(prefix):]: r for n, r in scd_files.items() if n.startswith(prefix)}
        entry = "opti-cli.dll" if v == "cli" else "Opti.dll"
        row = {"scdExeSha256": members[host]["sha256"], "scdEntryDllSha256": members[entry]["sha256"],
               "scdFolderManifestSha256": canonical_members_hash(members)}
        if v != "cli": row["fddExeSha256"] = fdd_files[host]["sha256"]
        variants[v] = row
    pins = {"schema": FOLDER_PIN_SCHEMA, "source": review["source"], "scdPackageSha256": review["scdPackageSha256"],
            "fddPackageSha256": review["fddPackageSha256"], "stageReceiptSha256": review["stageReceiptSha256"],
            "variants": variants}
    verify_folder_pins(pins)
    return {"status": RESULT, "folderCleanHostInputPins": pins, "v1BundleWitnessCompatible": False,
            "stageReceiptSha256": review["stageReceiptSha256"], "scdMembers": scd_files, "fddMembers": fdd_files,
            "runtimePacks": runtime, "fddSourceReviewSha256": review["fddSourceReviewSha256"],
            "nativeProofAuthenticated": False, "sourceIdentityAuthenticated": False, "signatureVerified": False,
            "rightsApproved": False, "retentionAllowed": False, "releaseApproved": False, "folderNativeWitnessRequired": True, "cliNativeWitnessRequired": True}


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("review", "stage", "scd-zip", "fdd-zip", "packs-dir", "evidence-dir"):
        p.add_argument("--" + name, type=Path, required=True)
    a = p.parse_args(argv)
    try:
        result = verify(read_json(a.review), a.stage, a.scd_zip, a.fdd_zip, a.packs_dir, a.evidence_dir)
    except (ValueError, KeyError, TypeError, AttributeError, OSError, UnicodeError, struct.error,
            zipfile.BadZipFile, RuntimeError, ET.ParseError, RecursionError, NotImplementedError):
        print("SCD witness inputs refused; review exact local inputs and pin evidence.", file=sys.stderr)
        return 2
    print(json.dumps(result, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
