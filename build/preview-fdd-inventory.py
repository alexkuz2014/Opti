#!/usr/bin/env python3
"""Private FDD preview evidence only; never execute product code or approve distribution."""
import argparse
import collections
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import struct
import sys
import zipfile

SPEC = importlib.util.spec_from_file_location("composition", Path(__file__).with_name("release-composition.py"))
C = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(C)
VERSION, SDK, HOST_VERSION = "2.2.0-preview", "10.0.405", "10.0.16"
PRIVATE_TEST_VERSION = "2.3.0-preview"
PRIVATE_TEST_EVIDENCE_STATUS = "PRIVATE_2_3_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_235 = "2.3.5-preview"
PRIVATE_TEST_EVIDENCE_STATUS_235 = "PRIVATE_2_3_5_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_235_FEEDBACK = "2.3.5-preview.2"
PRIVATE_TEST_EVIDENCE_STATUS_235_FEEDBACK = "PRIVATE_2_3_5_PREVIEW_2_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_24 = "2.4.0-preview"
PRIVATE_TEST_EVIDENCE_STATUS_24 = "PRIVATE_2_4_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_24_FEEDBACK = "2.4.0-preview.2"
PRIVATE_TEST_EVIDENCE_STATUS_24_FEEDBACK = "PRIVATE_2_4_PREVIEW_2_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_24_BRAIN = "2.4.0-preview.3"
PRIVATE_TEST_EVIDENCE_STATUS_24_BRAIN = "PRIVATE_2_4_PREVIEW_3_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
PRIVATE_TEST_VERSION_24_DIAGNOSTICS = "2.4.0-preview.4"
PRIVATE_TEST_EVIDENCE_STATUS_24_DIAGNOSTICS = "PRIVATE_2_4_PREVIEW_4_EVIDENCE_ONLY_NOT_RELEASE_APPROVAL"
HOST_NAME = "Microsoft.NETCore.App.Host.win-x64"
HOST_ARCHIVE = f"{HOST_NAME.lower()}.{HOST_VERSION}.nupkg"
HOST_SHA = "d62e00bbc67dcf36519f938fc36cda246da8db8c06ac9df98f31bac9b3206555"
APPHOST_SHA = "ae8f9f4deaf8ccbcac32d7513062d3847d14a7b46cbd883bd2edd6afa5d49796"
SHA = re.compile(r"[0-9a-f]{64}\Z")
COMMIT = re.compile(r"[0-9a-f]{40}\Z")
VARIANTS = {"ordinary": "Opti.exe", "dev": "Opti.Dev.exe"}
MANAGED = {"Opti.dll", "Opti.Workflow.dll", "Opti.Measure.dll", "Opti.AntiStutterCapture.Experimental.dll"}
PROJECTS = {"Opti", "Opti.Core", "Opti.Native", "Opti.Analysis", "Opti.Fixes", "Opti.Measure", "Opti.Bench",
            "Opti.Workflow", "Opti.ViewModels", "Opti.AntiStutterCapture.Experimental"}
FORBIDDEN_PACKAGES = {"microsoft.diagnostics.tracing.traceevent", "microsoft.diagnostics.netcore.client"}
FORBIDDEN_LEAVES = {"coreclr.dll", "clrjit.dll", "hostfxr.dll", "hostpolicy.dll", "system.private.corelib.dll",
                    "presentationframework.dll", "presentationcore.dll", "windowsbase.dll", "presentationnative_cor3.dll",
                    "vcruntime140_cor3.dll", "wpfgfx_cor3.dll", "d3dcompiler_47_cor3.dll", "msdia140.dll",
                    "kerneltracecontrol.dll", "kerneltracecontrol.win61.dll", "dia2lib.dll", "tracereloggerlib.dll",
                    "microsoft.diagnostics.tracing.traceevent.dll", "microsoft.diagnostics.fastserialization.dll",
                    "microsoft.diagnostics.netcore.client.dll", "microsoft.diasymreader.native.amd64.dll"}
AUX_MESSAGE = "System.Diagnostics.EventLog.Messages.dll"
AUX_PACKAGE = ("System.Diagnostics.EventLog", "10.0.0")  # Exact explicit Workflow package reference; update with reviewed source.


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha_bytes(data):
    return hashlib.sha256(data).hexdigest()


def sha(path, limit=256 * 1024**2):
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= limit, "Missing/linked/oversized evidence input")
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write(path, data):
    require(not path.exists(), "Evidence path already exists")
    path.write_text(json.dumps(data, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8")


def pe_text(raw):
    require(len(raw) >= 0x40 and raw[:2] == b"MZ", "Invalid PE")
    pe, = struct.unpack_from("<I", raw, 0x3c)
    require(0x40 <= pe <= len(raw) - 24 and raw[pe:pe+4] == b"PE\0\0", "Invalid PE signature")
    machine, count, _, _, _, optsize, _ = struct.unpack_from("<HHIIIHH", raw, pe+4)
    opt = pe+24
    require(machine == 0x8664 and 0 < count <= 96 and optsize >= 152 and opt+optsize+count*40 <= len(raw)
            and struct.unpack_from("<H", raw, opt)[0] == 0x20b, "Expected bounded x64 PE+")
    certificate = struct.unpack_from("<II", raw, opt+112+4*8)
    text, spans = [], []
    for i in range(count):
        sec=opt+optsize+i*40
        size, offset = struct.unpack_from("<II", raw, sec+16)
        require(offset+size <= len(raw), "Invalid PE section")
        if size:
            spans.append((offset,offset+size))
        if raw[sec:sec+8].rstrip(b"\0") == b".text":
            require(size > 0, "Empty host code section")
            text.append(sha_bytes(raw[offset:offset+size]))
    require(len(text) == 1 and spans, "Missing/ambiguous PE code section")
    spans.sort()
    require(all(b[0] >= a[1] for a,b in zip(spans,spans[1:])), "Overlapping PE sections")
    return {"textSha256": text[0], "sectionEnd": max(b for _, b in spans), "certificateDirectory": list(certificate)}


def safe_source(path, roots):
    p = Path(path).resolve(strict=True)
    for kind, root in roots.items():
        if p.is_relative_to(root):
            return p, {"root": kind, "relativePath": p.relative_to(root).as_posix()}
    raise ValueError("Build input outside isolated roots")


def read_inputs(path, roots):
    require(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 1024**2, "Invalid publish input record")
    host, inputs = None, {}
    for row in path.read_text(encoding="utf-8-sig").splitlines():
        if not row: continue
        columns = row.split("|")
        if len(columns) == 3 and columns[0] == "host":
            src, origin = safe_source(columns[1], roots)
            require(host is None and src.name.casefold() == "apphost.exe" and columns[2].lower() == APPHOST_SHA
                    and sha(src) == APPHOST_SHA, "Expected exact selected official FDD apphost")
            host = {"sha256": APPHOST_SHA, "source": origin}
        elif len(columns) == 4 and columns[0] == "member":
            name = columns[1].replace("\\", "/")
            C.safe_path(name)
            src, origin = safe_source(columns[2], roots)
            h = columns[3].lower()
            require(len(inputs) < 4096 and name.casefold() not in inputs and SHA.fullmatch(h) and sha(src) == h,
                    "Duplicate or changed FDD member input")
            inputs[name.casefold()] = {"path": name, "sha256": h, "source": origin}
        else:
            raise ValueError("Invalid FDD input record shape")
    require(host is not None and inputs, "No exact FDD inputs")
    return host, inputs


def checked_version(expected_version):
    # The old CLI/default and its promotion gate remain pinned to 2.2. Only separate
    # nonpublishing version-specific entry points opt into the additional exact literals.
    require(expected_version in (VERSION, PRIVATE_TEST_VERSION, PRIVATE_TEST_VERSION_235, PRIVATE_TEST_VERSION_235_FEEDBACK, PRIVATE_TEST_VERSION_24, PRIVATE_TEST_VERSION_24_FEEDBACK, PRIVATE_TEST_VERSION_24_BRAIN, PRIVATE_TEST_VERSION_24_DIAGNOSTICS), "Unexpected preview version")
    return expected_version


def evidence_status(expected_version):
    checked_version(expected_version)
    return {VERSION:"PRIVATE_EVIDENCE_ONLY_RIGHTS_REVIEW_REQUIRED",
            PRIVATE_TEST_VERSION:PRIVATE_TEST_EVIDENCE_STATUS,
            PRIVATE_TEST_VERSION_235:PRIVATE_TEST_EVIDENCE_STATUS_235,
            PRIVATE_TEST_VERSION_235_FEEDBACK:PRIVATE_TEST_EVIDENCE_STATUS_235_FEEDBACK,
            PRIVATE_TEST_VERSION_24:PRIVATE_TEST_EVIDENCE_STATUS_24,
            PRIVATE_TEST_VERSION_24_FEEDBACK:PRIVATE_TEST_EVIDENCE_STATUS_24_FEEDBACK,
            PRIVATE_TEST_VERSION_24_BRAIN:PRIVATE_TEST_EVIDENCE_STATUS_24_BRAIN,
            PRIVATE_TEST_VERSION_24_DIAGNOSTICS:PRIVATE_TEST_EVIDENCE_STATUS_24_DIAGNOSTICS}[expected_version]


def framework_contract(files, deps, config, expected_version=VERSION):
    checked_version(expected_version)
    rt = config["runtimeOptions"]
    require(rt.get("tfm") == "net10.0" and "includedFrameworks" not in rt and "framework" not in rt,
            "Expected external .NET frameworks")
    rows = rt.get("frameworks")
    require(isinstance(rows, list) and len(rows) == 2 and {x["name"]:x["version"] for x in rows} ==
            {"Microsoft.NETCore.App":"10.0.0", "Microsoft.WindowsDesktop.App":"10.0.0"}, "Unexpected shared framework contract")
    require(deps["runtimeTarget"]["name"] == C.TARGET and set(deps["targets"][C.TARGET]) == set(deps["libraries"]), "Unexpected deps target")
    packages, projects = set(), set()
    for key, desc in deps["libraries"].items():
        name, version = C.package_key(key)
        kind = desc.get("type")
        if kind == "project":
            require(name in PROJECTS and version == expected_version, "Unexpected project or source version")
            projects.add(name)
        else:
            lower = name.casefold()
            require(kind == "package" and lower not in FORBIDDEN_PACKAGES and not lower.startswith(("runtimepack.", "microsoft.netcore.app.runtime.", "microsoft.windowsdesktop.app.runtime.", "microsoft.aspnetcore.app.runtime.")), "Legacy or runtime pack shipped")
            packages.add((name, version))
    require(projects == PROJECTS, "Unexpected project graph")
    names = {p.split("/")[-1].casefold() for p in files}
    require(not names.intersection(FORBIDDEN_LEAVES), "Unexpected legacy ETW/native runtime member")
    if AUX_MESSAGE in files:
        packages.add(AUX_PACKAGE)
    return packages


def package_inventory(cache, packages, members):
    """Every external embedded byte sequence must match an exact declared or explicit aux archive member."""
    matches = collections.defaultdict(list)
    byleaf = collections.defaultdict(list)
    for name in members:
        byleaf[name.split("/")[-1].casefold()].append(name)
    records, docs = [], {}
    for name, version in sorted(packages):
        record, legal = C.package(cache, name, version)
        require("nupkgSha256" in record, "Missing exact NuGet archive")
        records.append(record)
        for path, data in legal.items():
            require(path not in docs or docs[path] == data, "Conflicting legal evidence")
            docs[path] = data
        arc = cache / name.lower() / version.lower() / f"{name.lower()}.{version.lower()}.nupkg"
        require(sha(arc) == record["nupkgSha256"], "Package archive mismatch")
        with zipfile.ZipFile(arc) as z:
            require(len(z.infolist()) <= 50000, "Oversized package inventory")
            for i in z.infolist():
                for member in byleaf.get(i.filename.split("/")[-1].casefold(), []):
                    if i.is_dir() or i.file_size != members[member]["bytes"]: continue
                    if sha_bytes(z.read(i)) == members[member]["sha256"]:
                        C.safe_path(i.filename)
                        matches[member].append({"package": f"{name}/{version}", "archivePath": i.filename})
    return records, docs, matches


def prepare(root, cache, sdk_root, commit, tree, expected_version=VERSION):
    checked_version(expected_version)
    require(COMMIT.fullmatch(commit) and COMMIT.fullmatch(tree), "Invalid source identity")
    evidence = root / "evidence"; evidence.mkdir()
    inspect = root / "inspect"; inspect.mkdir()
    host_archive = root / "host-package" / HOST_ARCHIVE
    require(sha(host_archive) == HOST_SHA, "Official host archive hash differs")
    with zipfile.ZipFile(host_archive) as z:
        apphost_path = "runtimes/win-x64/native/apphost.exe"
        require(z.namelist().count(apphost_path) == 1, "Missing/ambiguous official apphost")
        host_data = z.read(apphost_path)
        require(sha_bytes(host_data) == APPHOST_SHA, "Official apphost bytes differ")
    host_code = pe_text(host_data)
    host_record, legal_docs = C.package(host_archive.parent, HOST_NAME, HOST_VERSION)
    require(host_record.get("nupkgSha256") == HOST_SHA and host_record.get("licenseDeclaration") == {"type":"expression","value":"MIT"}
            and host_record.get("evidence") == "package-legal-files-present-not-reviewed", "Missing official host license evidence")
    variants, package_records = {}, {(HOST_NAME,HOST_VERSION):host_record}
    for variant, name in VARIANTS.items():
        exe = root / "binaries" / name
        # Both QA composition versions accept Opti.exe; final QA parser also accepts Opti.Dev.exe.
        before = sha(exe,64*1024**2)
        info = C.bundle(exe)
        digest, files, deps, config = info[:4]
        require(digest == before == sha(exe,64*1024**2), "FDD executable changed or unexpectedly large")
        raw = exe.read_bytes()
        image = pe_text(raw)
        require(image["textSha256"] == host_code["textSha256"] and image["certificateDirectory"] == [0,0], "FDD host code or unsigned disposition differs")
        packages = framework_contract(files,deps,config,expected_version)
        roots={"source":(root/"sources"/variant).resolve(), "nuget":cache.resolve(), "sdk":sdk_root.resolve()}
        host, inputs=read_inputs(root/"input-records"/(variant+".txt"),roots)
        member_rows={}; spans=[]; folder=inspect/variant;folder.mkdir()
        for member,(offset,size,compressed,kind) in files.items():
            require(compressed == 0 and offset >= image["sectionEnd"] and size > 0, "Unexpected compression or host/member overlap")
            spans.append((offset,offset+size))
            data=raw[offset:offset+size]
            require(len(data)==size, "Truncated member")
            h=sha_bytes(data); selected=inputs.pop(member.casefold(),None)
            require(selected is not None and selected["sha256"] == h, "FDD member differs from recorded publish input")
            member_rows[member]={"bytes":size,"sha256":h,"input":selected["source"]}
            if member in MANAGED: (folder/member).write_bytes(data)
        spans.sort(); require(all(b[0]>=a[1] for a,b in zip(spans,spans[1:])), "Overlapping embedded members")
        require(MANAGED.issubset(files), "Missing embedded guard/metadata assemblies")
        # FilesToBundle may include the customized intermediate PE. Never treat it as a manifest member.
        require(all(p["path"].casefold() == "opti.exe" for p in inputs.values()), "Unexpected omitted publish input")
        own = {p+".dll" for p in PROJECTS} | {"Opti.deps.json","Opti.runtimeconfig.json"}
        external = {m:row for m,row in member_rows.items() if m not in own}
        records, docs, matches=package_inventory(cache,packages,external)
        require(all(matches[m] for m in external), "Unattributed external FDD member")
        for m,row in external.items(): row["exactPackageMatches"]=matches[m]
        for m in own & files.keys(): member_rows[m]["sourceKind"]="Opti project or bundle metadata"
        for record in records:
            key=record["name"],record["version"]
            require(key not in package_records or record == package_records[key],"Variant package mismatch")
            package_records[key]=record
        for path,data in docs.items():
            require(path not in legal_docs or legal_docs[path] == data,"Conflicting variant legal text")
            legal_docs[path]=data
        variants[variant]={"artifact":name,"sha256":digest,"bytes":len(raw),"manifestMembers":member_rows,
                           "frameworks":config["runtimeOptions"]["frameworks"],"runtimePacksIncluded":False,
                           "legacyTraceEventIncluded":False,"host":host,"hostTextSha256":image["textSha256"],
                           "officialHostArchiveSha256":HOST_SHA,"packageIdentities":sorted(f"{a}/{b}" for a,b in packages)}
    require(variants["ordinary"]["packageIdentities"]==variants["dev"]["packageIdentities"], "Variants have different external package graph")
    for path,data in legal_docs.items():
        rel=C.safe_path(path); destination=evidence.joinpath(*rel.parts);destination.parent.mkdir(parents=True,exist_ok=True)
        require(not destination.exists(), "Duplicate legal evidence")
        destination.write_bytes(data)
    write(evidence/"fdd-inventory.json",{"status":"REVIEW_REQUIRED_NOT_RELEASE_APPROVAL","source":{"commit":commit,"tree":tree,"version":expected_version,"sdk":SDK},
           "runtimePrerequisite":{"name":"Microsoft .NET Desktop Runtime x64","requiredRunnerVersion":HOST_VERSION,"official":"https://dotnet.microsoft.com/en-us/download/dotnet/10.0"},
           "variants":variants,"packages":list(package_records.values()),"notes":"Package declarations and exact bytes are evidence, not concluded redistribution rights. No shipped shared runtime; host remains licensed. Review notices and native components separately."})


def finalize(root, expected_version=VERSION):
    checked_version(expected_version)
    evidence=root/"evidence"
    inv=C.json_read((evidence/"fdd-inventory.json").read_bytes()); sm=C.json_read((evidence/"smoke.json").read_bytes())
    commit=inv["source"]["commit"]
    require(inv["source"]["version"]==expected_version, "Expected exact FDD source version")
    for variant,name in VARIANTS.items():
        actual=sha(root/"binaries"/name,64*1024**2)
        metadata=C.json_read((evidence/f"metadata-{variant}.json").read_bytes())
        require(actual==inv["variants"][variant]["sha256"]==sm[variant+"Sha256"] and metadata["sourceRevisionId"]==commit
                and metadata["version"]==expected_version and metadata["variant"]==variant, "Metadata or smoke byte provenance differs")
        expected_flags = {"OptiSourceRevisionId":commit, "OptiDevBuild":"true" if variant=="dev" else "false",
                          "OptiLegacyDevRawExportEnabled":"false", "OptiLegacyEtwBlocked":"true",
                          "OptiExperimentalNativeControlCompiledIn":"true", "OptiIncludeExperimentalCapture":"true",
                          "OptiNativeCaptureAvailable":"false", "OptiPublicUpdateChannel":"false"}
        assemblies=metadata["assemblies"]
        require(set(assemblies)=={"Opti", "Opti.Workflow", "Opti.Measure", "Opti.AntiStutterCapture.Experimental"}
                and all(a.get("InformationalVersion")==expected_version+"+"+commit for a in assemblies.values())
                and all(assemblies["Opti"].get(k)==v for k,v in expected_flags.items())
                and assemblies["Opti.Workflow"].get("OptiIncludeExperimentalCapture")=="true"
                and assemblies["Opti.Workflow"].get("OptiPublicUpdateChannel")=="false", "Embedded metadata flags differ")
    require(all(sm[k] is True for k in ("ordinaryHiddenUiPassed","devHiddenUiPassed","devSyntheticReportPassed","ordinaryDevReportRefused","desktopRuntimeVerified"))
            and sm["nativeCaptureRan"] is False, "Missing isolated FDD acceptance evidence")
    files={p.relative_to(evidence).as_posix():sha(p) for p in sorted(evidence.rglob("*")) if p.is_file()}
    write(evidence/"candidate.json",{"status":evidence_status(expected_version),"source":inv["source"],"evidenceFiles":files,
         "artifacts":{v:inv["variants"][v]["sha256"] for v in VARIANTS},"signature":"unsigned","nativeAcceptance":"not-executed"})


def main():
    p=argparse.ArgumentParser(description=__doc__);sub=p.add_subparsers(dest="command",required=True)
    a=sub.add_parser("prepare")
    for n in ("root","nuget-cache","sdk-root"):a.add_argument("--"+n,type=Path,required=True)
    a.add_argument("--commit",required=True);a.add_argument("--tree",required=True)
    b=sub.add_parser("finalize");b.add_argument("--root",type=Path,required=True)
    args=p.parse_args()
    try:
        if args.command=="prepare":prepare(args.root,args.nuget_cache,args.sdk_root,args.commit,args.tree)
        else:finalize(args.root)
        return 0
    except (OSError,ValueError,TypeError,KeyError,IndexError,struct.error,zipfile.BadZipFile,C.ET.ParseError,C.zlib.error) as exc:
        print(f"FDD preview evidence failed ({type(exc).__name__}); no release is authorized.",file=sys.stderr)
        return 1

if __name__=="__main__":raise SystemExit(main())
