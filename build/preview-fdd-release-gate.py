#!/usr/bin/env python3
"""Separate, exact-byte FDD preview promotion. No rebuild, network, or legal approval here."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sys
import zipfile

_spec = importlib.util.spec_from_file_location("scd_common", Path(__file__).with_name("preview-release-gate.py"))
G = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(G)
require, sha, json_read, relative, references = G.require, G.sha, G.json_read, G.relative, G.references
VERSION = "2.2.0-preview"
VARIANTS = {"ordinary": "Opti.exe", "dev": "Opti.Dev.exe"}
LEGAL = {"LICENSES.zip", "NOTICE-MANIFEST.json", "THIRD-PARTY-NOTICES.md", "PRIVACY-NOTICE.txt", "RELEASE-NOTES.md"}
PACKAGE = "Opti-2.2.0-preview-win-x64-desktop-runtime.zip"
PACKAGES = {PACKAGE: ("ordinary","dev"),
            "Opti-2.2.0-preview-ordinary-win-x64.zip": ("ordinary",),
            "Opti-2.2.0-preview-dev-win-x64.zip": ("dev",)}
# Every binary-containing public artifact carries the whole notice tree; raw EXE downloads cannot guarantee receipt.
COMPANIONS = LEGAL | {"SHA256SUMS.txt"}
PUBLIC_ASSETS = set(PACKAGES) | COMPANIONS | {"ZIP-SHA256SUMS.txt", "RELEASE-SHA256SUMS.txt"}
SOURCE_STATUS = "PRIVATE_EVIDENCE_ONLY_RIGHTS_REVIEW_REQUIRED"
PREREQUISITE = {"name": "Microsoft .NET Desktop Runtime x64", "requiredRunnerVersion": "10.0.16",
                "official": "https://dotnet.microsoft.com/en-us/download/dotnet/10.0"}
HOST_SHA = "d62e00bbc67dcf36519f938fc36cda246da8db8c06ac9df98f31bac9b3206555"
ID = re.compile(r"[1-9][0-9]{0,18}\Z")
START_HERE = (
    "Opti 2.2.0-preview — Windows x64, framework-dependent, unsigned.\n\n"
    "This archive does NOT include the .NET runtime. Install the current supported\n"
    "Microsoft .NET 10 Desktop Runtime for Windows x64 (10.0.16 or later .NET 10 patch recommended),\n"
    "on a Windows version supported by Microsoft and Opti. Download from the official Microsoft page:\n"
    "https://dotnet.microsoft.com/en-us/download/dotnet/10.0\n"
    "Install independently; Opti does not download or install the runtime here. The CI runner\n"
    "has Desktop and base runtime 10.0.16 installed; normal .NET patch selection may roll forward.\n"
    "Unzip all files together. Opti.exe is ordinary; Opti.Dev.exe optionally writes limited local\n"
    "reports. Native experimental capture is unavailable; no physical FPS or driver claim.\n"
    "Keep the included notices and read RELEASE-NOTES.md and PRIVACY-NOTICE.txt.\n"
)


def write_json(path, value):
    path.write_text(json.dumps(value, sort_keys=True, indent=2) + "\n", encoding="utf-8")


def valid_ci(ci):
    require(set(ci) == {"runId", "runAttempt", "artifactId", "artifactDigest"}
            and all(isinstance(ci[k], str) and ID.fullmatch(ci[k]) for k in ("runId", "runAttempt", "artifactId"))
            and isinstance(ci["artifactDigest"], str) and re.fullmatch(r"sha256:[0-9a-f]{64}", ci["artifactDigest"]),
            "Missing exact successful CI artifact identity")


def validate_ci_receipt(policy, commit, ci_run, repository, receipt):
    # Receipt is supplied by the trusted control workflow's authenticated, read-only REST calls.
    # This pure validation can be exercised without a real GitHub run or credentials.
    p = json_read(policy)
    require(p.get("schema") == 2 and p.get("status") == "APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION" and p["source"]["commit"] == commit
            and G.C.fullmatch(commit) and ID.fullmatch(ci_run), "Wrong trusted CI review")
    ci = p["ci"]
    valid_ci(ci)
    run, jobs, artifact = receipt["run"], receipt["jobs"], receipt["artifact"]
    require(ci["runId"] == ci_run == str(run["id"]) and ci["runAttempt"] == str(run["run_attempt"])
            and run["event"] == "pull_request" and re.fullmatch(r"\.github/workflows/ci\.yml(?:@.*)?", run["path"])
            and run["head_sha"] == commit and run["head_repository"]["full_name"].casefold() == repository.casefold()
            and run["status"] == "completed" and run["conclusion"] == "success", "Exact same-repository CI is not green")
    require(jobs["total_count"] == len(jobs["jobs"]), "Incomplete CI jobs result")
    for name in ("test", "preview-evidence", "preview-framework-dependent-evidence"):
        matches = [j for j in jobs["jobs"] if j["name"] == name]
        require(len(matches) == 1 and matches[0]["status"] == "completed" and matches[0]["conclusion"] == "success",
                "Required exact CI job is not green")
    require(str(artifact["id"]) == ci["artifactId"] and str(artifact["workflow_run"]["id"]) == ci_run
            and artifact["name"] == f"opti-preview-fdd-evidence-{commit}" and artifact["expired"] is False
            and artifact["digest"] == ci["artifactDigest"], "Immutable reviewed CI evidence artifact differs")
    return ci["artifactId"]


def validate_evidence(evidence, expected_commit):
    candidate = json_read(evidence / "candidate.json")
    require(candidate.get("status") == SOURCE_STATUS and candidate.get("signature") == "unsigned"
            and candidate.get("nativeAcceptance") == "not-executed", "Unexpected FDD claims")
    source = candidate["source"]
    require(set(source) == {"commit", "tree", "version", "sdk"}
            and source["commit"] == expected_commit and G.C.fullmatch(source["commit"]) and G.C.fullmatch(source["tree"])
            and source["version"] == VERSION and source["sdk"] == "10.0.405", "Wrong exact FDD source")
    artifacts = candidate["artifacts"]
    require(set(artifacts) == set(VARIANTS) and all(G.H.fullmatch(h) for h in artifacts.values()), "Missing exact FDD hashes")
    declared = candidate["evidenceFiles"]
    seen = {p.relative_to(evidence).as_posix() for p in evidence.rglob("*") if p.is_file()} - {"candidate.json"}
    require(set(declared) == seen and all(G.H.fullmatch(h) and sha(relative(evidence, n)) == h for n,h in declared.items()),
            "FDD evidence bytes differ")

    inv = json_read(evidence / "fdd-inventory.json")
    require(inv["status"] == "REVIEW_REQUIRED_NOT_RELEASE_APPROVAL" and inv["source"] == source
            and inv["runtimePrerequisite"] == PREREQUISITE and set(inv["variants"]) == set(VARIANTS),
            "Wrong framework-dependent inventory")
    # Keep the original exact documents identified in the static package inventory byte-for-byte.
    packages = inv["packages"]
    require(isinstance(packages, list) and packages, "No package review evidence")
    purls, identities, expected_docs = set(), set(), {}
    for p in packages:
        require(re.fullmatch(r"[A-Za-z0-9._+-]{1,160}", p["name"]) and re.fullmatch(r"[A-Za-z0-9._+-]{1,80}", p["version"])
                and p["purl"] == f"pkg:nuget/{p['name'].lower()}@{p['version']}" and p["purl"] not in purls
                and G.H.fullmatch(p["nupkgSha256"]) and p.get("legalReview") == "required", "Unexpected package provenance")
        purls.add(p["purl"]); identities.add(p["name"] + "/" + p["version"])
        require(p["licenseDeclaration"]["type"] == "expression"
                and p["licenseDeclaration"]["value"] in ("MIT", "Apache-2.0"), "Unreviewed license family")
        for d in p["documents"]:
            path = d["path"]
            require(path.startswith(f"notices/{p['name'].lower()}/{p['version']}/") and path.casefold() not in expected_docs
                    and G.H.fullmatch(d["sha256"]) and declared.get(path) == d["sha256"], "Packaged legal text evidence differs")
            expected_docs[path.casefold()] = d["sha256"]
    host_id = "Microsoft.NETCore.App.Host.win-x64/10.0.16"
    host = [p for p in packages if p["name"] + "/" + p["version"] == host_id]
    require(len(host) == 1 and host[0]["nupkgSha256"] == HOST_SHA
            and host[0]["licenseDeclaration"]["value"] == "MIT"
            and {Path(d["path"]).name.casefold() for d in host[0]["documents"]} == {"license.txt", "third-party-notices.txt"},
            "Official host archive and notices are required")
    require(set(declared) == {"fdd-inventory.json","metadata-ordinary.json","metadata-dev.json","smoke.json"} |
            {d["path"] for p in packages for d in p["documents"]}, "Unexpected evidence file")
    excluded = {"microsoft.diagnostics.tracing.traceevent", "microsoft.diagnostics.netcore.client"}
    banned = {"dia2lib.dll","tracereloggerlib.dll","microsoft.diagnostics.tracing.traceevent.dll",
              "microsoft.diagnostics.fastserialization.dll","kerneltracecontrol.dll","kerneltracecontrol.win61.dll",
              "msdia140.dll","coreclr.dll","presentationnative_cor3.dll","vcruntime140_cor3.dll","wpfgfx_cor3.dll",
              "d3dcompiler_47_cor3.dll","microsoft.diasymreader.native.amd64.dll","microsoft.diasymreader.native.x86.dll",
              "microsoft.diasymreader.native.arm.dll","microsoft.diasymreader.native.arm64.dll"}
    require(not any(p["name"].casefold() in excluded or ".runtime.win-" in p["name"].casefold() for p in packages),
            "Excluded runtime/legacy ETW packages")
    smoke = json_read(evidence / "smoke.json")
    require(all(smoke[k] is True for k in ("ordinaryHiddenUiPassed","devHiddenUiPassed","desktopRuntimeVerified",
                "devSyntheticReportPassed","ordinaryDevReportRefused")) and smoke["nativeCaptureRan"] is False,
            "Missing Windows FDD hidden smoke")
    for v, filename in VARIANTS.items():
        row = inv["variants"][v]
        require(row["artifact"] == filename and row["sha256"] == artifacts[v] == smoke[v+"Sha256"]
                and row["officialHostArchiveSha256"] == HOST_SHA and row["runtimePacksIncluded"] is False
                and row["legacyTraceEventIncluded"] is False and set(row["packageIdentities"]) | {host_id} == identities
                and len(row["packageIdentities"]) == len(set(row["packageIdentities"]))
                and row["frameworks"] == [{"name":"Microsoft.NETCore.App","version":"10.0.0"},
                                          {"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}],
                "FDD runtime/identity/byte evidence differs")
        members = row["manifestMembers"]
        require(members and not any(m.replace("\\","/").split("/")[-1].casefold() in banned for m in members),
                "Excluded special runtime/legacy ETW members")
        for member in members.values():
            require(G.H.fullmatch(member["sha256"]) and member["bytes"] > 0
                    and (member.get("sourceKind") == "Opti project or bundle metadata" or
                         (member.get("exactPackageMatches") and
                          all(x["package"] in identities for x in member["exactPackageMatches"]))),
                    "Unattributed FDD member")
        md = json_read(evidence / f"metadata-{v}.json")
        flags = {"OptiSourceRevisionId": expected_commit, "OptiDevBuild": "true" if v == "dev" else "false",
                 "OptiLegacyDevRawExportEnabled": "false", "OptiLegacyEtwBlocked": "true",
                 "OptiExperimentalNativeControlCompiledIn": "true", "OptiIncludeExperimentalCapture": "true",
                 "OptiNativeCaptureAvailable": "false", "OptiPublicUpdateChannel": "false"}
        assembly = md["assemblies"]
        require(md["variant"] == v and md["version"] == VERSION and md["sourceRevisionId"] == expected_commit
                and set(assembly) == {"Opti","Opti.Workflow","Opti.Measure","Opti.AntiStutterCapture.Experimental"}
                and all(a["InformationalVersion"] == VERSION+"+"+expected_commit for a in assembly.values())
                and all(assembly["Opti"].get(k) == val for k,val in flags.items())
                and assembly["Opti.Workflow"]["OptiIncludeExperimentalCapture"] == "true"
                and assembly["Opti.Workflow"]["OptiPublicUpdateChannel"] == "false",
                "Unexpected FDD assembly metadata")
    return candidate, packages, expected_docs


def archive_texts(path):
    result, seen = {}, set()
    with zipfile.ZipFile(path) as z:
        for i in z.infolist():
            if i.is_dir():
                continue
            name = i.filename
            require(name.startswith("licenses/") and len(result) < 1024
                    and all(re.fullmatch(r"[A-Za-z0-9._ +()-]+", p) and p not in (".","..") for p in name.split("/"))
                    and name.casefold() not in seen and 0 < i.file_size <= 2*1024**2
                    and (i.external_attr >> 16) & 0xF000 != 0xA000 and Path(name).suffix.lower() in ("",".txt",".md",".rst",".html",".htm",".nuspec"),
                    "Unsafe legal archive entry")
            data = z.read(i)
            G.text_document(data)
            seen.add(name.casefold())
            result[name] = hashlib.sha256(data).hexdigest()
    return result


def verify_notice_source(source, manifest):
    expected=manifest["documents"]
    actual={p.relative_to(source).as_posix():sha(p) for p in (source/"licenses").rglob("*") if p.is_file()}
    require(set(actual)==set(expected) and all(actual[n]==row["sha256"] and relative(source,n).stat().st_size==row["bytes"]
                                               for n,row in expected.items()), "Committed notice material differs from manifest")
    return actual


def write_notice_archive(source,destination,hashes):
    require(not destination.exists(), "Notice output already exists")
    with zipfile.ZipFile(destination,"x",compression=zipfile.ZIP_STORED) as z:
        for name in sorted(hashes):
            entry=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0))
            entry.create_system=3;entry.external_attr=0o100644<<16
            data=relative(source,name).read_bytes()
            require(digest_bytes(data)==hashes[name],"Notice text changed while composing")
            z.writestr(entry,data,compress_type=zipfile.ZIP_STORED)
    require(archive_texts(destination)==hashes, "Composed notices differ")
    return hashes


def compose_notices(source,destination):
    # Deterministic stored ZIP with fixed timestamps/permissions, generated from committed text only.
    manifest=json_read(source/"NOTICE-MANIFEST.json")
    return write_notice_archive(source,destination,verify_notice_source(source,manifest))


def select_notice_source(source,inventory):
    # The only audited platform packaging delta is the optional EventLog auxiliary assembly:
    # Linux cross-publish includes it, the real Windows FDD publish does not. Any other difference
    # requires newly reviewed notice material. Never omit still-referenced shared upstream documents.
    path=source/"NOTICE-MANIFEST.json"
    manifest=json_read(path)
    original=verify_notice_source(source,manifest)
    full={(p["name"],p["version"]) for p in manifest["packages"]}
    actual={(p["name"],p["version"]) for p in inventory["packages"]}
    optional=("System.Diagnostics.EventLog","10.0.0")
    require(actual==full or (full-actual=={optional} and not actual-full),
            "Unknown package graph; fresh notice review needed")
    markdown=(source/"THIRD-PARTY-NOTICES.md").read_bytes()
    if actual==full:
        return manifest,path.read_bytes(),markdown,original
    require(all(not any(m.replace("\\","/").split("/")[-1].casefold()=="system.diagnostics.eventlog.messages.dll" for m in v["manifestMembers"])
                for v in inventory["variants"].values()),
            "EventLog payload cannot be omitted from notices")
    selected=dict(manifest)
    selected["packages"]=[p for p in manifest["packages"] if (p["name"],p["version"]) in actual]
    keep={d["path"] for p in selected["packages"] for d in p["documents"]}
    selected["documents"]={n:row for n,row in manifest["documents"].items() if n in keep}
    # This one known descriptive line is removed; third-party legal texts are never rewritten.
    lines=markdown.splitlines(keepends=True)
    prefix=b"| [System.Diagnostics.EventLog]("
    require(sum(line.startswith(prefix) for line in lines)==1,"EventLog notice row missing/ambiguous")
    markdown=b"".join(line for line in lines if not line.startswith(prefix))
    data=(json.dumps(selected,ensure_ascii=False,sort_keys=True,indent=2)+"\n").encode("utf-8")
    return selected,data,markdown,{n:original[n] for n in keep}


def compose_selected_notices(source,inventory,destination):
    selected,manifest,markdown,hashes=select_notice_source(source,inventory)
    require(not destination.exists(),"Selected notice output exists")
    destination.mkdir()
    (destination/"NOTICE-MANIFEST.json").write_bytes(manifest)
    (destination/"THIRD-PARTY-NOTICES.md").write_bytes(markdown)
    write_notice_archive(source,destination/"LICENSES.zip",hashes)
    return hashes


def validate_notice_materials(legal, packages, inventory, license_texts, source=None):
    # The reviewed atlas can share an exact same upstream license across packages. Preserve original
    # documented paths/bytes rather than inventing per-package copies or rewriting relative Markdown links.
    manifest=json_read(legal["NOTICE-MANIFEST.json"])
    actual=archive_texts(legal["LICENSES.zip"])
    require(manifest["schema"]=="opti.fdd.notices.v1" and manifest["distribution"]=="Opti framework-dependent Windows x64"
            and all(manifest["frameworks"]==row["frameworks"] for row in inventory["variants"].values()),
            "Wrong notice distribution identity")
    docs=manifest["documents"]
    if source is not None:
        selected,manifest_bytes,markdown_bytes,selected_hashes=select_notice_source(source,inventory)
        require(manifest==selected and legal["NOTICE-MANIFEST.json"].read_bytes()==manifest_bytes
                and legal["THIRD-PARTY-NOTICES.md"].read_bytes()==markdown_bytes and actual==selected_hashes,
                "Notice selection differs from exact committed source")
    require(set(actual)==set(docs) and all(actual[n]==row["sha256"] and G.H.fullmatch(row["sha256"])
                                          for n,row in docs.items()), "Notice manifest/ZIP bytes differ")
    indexed={ (p["name"], p["version"]):p for p in manifest["packages"] }
    require(len(indexed)==len(manifest["packages"]) and set(indexed)=={(p["name"],p["version"]) for p in packages}
            and set(license_texts)=={p["purl"] for p in packages}, "Notice package coverage differs")
    referenced=set()
    for package in packages:
        key=package["name"],package["version"]; name,version=key
        row=indexed[key]
        require(row["packageArchiveSha256"]==package["nupkgSha256"] and row["license"]==package["licenseDeclaration"]["value"]
                and (not package.get("repositoryCommit") or row.get("sourceRevision")==package["repositoryCommit"]),
                "Notice package source/version/license identity mismatch")
        entries={d["path"]:d for d in row["documents"]}
        require(len(entries)==len(row["documents"]) and all(path in docs and doc["sha256"]==actual[path] for path,doc in entries.items()),
                "Unattributed or changed notice text")
        selected=license_texts[package["purl"]]
        require(selected["path"] in entries and entries[selected["path"]]["role"]=="license"
                and docs[selected["path"]]["kind"]=="license" and selected["sha256"]==actual[selected["path"]]
                and Path(selected["path"]).suffix.lower()!=".nuspec", "Full reviewed license missing (metadata is not a license)")
        referenced.update(entries)
        # Exact upstream archive documents must be delivered at their human-readable package names.
        for d in package["documents"]:
            prior=f"notices/{name.lower()}/{version}/"
            require(d["path"].startswith(prior), "Unexpected packaged document path")
            mapped=f"licenses/package/{name.lower()}/{version}/"+d["path"][len(prior):]
            require(mapped in entries and actual[mapped]==d["sha256"]
                    and docs[mapped].get("packageArchiveSha256")==package["nupkgSha256"]
                    and docs[mapped].get("archivePath")==d["path"][len(prior):]
                    and entries[mapped]["role"]==("license" if d["kind"]=="license-text" else "notice"),
                    "Exact original package license/notice omitted or altered")
        # Map every external member from BOTH exact guarded candidates, including alternative archive paths.
        ident=name+"/"+version
        observed=None
        for variant in inventory["variants"].values():
            members={}
            for member, evidence in variant["manifestMembers"].items():
                paths={x["archivePath"] for x in evidence.get("exactPackageMatches",[]) if x["package"]==ident}
                if paths: members[member]=(evidence["sha256"],tuple(sorted(paths)))
            if observed is not None: require(members==observed, "Notice member mapping varies between executable variants")
            observed=members
        mapped_members={m["name"]:(m["sha256"],tuple(sorted(set(m["archivePaths"])))) for m in row["includedMembers"]}
        require(len(mapped_members)==len(row["includedMembers"]) and observed==mapped_members, "Notice manifest exact member mapping differs")
        if ident=="Microsoft.NETCore.App.Host.win-x64/10.0.16":
            require(row["appHost"]["archivePath"]=="runtimes/win-x64/native/apphost.exe"
                    and all(row["appHost"]["sha256"]==v["host"]["sha256"] for v in inventory["variants"].values()),
                    "Notice host identity differs")
        if ident=="SQLitePCLRaw.lib.e_sqlite3/2.1.14":
            metadata=[(path,d) for path,d in entries.items() if d["role"]=="exact-package-license-and-copyright-metadata"]
            require(len(metadata)==1 and actual[metadata[0][0]]=="add3ac54e9de2712168cf2f35819c383b4c371c53888830e188581ab1a62fbde"
                    and docs[metadata[0][0]].get("archivePath")=="SQLitePCLRaw.lib.e_sqlite3.nuspec",
                    "Exact native package license/copyright declaration is required")
        for path, d in entries.items():
            require(d["role"] in ("license","notice","supplemental-notice","exact-package-license-and-copyright-metadata"),
                    "Unknown notice role")
            if Path(path).suffix.lower()==".nuspec" or d["role"]=="exact-package-license-and-copyright-metadata":
                require(ident=="SQLitePCLRaw.lib.e_sqlite3/2.1.14" and Path(path).suffix.lower()==".nuspec"
                        and d["role"]==docs[path]["kind"]=="exact-package-license-and-copyright-metadata"
                        and docs[path]["packageArchiveSha256"]==package["nupkgSha256"]
                        and path.startswith(f"licenses/package/{name.lower()}/{version}/"),
                        "Unapproved metadata file")
    require(referenced==set(actual), "Unreviewed or unreferenced notice file")
    return actual


def check_policy(policy, evidence, commit, ci_run, notice_dir=None):
    p = json_read(policy)
    require(p.get("schema") == 2 and p.get("status") == "APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION"
            and G.C.fullmatch(commit) and ID.fullmatch(ci_run), "No trusted FDD review")
    valid_ci(p["ci"])
    require(p["ci"]["runId"] == ci_run, "Reviewed CI run differs")
    candidate, packages, exact_docs = validate_evidence(evidence, commit)
    require(p["source"] == candidate["source"] and p["artifacts"] == candidate["artifacts"]
            and p["candidateSha256"] == sha(evidence/"candidate.json"), "Review not tied to exact FDD bytes")
    review = p["rightsReview"]
    require(isinstance(review["reviewer"],str) and len(review["reviewer"].strip()) >= 3
            and re.fullmatch(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z",review["reviewedUtc"]), "Missing recorded review")
    references(review["decisionReferences"], {"projectRedistributionAuthority","hostLicenseAndNotices","nativeSQLiteSourceAndTerms",
        "allMitApacheNotices","exactByteMapping","privacyDisclosure","unsignedPreviewAcceptance","runtimePrerequisite"})
    references(review["exactPackageDecisions"], [x["purl"] for x in packages])
    legal = {}
    require(set(p["distributionFiles"]) == LEGAL, "Incomplete FDD distribution documents")
    for name,row in p["distributionFiles"].items():
        require(row["path"]=="fdd-notice-materials/"+name and G.H.fullmatch(row["sha256"]), "Wrong trusted document identity")
        file=notice_dir/name if notice_dir is not None and name in {"LICENSES.zip","NOTICE-MANIFEST.json","THIRD-PARTY-NOTICES.md"} else relative(policy.parent,row["path"])
        require(sha(file)==row["sha256"] and 0 < file.stat().st_size <= 64*1024**2, "Reviewed document changed")
        if name != "LICENSES.zip": G.text_document(file.read_bytes())
        legal[name] = file
    validate_notice_materials(legal,packages,json_read(evidence/"fdd-inventory.json"),review["licenseTexts"],policy.parent/"fdd-notice-materials")
    return p, candidate, legal


def checksum_bytes(candidate, variants=("ordinary","dev")):
    return "".join(f"{candidate['artifacts'][v]}  {name}\n" for v,name in sorted(VARIANTS.items(), key=lambda row: row[1])
                   if v in variants).encode("utf-8")


def digest_bytes(data):
    return hashlib.sha256(data).hexdigest()


def checksum_manifest(hashes):
    return "".join(f"{h}  {n}\n" for n,h in sorted(hashes.items())).encode("utf-8")


def archive_members(candidate, legal, texts, variants):
    entries={VARIANTS[v]:candidate["artifacts"][v] for v in variants}
    # The same exact legal text tree is present directly in EVERY binary-containing ZIP, so
    # recipients cannot accidentally obtain an individual executable without its included notices.
    entries.update({n:sha(f) for n,f in legal.items() if n!="LICENSES.zip"})
    entries.update(texts)
    entries["START-HERE.txt"]=digest_bytes(START_HERE.encode("utf-8"))
    entries["SHA256SUMS.txt"]=digest_bytes(checksum_bytes(candidate,variants))
    return entries


def pack_verified_archives(stage,out,candidate,legal):
    require(not out.exists(), "Reviewed staging already exists")
    for v,name in VARIANTS.items():
        file=stage/"binaries"/name
        require(sha(file)==candidate["artifacts"][v] and 0<file.stat().st_size<=64*1024**2, "Tested FDD exe bytes differ")
    out.mkdir()
    with zipfile.ZipFile(legal["LICENSES.zip"]) as licenses:
        for package,variants in PACKAGES.items():
            with zipfile.ZipFile(out/package,"w",compression=zipfile.ZIP_DEFLATED,compresslevel=1) as z:
                for v in variants: z.write(stage/"binaries"/VARIANTS[v], VARIANTS[v])
                for name,path in sorted(legal.items()):
                    if name!="LICENSES.zip": z.write(path,name)
                for entry in licenses.infolist():
                    if not entry.is_dir(): z.writestr(entry.filename,licenses.read(entry))
                z.writestr("START-HERE.txt",START_HERE.encode("utf-8"))
                z.writestr("SHA256SUMS.txt",checksum_bytes(candidate,variants))
    for name,file in legal.items(): shutil.copyfile(file,out/name)
    (out/"SHA256SUMS.txt").write_bytes(checksum_bytes(candidate))
    (out/"ZIP-SHA256SUMS.txt").write_bytes(checksum_manifest({name:sha(out/name) for name in set(PACKAGES)|{"LICENSES.zip"}}))
    (out/"RELEASE-SHA256SUMS.txt").write_bytes(checksum_manifest({name:sha(out/name) for name in PUBLIC_ASSETS-{"RELEASE-SHA256SUMS.txt"}}))
    shutil.copytree(stage/"evidence",out/"evidence")
    hashes={name:sha(out/name) for name in sorted(PUBLIC_ASSETS)}
    return hashes


def prepare(policy, stage, ci_evidence, out, commit, ci_run, stage_run, stage_attempt, notice_dir=None):
    require(ID.fullmatch(stage_run) and ID.fullmatch(stage_attempt), "Missing trusted stage identity")
    p,candidate,legal = check_policy(policy, ci_evidence, commit, ci_run, notice_dir)
    _,fresh,_ = check_policy(policy, stage/"evidence", commit, ci_run, notice_dir)
    require(candidate == fresh, "Fresh same-source FDD candidate differs from the reviewed CI evidence")
    hashes=pack_verified_archives(stage,out,candidate,legal)
    digest=hashes[PACKAGE]
    write_json(out/"release.json", {"sourceCommit":commit,"ci":p["ci"],"stageRunId":stage_run,"stageAttempt":stage_attempt,
        "policySha256":sha(policy),"candidateSha256":sha(out/"evidence/candidate.json"),"archiveName":PACKAGE,
        "archiveSha256":digest,"publicAssets":hashes})
    verify(policy,out,commit,ci_run,stage_run,stage_attempt,digest)


def verify(policy, out, commit, ci_run, stage_run, stage_attempt, expected_zip_sha):
    require(ID.fullmatch(stage_run) and ID.fullmatch(stage_attempt) and G.H.fullmatch(expected_zip_sha), "Invalid stage/ZIP identity")
    p,candidate,legal=check_policy(policy,out/"evidence",commit,ci_run,out)
    hashes={name:sha(out/name) for name in sorted(PUBLIC_ASSETS)}
    require(hashes[PACKAGE]==expected_zip_sha, "ZIP differs from separately pinned stage hash")
    wanted={"sourceCommit":commit,"ci":p["ci"],"stageRunId":stage_run,"stageAttempt":stage_attempt,"policySha256":sha(policy),
            "candidateSha256":sha(out/"evidence/candidate.json"),"archiveName":PACKAGE,"archiveSha256":expected_zip_sha,"publicAssets":hashes}
    require(json_read(out/"release.json")==wanted,"Reviewed stage receipt differs")
    verify_packed_archives(out,candidate,legal,hashes)


def verify_packed_archives(out,candidate,legal,hashes):
    require((out/"SHA256SUMS.txt").read_bytes()==checksum_bytes(candidate)
            and (out/"ZIP-SHA256SUMS.txt").read_bytes()==checksum_manifest({n:hashes[n] for n in set(PACKAGES)|{"LICENSES.zip"}})
            and (out/"RELEASE-SHA256SUMS.txt").read_bytes()==checksum_manifest({n:hashes[n] for n in PUBLIC_ASSETS-{"RELEASE-SHA256SUMS.txt"}}),
            "Reviewed stage receipt/checksums differ")
    require(all(hashes[n]==sha(path) for n,path in legal.items()), "Published companion notice bytes differ")
    texts=archive_texts(legal["LICENSES.zip"])
    for package,variants in PACKAGES.items():
        entries=archive_members(candidate,legal,texts,variants)
        with zipfile.ZipFile(out/package) as z:
            require(len(z.namelist())==len(set(z.namelist())) and set(z.namelist())==set(entries)
                    and all(G.digest_member(z,n)==h for n,h in entries.items()),"Reviewed ZIP members differ")
    require({x.name for x in out.iterdir()}==PUBLIC_ASSETS|{"release.json","evidence"}, "Unexpected staged payload")



TEST_STATUS="AUTHORIZED_FDD_CI_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL"
APPROVED_TEST_REPO="1449877776"
APPROVED_TEST_HEAD="roadmap/2.2.0-preview"


def validate_ci_retention_context(event,env,commit,run,attempt):
    # This is intentionally a single owner's named preview PR, not a general publication capability.
    pr=event["pull_request"]
    require(env["GITHUB_ACTIONS"]=="true" and env["GITHUB_EVENT_NAME"]=="pull_request" and env["RUNNER_OS"]=="Windows"
            and env["GITHUB_REPOSITORY_ID"]==APPROVED_TEST_REPO and env["GITHUB_REPOSITORY"].casefold()=="alexkuz2014/opti"
            and str(event["repository"]["id"])==APPROVED_TEST_REPO and pr["number"]==11 and event["number"]==11
            and event["action"] in ("opened","reopened","synchronize")
            and str(pr["head"]["repo"]["id"])==APPROVED_TEST_REPO and str(pr["base"]["repo"]["id"])==APPROVED_TEST_REPO
            and pr["head"]["ref"]==APPROVED_TEST_HEAD and pr["base"]["ref"]=="main" and pr["head"]["sha"]==commit
            and G.C.fullmatch(commit) and ID.fullmatch(run) and ID.fullmatch(attempt)
            and env["GITHUB_RUN_ID"]==run and env["GITHUB_RUN_ATTEMPT"]==attempt,
            "Test retention is not authorized for this exact PR-head CI event")


def test_legal_materials(source,evidence,selected,commit,create=False):
    candidate,packages,docs=validate_evidence(evidence,commit)
    inventory=json_read(evidence/"fdd-inventory.json")
    if create: compose_selected_notices(source,inventory,selected)
    legal={name:(selected/name if name in {"LICENSES.zip","NOTICE-MANIFEST.json","THIRD-PARTY-NOTICES.md"} else source/name) for name in LEGAL}
    for name,file in legal.items():
        require(0<file.stat().st_size<=64*1024**2 and not file.is_symlink(),"Missing prepared notice material")
        if name!="LICENSES.zip": G.text_document(file.read_bytes())
    # Use the separately prepared, verified exact package/license mapping, NOT an invented reviewer
    # or explicit distribution-policy approval. The test artifact authorization is scoped to this PR.
    manifest=json_read(legal["NOTICE-MANIFEST.json"])
    license_texts={}
    for p in manifest["packages"]:
        rows=[d for d in p["documents"] if d["role"]=="license"]
        require(len(rows)==1,"Exact full package license is missing/ambiguous")
        license_texts[f"pkg:nuget/{p['name'].lower()}@{p['version']}"]={k:rows[0][k] for k in ("path","sha256")}
    validate_notice_materials(legal,packages,inventory,license_texts,source)
    return candidate,legal


def ci_test_receipt(candidate,evidence,hashes,run,attempt):
    require(ID.fullmatch(run) and ID.fullmatch(attempt),"Missing actual CI run identity")
    return {"status":TEST_STATUS,"source":candidate["source"],
            "ci":{"runId":run,"runAttempt":attempt,"repositoryId":APPROVED_TEST_REPO,"prNumber":11,
                  "headRef":APPROVED_TEST_HEAD,"baseRef":"main"},
            "candidateSha256":sha(evidence/"candidate.json"),"archiveName":PACKAGE,
            "archiveSha256":hashes[PACKAGE],"publicAssets":hashes}


def retain_ci_for_test(stage,source,selected,out,commit,run,attempt):
    # Only pack the BOTH actual exact hidden-smoke-verified candidate files already present.
    # This does not run a build, start the optimizer, create a policy or publish a release.
    candidate,legal=test_legal_materials(source,stage/"evidence",selected,commit,create=True)
    hashes=pack_verified_archives(stage,out,candidate,legal)
    write_json(out/"release.json",ci_test_receipt(candidate,out/"evidence",hashes,run,attempt))
    verify_ci_test_artifact(source,out,commit,run,attempt)


def verify_ci_test_artifact(source,out,commit,run,attempt):
    candidate,legal=test_legal_materials(source,out/"evidence",out,commit)
    hashes={name:sha(out/name) for name in sorted(PUBLIC_ASSETS)}
    require(json_read(out/"release.json")==ci_test_receipt(candidate,out/"evidence",hashes,run,attempt),
            "Exact CI test artifact receipt differs")
    verify_packed_archives(out,candidate,legal,hashes)
    return candidate,hashes


def verify_ci_promotion(policy,approval,out,commit,ci_run,ci_attempt,artifact_id,artifact_digest,expected_zip_sha):
    # The caller must independently verify authenticated GitHub artifact/run/job metadata and actual merged source.
    # This static gate never creates an approval or accepts its own test-only receipt as approval.
    p,candidate,legal=check_policy(policy,out/"evidence",commit,ci_run,out)
    require(p["ci"]["runAttempt"]==ci_attempt and ID.fullmatch(artifact_id) and re.fullmatch(r"sha256:[0-9a-f]{64}",artifact_digest),
            "Reviewed CI/retention identity differs")
    _,hashes=verify_ci_test_artifact(policy.parent/"fdd-notice-materials",out,commit,ci_run,ci_attempt)
    require(G.H.fullmatch(expected_zip_sha) and hashes[PACKAGE]==expected_zip_sha,"Primary CI ZIP hash differs")
    approved=json_read(approval)
    require(approved["schema"]==1 and approved["status"]=="APPROVED_EXACT_FDD_PROMOTION" and approved["source"]==candidate["source"]
            and approved["distributionPolicySha256"]==sha(policy) and approved["stageEvent"]=="pull_request"
            and G.C.fullmatch(approved["retentionControlCommit"])
            and approved["stageRunId"]==ci_run and approved["stageAttempt"]==ci_attempt
            and approved["stageArtifactId"]==artifact_id and approved["stageArtifactDigest"]==artifact_digest
            and approved["primaryZipSha256"]==expected_zip_sha and approved["publicAssets"]==hashes,
            "No separate exact immutable CI artifact promotion approval")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command",choices=("compose-notices","select-notices","retain-ci-test","verify-ci-test","verify-ci-promote","proof-ci","check","prepare","verify"));parser.add_argument("--policy",type=Path)
    parser.add_argument("--commit");parser.add_argument("--ci-run");parser.add_argument("--ci-attempt");parser.add_argument("--approval",type=Path)
    parser.add_argument("--artifact-id");parser.add_argument("--artifact-digest")
    parser.add_argument("--notice-source",type=Path);parser.add_argument("--license-zip",type=Path)
    parser.add_argument("--notice-dir",type=Path);parser.add_argument("--inventory",type=Path)
    parser.add_argument("--ci-evidence",type=Path);parser.add_argument("--stage",type=Path);parser.add_argument("--reviewed",type=Path)
    parser.add_argument("--repository");parser.add_argument("--stage-run");parser.add_argument("--stage-attempt");parser.add_argument("--zip-sha")
    a=parser.parse_args()
    try:
        if a.command=="compose-notices":
            compose_notices(a.notice_source,a.license_zip)
            print(f"Prepared notice archive SHA-256: {sha(a.license_zip)}; no distribution approval.")
            return 0
        if a.command=="select-notices":
            compose_selected_notices(a.notice_source,json_read(a.inventory),a.notice_dir)
            print(f"Prepared exact selected notice ZIP SHA-256: {sha(a.notice_dir/'LICENSES.zip')}; no distribution approval.")
            return 0
        if a.command=="retain-ci-test":
            validate_ci_retention_context(json_read(Path(os.environ["GITHUB_EVENT_PATH"])),os.environ,a.commit,a.ci_run,a.ci_attempt)
            retain_ci_for_test(a.stage,a.notice_source,a.notice_dir,a.reviewed,a.commit,a.ci_run,a.ci_attempt)
            print("Exact PR CI test packages prepared; no release approval or publication.")
            return 0
        if a.command=="verify-ci-test":
            verify_ci_test_artifact(a.notice_source,a.reviewed,a.commit,a.ci_run,a.ci_attempt)
            print("Exact CI test artifact verified, not a release approval.")
            return 0
        require(a.policy and a.commit and a.ci_run, "Exact FDD policy and CI identity required")
        if a.command=="proof-ci":
            data=sys.stdin.read(8*1024**2+1)
            require(len(data)<=8*1024**2 and a.repository, "Oversized/missing CI receipt")
            print(validate_ci_receipt(a.policy,a.commit,a.ci_run,a.repository,json.loads(data)))
            return 0
        if a.command=="verify-ci-promote":
            verify_ci_promotion(a.policy,a.approval,a.reviewed,a.commit,a.ci_run,a.ci_attempt,a.artifact_id,a.artifact_digest,a.zip_sha)
        elif a.command=="check": check_policy(a.policy,a.ci_evidence,a.commit,a.ci_run,a.notice_dir)
        elif a.command=="prepare": prepare(a.policy,a.stage,a.ci_evidence,a.reviewed,a.commit,a.ci_run,a.stage_run,a.stage_attempt,a.notice_dir)
        else: verify(a.policy,a.reviewed,a.commit,a.ci_run,a.stage_run,a.stage_attempt,a.zip_sha)
        print("Exact FDD review gate passed; no upload, release, or legal determination performed by this tool.")
        return 0
    except (OSError,ValueError,TypeError,KeyError,AttributeError,zipfile.BadZipFile) as exc:
        print(f"FDD distribution blocked ({type(exc).__name__}); no publication authorized.",file=sys.stderr)
        return 1


if __name__=="__main__":
    raise SystemExit(main())
