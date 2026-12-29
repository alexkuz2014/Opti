#!/usr/bin/env python3
"""Exact 2.3.0-preview PRIVATE FDD test artifacts only. No release, upload, approval or product execution."""
import argparse
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import shutil
import stat
import sys
import zipfile


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# Reuse only static inventory and exact notice functions. Never call the 2.2 distribution-policy,
# GitHub authorization, retention or promotion entry points, nor read either old approval manifest.
I = load("fdd_static", "preview-fdd-inventory.py")
N = load("fdd_notice_functions", "preview-fdd-release-gate.py")
C = I.C
require = I.require
VERSION = "2.3.0-preview"
PACKAGE = "Opti-2.3.0-preview-private-test-win-x64-fdd.zip"
STATUS = "PRIVATE_2_3_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL"
SCHEMA = "opti.fdd.private-test.2.3.v1"
RECEIPT = "private-test-receipt.json"
CHECKSUMS = "TEST-SHA256SUMS.txt"
NOTICE_FILES = {"LICENSES.zip", "NOTICE-MANIFEST.json", "THIRD-PARTY-NOTICES.md"}
TEST_DOCS = {"START-HERE.txt", "PRIVACY-NOTICE.txt", "TEST-NOTES.md"}
MAX_BINARY = 64 * 1024**2
MAX_FILE = 256 * 1024**2
MAX_EVIDENCE_FILES = 4096
SHA = re.compile(r"[0-9a-f]{64}\Z")
ID = re.compile(r"[1-9][0-9]{0,18}\Z")
COMMIT = re.compile(r"[0-9a-f]{40}\Z")
COMPONENT = re.compile(r"[A-Za-z0-9._+-]{1,160}\Z")


def ordinary(path, directory=False):
    info = path.lstat()
    require(not (stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400), "Linked/reparse evidence path")
    require(stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode), "Unexpected evidence object")
    return info


def sha(path, limit=MAX_FILE):
    info = ordinary(path)
    require(0 < info.st_size <= limit, "Missing/oversized evidence file")
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read_json(path):
    ordinary(path)
    require(0 < path.stat().st_size <= 16 * 1024**2, "Oversized JSON evidence")
    return C.json_read(path.read_bytes())


def safe_tree(root, exclude=()):
    ordinary(root, directory=True)
    out = {}
    seen=set(); folders=[root]
    while folders:
        # Inspect a directory before descending; do not recurse through links/reparse objects.
        for path in folders.pop().iterdir():
            name=path.relative_to(root).as_posix()
            C.safe_path(name)
            require(len(seen)<MAX_EVIDENCE_FILES and name.casefold() not in seen, "Oversized/colliding evidence tree")
            seen.add(name.casefold())
            info=path.lstat()
            if stat.S_ISDIR(info.st_mode):
                ordinary(path,directory=True)
                folders.append(path)
                continue
            ordinary(path)
            if name not in exclude: out[name]=sha(path)
    return out


def checked_private_version(expected_version):
    require(expected_version in (VERSION, I.PRIVATE_TEST_VERSION_235, I.PRIVATE_TEST_VERSION_235_FEEDBACK, I.PRIVATE_TEST_VERSION_24, I.PRIVATE_TEST_VERSION_24_FEEDBACK, I.PRIVATE_TEST_VERSION_24_BRAIN, I.PRIVATE_TEST_VERSION_24_DIAGNOSTICS), "Unexpected private test version")
    return expected_version


def source_identity(commit, tree, expected_version=VERSION):
    checked_private_version(expected_version)
    require(COMMIT.fullmatch(commit) and COMMIT.fullmatch(tree) and int(commit, 16) != 0 and int(tree, 16) != 0,
            "Exact source commit/tree required")
    return {"commit": commit, "tree": tree, "version": expected_version, "sdk": I.SDK}


def ci_identity(run, attempt):
    require(ID.fullmatch(run) and ID.fullmatch(attempt), "Exact CI run/attempt required")
    return {"runId": run, "runAttempt": attempt, "repositoryId":"1449877776", "prNumber":14,
            "headRef":"dots/opti-2.3.0-engineering-20261228", "baseRef":"main"}


def verify_dev_report(path, commit, expected_version=VERSION):
    checked_private_version(expected_version)
    require(COMMIT.fullmatch(commit) and int(commit,16)!=0, "Invalid source identity")
    require(0 < ordinary(path).st_size <= 64 * 1024, "Missing/oversized startup report")
    value = read_json(path)
    absent = {"hardware", "collectorStatus", "diagnostics", "measurements", "actions", "syntheticDemo", "systemObservation", "analysisCollectedAtUtc"}
    # Preview.4's portable DEV starts with both sensitive aggregate sections explicitly off.
    # Existing immutable versions still require their original broad selection.
    startup_sections = ('hardware, collectorStatus, diagnostics, measurements, actions, syntheticDemo, systemObservation, monitoring, reliabilityEvidence, browserMemory, adaptive, workloadResources, uiIssues, resumeTasks, gpuResources' if expected_version == I.PRIVATE_TEST_VERSION_24_DIAGNOSTICS else "all")
    require(set(value) == absent | {"schema", "createdAtUtc", "stage", "build", "includedSections"}
            and all(value[key] is None for key in absent) and value["schema"] == "opti.dev.share.v1"
            and value["stage"] == "startup" and value["includedSections"] == startup_sections, "Startup report not strictly bounded synthetic shape")
    created = datetime.fromisoformat(value["createdAtUtc"].replace("Z", "+00:00"))
    require(created.utcoffset() == timezone.utc.utcoffset(created) and 2000 <= created.year <= 2100, "Report UTC timestamp required")
    require(value["build"] == {"appVersion": expected_version, "sourceRevisionId": commit, "devBuild": True,
            "legacyDevRawExportEnabled": False, "legacyEtwBlocked": True, "experimentalNativeControlCompiledIn": True,
            "includeExperimentalCapture": True, "nativeCaptureAvailable": False, "publicUpdateChannel": False}, "DEV startup metadata mismatch")


def metadata_flags(commit, variant):
    return {"OptiSourceRevisionId":commit, "OptiDevBuild":"true" if variant=="dev" else "false",
            "OptiLegacyDevRawExportEnabled":"false", "OptiLegacyEtwBlocked":"true",
            "OptiExperimentalNativeControlCompiledIn":"true", "OptiIncludeExperimentalCapture":"true",
            "OptiNativeCaptureAvailable":"false", "OptiPublicUpdateChannel":"false"}


def require_origin(origin):
    require(set(origin) == {"root", "relativePath"} and origin["root"] in {"source", "nuget", "sdk"}, "Unexpected input origin")
    C.safe_path(origin["relativePath"])


def verify_evidence(evidence, commit, tree, expected_version=VERSION):
    expected_source = source_identity(commit,tree,expected_version)
    candidate = read_json(evidence/"candidate.json")
    require(set(candidate)=={"status","source","evidenceFiles","artifacts","signature","nativeAcceptance"}
            and candidate["status"]==I.evidence_status(expected_version) and candidate["source"]==expected_source
            and candidate["signature"]=="unsigned" and candidate["nativeAcceptance"]=="not-executed", "Wrong private 2.3 candidate, version or claims")
    artifacts=candidate["artifacts"]
    require(set(artifacts)==set(I.VARIANTS) and all(SHA.fullmatch(h) for h in artifacts.values()), "Wrong variant hashes")
    require(candidate["evidenceFiles"]==safe_tree(evidence,{"candidate.json"}), "Static evidence file/hash mismatch")
    inventory=read_json(evidence/"fdd-inventory.json")
    require(inventory["status"]=="REVIEW_REQUIRED_NOT_RELEASE_APPROVAL" and inventory["source"]==expected_source
            and inventory["runtimePrerequisite"]==N.PREREQUISITE and set(inventory["variants"])==set(I.VARIANTS), "Wrong framework-dependent inventory")
    packages=inventory["packages"]
    require(isinstance(packages,list) and 0<len(packages)<=128, "Invalid exact package inventory")
    identities,purls,legal_paths=set(),set(),set()
    for p in packages:
        name,version=p["name"],p["version"]
        identity=f"{name}/{version}"
        purl=f"pkg:nuget/{name.lower()}@{version}"
        lower=name.casefold()
        require(COMPONENT.fullmatch(name) and COMPONENT.fullmatch(version) and name not in {".",".."} and version not in {".",".."}
                and identity not in identities and purl not in purls and p["purl"]==purl and SHA.fullmatch(p["nupkgSha256"])
                and p["legalReview"]=="required" and p["licenseDeclaration"]["type"]=="expression"
                and p["licenseDeclaration"]["value"] in {"MIT","Apache-2.0"}, "Unexpected package identity/license")
        require(lower not in I.FORBIDDEN_PACKAGES and not lower.startswith(("runtimepack.","microsoft.netcore.app.runtime.","microsoft.windowsdesktop.app.runtime.","microsoft.aspnetcore.app.runtime.")), "Excluded package")
        identities.add(identity);purls.add(purl)
        for doc in p["documents"]:
            name_in=doc["path"]; C.safe_path(name_in)
            require(name_in.startswith(f"notices/{name.lower()}/{version}/") and name_in.casefold() not in {n.casefold() for n in legal_paths}
                    and SHA.fullmatch(doc["sha256"]) and candidate["evidenceFiles"].get(name_in)==doc["sha256"], "Package original legal-text byte mismatch")
            legal_paths.add(name_in)
    host_id=f"{I.HOST_NAME}/{I.HOST_VERSION}"
    host=[p for p in packages if p["purl"]==f"pkg:nuget/{I.HOST_NAME.lower()}@{I.HOST_VERSION}"]
    require(len(host)==1 and host[0]["nupkgSha256"]==I.HOST_SHA and host[0]["licenseDeclaration"]=={"type":"expression","value":"MIT"}
            and {Path(d["path"]).name.casefold() for d in host[0]["documents"]}=={"license.txt","third-party-notices.txt"}, "Official host archive/legal texts required")
    feedback_proof = {"workload-native-proof.json"} if expected_version in (I.PRIVATE_TEST_VERSION_235_FEEDBACK, I.PRIVATE_TEST_VERSION_24, I.PRIVATE_TEST_VERSION_24_FEEDBACK, I.PRIVATE_TEST_VERSION_24_BRAIN, I.PRIVATE_TEST_VERSION_24_DIAGNOSTICS) else set()
    require(set(candidate["evidenceFiles"])==legal_paths|{"fdd-inventory.json","metadata-ordinary.json","metadata-dev.json","smoke.json"}|feedback_proof, "Unexpected evidence (no reports/logs/profile data)")
    smoke=read_json(evidence/"smoke.json")
    flags={"ordinaryHiddenUiPassed","devHiddenUiPassed","desktopRuntimeVerified","devSyntheticReportPassed","ordinaryDevReportRefused"}
    require(set(smoke)==flags|{"ordinarySha256","devSha256","nativeCaptureRan"} and all(smoke[k] is True for k in flags)
            and smoke["nativeCaptureRan"] is False, "Missing actual isolated hidden smoke evidence")
    frameworks=[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]
    project_members={name+".dll" for name in I.PROJECTS}|{"Opti.deps.json","Opti.runtimeconfig.json"}
    other_banned={"microsoft.diasymreader.native.x86.dll","microsoft.diasymreader.native.arm.dll","microsoft.diasymreader.native.arm64.dll"}
    for v,name in I.VARIANTS.items():
        row=inventory["variants"][v]
        require(row["artifact"]==name and row["sha256"]==artifacts[v]==smoke[v+"Sha256"] and 0<row["bytes"]<=MAX_BINARY
                and row["officialHostArchiveSha256"]==I.HOST_SHA and row["host"]["sha256"]==I.APPHOST_SHA
                and SHA.fullmatch(row["hostTextSha256"]) and row["runtimePacksIncluded"] is False and row["legacyTraceEventIncluded"] is False
                and row["frameworks"]==frameworks and set(row["packageIdentities"])|{host_id}==identities
                and len(row["packageIdentities"])==len(set(row["packageIdentities"])), "Wrong exact variant/member/host flags")
        require_origin(row["host"]["source"])
        members=row["manifestMembers"]
        require(I.MANAGED.issubset(members) and 0<len(members)<=4096, "Missing/oversized member graph")
        seen=set()
        for path,member in members.items():
            C.safe_path(path)
            require(path.casefold() not in seen and path.split("/")[-1].casefold() not in I.FORBIDDEN_LEAVES|other_banned
                    and SHA.fullmatch(member["sha256"]) and 0<member["bytes"]<=MAX_BINARY, "Excluded/invalid member")
            seen.add(path.casefold()); require_origin(member["input"])
            if path in project_members:
                require(member.get("sourceKind")=="Opti project or bundle metadata", "Missing own project mapping")
            else:
                matches=member.get("exactPackageMatches",[])
                require(isinstance(matches,list) and 0<len(matches)<=128 and all(x["package"] in identities for x in matches), "Unattributed external member")
                for match in matches:C.safe_path(match["archivePath"])
        metadata=read_json(evidence/f"metadata-{v}.json")
        assemblies=metadata["assemblies"]
        require(metadata["variant"]==v and metadata["version"]==expected_version and metadata["sourceRevisionId"]==commit
                and set(assemblies)=={"Opti","Opti.Workflow","Opti.Measure","Opti.AntiStutterCapture.Experimental"}
                and all(a.get("InformationalVersion")==expected_version+"+"+commit for a in assemblies.values())
                and all(assemblies["Opti"].get(k)==value for k,value in metadata_flags(commit,v).items())
                and assemblies["Opti.Workflow"].get("OptiIncludeExperimentalCapture")=="true"
                and assemblies["Opti.Workflow"].get("OptiPublicUpdateChannel")=="false", "Wrong exact embedded version or guards")
    require(inventory["variants"]["ordinary"]["packageIdentities"]==inventory["variants"]["dev"]["packageIdentities"], "Ordinary/DEV external package graph differs")
    return candidate,inventory


def notice_materials(source,selected,inventory,create=False):
    if create:N.compose_selected_notices(source,inventory,selected)
    require(set(safe_tree(selected))==NOTICE_FILES, "Unexpected notice companion files")
    files={name:selected/name for name in NOTICE_FILES}
    manifest=read_json(files["NOTICE-MANIFEST.json"])
    license_texts={}
    for package in manifest["packages"]:
        rows=[d for d in package["documents"] if d["role"]=="license"]
        require(len(rows)==1,"Full exact package license missing/ambiguous")
        license_texts[f"pkg:nuget/{package['name'].lower()}@{package['version']}"]={k:rows[0][k] for k in ("path","sha256")}
    # This proves the existing notice atlas still maps exact archives and external members. It is not a rights approval.
    hashes=N.validate_notice_materials(files,inventory["packages"],inventory,license_texts,source)
    return files,hashes


def test_docs(source, expected_version=VERSION):
    checked_private_version(expected_version)
    require(set(safe_tree(source))==TEST_DOCS, "Unexpected/missing version-specific test documents")
    result={name:source/name for name in TEST_DOCS}
    for file in result.values():
        require(0<ordinary(file).st_size<=64*1024,"Invalid test note size")
        raw=file.read_bytes();N.G.text_document(raw)
        require(re.search(rb"(?<![A-Za-z0-9.])" + re.escape(expected_version.encode()) + rb"(?![A-Za-z0-9]|\.[0-9])",raw) is not None and b"2.2.0-preview" not in raw
                and (expected_version==VERSION or VERSION.encode() not in raw),"Wrong test-document version")
    return result


def checksum_manifest(hashes):
    return "".join(f"{h}  {name}\n" for name,h in sorted(hashes.items())).encode("utf-8")


def digest(data):return hashlib.sha256(data).hexdigest()


def package_payload(candidate,docs,notices,texts):
    payload={name:candidate["artifacts"][v] for v,name in I.VARIANTS.items()}
    payload.update({name:sha(path) for name,path in docs.items()})
    payload.update({name:sha(path) for name,path in notices.items() if name!="LICENSES.zip"})
    payload.update(texts)
    payload["SHA256SUMS.txt"]=digest(checksum_manifest(payload))
    return payload


def verify_zip(path,payload):
    sha(path)
    with zipfile.ZipFile(path) as z:
        entries=z.infolist()
        require(len(entries)==len(payload) and set(payload)=={i.filename for i in entries} and len({i.filename.casefold() for i in entries})==len(entries), "Unexpected/duplicate test ZIP members")
        for i in entries:
            C.safe_path(i.filename)
            require(not i.is_dir() and 0<i.file_size<=MAX_BINARY and (i.external_attr>>16)&0xf000!=0xa000, "Unsafe test ZIP member")
            with z.open(i) as stream: actual=hashlib.file_digest(stream,"sha256").hexdigest()
            require(actual==payload[i.filename],"Test ZIP member bytes differ")


def write_zip(stage,path,candidate,docs,notices,texts,payload):
    with zipfile.ZipFile(path,"x",compression=zipfile.ZIP_DEFLATED,compresslevel=1) as z:
        def add_bytes(name,data):
            require(digest(data)==payload[name],"Changed test payload input")
            entry=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0));entry.create_system=3;entry.external_attr=0o100644<<16
            z.writestr(entry,data,compress_type=zipfile.ZIP_DEFLATED,compresslevel=1)
        for v,name in I.VARIANTS.items():
            source=stage/"binaries"/name; require(sha(source,MAX_BINARY)==candidate["artifacts"][v],"Staged binary differs from smoke bytes")
            add_bytes(name,source.read_bytes())
        for name,file in sorted(docs.items()):add_bytes(name,file.read_bytes())
        for name,file in sorted(notices.items()):
            if name!="LICENSES.zip":add_bytes(name,file.read_bytes())
        with zipfile.ZipFile(notices["LICENSES.zip"]) as licenses:
            for name in sorted(texts):add_bytes(name,licenses.read(name))
        add_bytes("SHA256SUMS.txt",checksum_manifest({n:h for n,h in payload.items() if n!="SHA256SUMS.txt"}))
    verify_zip(path,payload)


def receipt(candidate,evidence,package,payload,run,attempt):
    return {"schema":SCHEMA,"status":STATUS,"source":candidate["source"],"ci":ci_identity(run,attempt),
            "signature":"unsigned","nativeAcceptance":"not-executed","rightsReview":"required-separate-current-candidate-review",
            "candidateSha256":sha(evidence/"candidate.json"),"packageName":PACKAGE,"packageSha256":sha(package),
            "artifacts":candidate["artifacts"],"payloadSha256":payload}


def verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt):
    ordinary(out,directory=True)
    require({p.name for p in out.iterdir()}=={PACKAGE,RECEIPT,CHECKSUMS,"evidence","notice-materials"},"Unexpected test retention content")
    evidence=out/"evidence"
    candidate,inventory=verify_evidence(evidence,commit,tree)
    notices,texts=notice_materials(notice_source,out/"notice-materials",inventory)
    docs=test_docs(material_source)
    payload=package_payload(candidate,docs,notices,texts)
    package=out/PACKAGE
    verify_zip(package,payload)
    require(read_json(out/RECEIPT)==receipt(candidate,evidence,package,payload,run,attempt), "Private test receipt differs")
    ordinary(out/CHECKSUMS)
    require(0<(out/CHECKSUMS).stat().st_size<=1024*1024 and (out/CHECKSUMS).read_bytes()==checksum_manifest(safe_tree(out,{CHECKSUMS})), "Private test checksums differ")


def finalize_and_pack(stage,notice_source,material_source,commit,tree,run,attempt):
    expected=source_identity(commit,tree);ci_identity(run,attempt)
    require(read_json(stage/"evidence"/"fdd-inventory.json")["source"]==expected,"Wrong source before finalizing")
    I.finalize(stage,expected_version=VERSION)
    evidence=stage/"evidence"
    candidate,inventory=verify_evidence(evidence,commit,tree)
    for v,name in I.VARIANTS.items():
        require(sha(stage/"binaries"/name,MAX_BINARY)==candidate["artifacts"][v]
                and (stage/"binaries"/name).stat().st_size==inventory["variants"][v]["bytes"],"Staged executable changed")
    docs=test_docs(material_source)
    selected=stage/"selected-private-notices"
    notices,texts=notice_materials(notice_source,selected,inventory,create=True)
    out=stage/"test-artifacts"
    require(not out.exists(),"Private test output already exists")
    out.mkdir()
    payload=package_payload(candidate,docs,notices,texts)
    write_zip(stage,out/PACKAGE,candidate,docs,notices,texts,payload)
    shutil.copytree(evidence,out/"evidence")
    shutil.copytree(selected,out/"notice-materials")
    I.write(out/RECEIPT,receipt(candidate,out/"evidence",out/PACKAGE,payload,run,attempt))
    (out/CHECKSUMS).write_bytes(checksum_manifest(safe_tree(out)))
    verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt)


def main():
    p=argparse.ArgumentParser(description=__doc__);sub=p.add_subparsers(dest="command",required=True)
    prep=sub.add_parser("prepare")
    for name in ("root","nuget-cache","sdk-root"):prep.add_argument("--"+name,type=Path,required=True)
    for name in ("commit","tree"):prep.add_argument("--"+name,required=True)
    verify_dev=sub.add_parser("verify-dev-report");verify_dev.add_argument("--report",type=Path,required=True);verify_dev.add_argument("--commit",required=True)
    for command in ("finalize-and-pack","verify"):
        a=sub.add_parser(command)
        for name in ("root","notice-source","material-source"):a.add_argument("--"+name,type=Path,required=True)
        for name in ("commit","tree","ci-run","ci-attempt"):a.add_argument("--"+name,required=True)
    args=p.parse_args()
    try:
        if args.command=="prepare":
            source_identity(args.commit,args.tree);I.prepare(args.root,args.nuget_cache,args.sdk_root,args.commit,args.tree,expected_version=VERSION)
        elif args.command=="verify-dev-report":verify_dev_report(args.report,args.commit)
        elif args.command=="finalize-and-pack":finalize_and_pack(args.root,args.notice_source,args.material_source,args.commit,args.tree,args.ci_run,args.ci_attempt)
        else:verify_test_artifacts(args.root,args.notice_source,args.material_source,args.commit,args.tree,args.ci_run,args.ci_attempt)
        return 0
    except (OSError,ValueError,TypeError,KeyError,IndexError,RuntimeError,zipfile.BadZipFile,C.ET.ParseError,C.struct.error,C.zlib.error) as exc:
        print(f"Private 2.3 preview evidence failed ({type(exc).__name__}); no test retention or release is authorized.",file=sys.stderr)
        return 1


if __name__=="__main__":raise SystemExit(main())
