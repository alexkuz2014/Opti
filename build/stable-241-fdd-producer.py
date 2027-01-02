"""Nonpublishing, hosted candidate byte producer. No GitHub writes or approvals."""
import argparse
from datetime import datetime, timezone
import importlib.util
import json
from pathlib import Path
import shutil
import re
import xml.etree.ElementTree as ET

def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

G = load("stable_gate", "stable-241-fdd-gate.py")
I = load("stable_inventory", "stable-241-fdd-inventory.py")
P = load("static_notice_and_zip", "preview-23-private-stage.py")
VERSION = "2.4.1"
PACKAGE = "Opti-2.4.1-candidate-win-x64-fdd.zip"
RECEIPT = "stable-241-candidate-receipt.json"
SCHEMA = "opti.fdd.stable-candidate.2.4.1.v1"
CHECKSUMS = "STABLE-241-CANDIDATE-SHA256SUMS.txt"
DOCS = {"START-HERE.txt", "PRIVACY-NOTICE.txt", "RELEASE-NOTES.md"}


def identity(commit, tree, run, attempt, control_commit, control_tree):
    source = {"commit": commit, "tree": tree, "sdk": "10.0.405", "version": VERSION}
    ci = {"repositoryId": "1449877776", "runId": run, "runAttempt": attempt, "controlCommit": control_commit, "controlTree": control_tree}
    G.match_source(source)
    G.match_ci(ci)
    G.need(attempt == "1", "first hosted attempt only")
    return source, ci


def verify_dev_report(path, commit):
    G.need(0 < P.ordinary(path).st_size <= 64 * 1024, "bounded synthetic startup report")
    value = G.strict_json(path.read_bytes())
    absent = {"hardware", "collectorStatus", "diagnostics", "measurements", "actions", "syntheticDemo",
              "systemObservation", "analysisCollectedAtUtc"}
    startup_sections = ("hardware, collectorStatus, diagnostics, measurements, actions, syntheticDemo, "
        "systemObservation, monitoring, reliabilityEvidence, browserMemory, adaptive, workloadResources, "
        "uiIssues, resumeTasks, gpuResources")
    G.exact(value, absent | {"schema", "createdAtUtc", "stage", "build", "includedSections"}, "startup report shape")
    G.need(all(value[k] is None for k in absent) and value["schema"] == "opti.dev.share.v1"
        and value["stage"] == "startup" and value["includedSections"] == startup_sections, "startup bounded fields")
    created = datetime.fromisoformat(value["createdAtUtc"].replace("Z", "+00:00"))
    G.need(created.utcoffset() == timezone.utc.utcoffset(created) and 2000 <= created.year <= 2100, "timestamp UTC")
    expected = {"appVersion": VERSION, "sourceRevisionId": commit, "devBuild": True,
        "legacyDevRawExportEnabled": False, "legacyEtwBlocked": True, "experimentalNativeControlCompiledIn": False,
        "includeExperimentalCapture": False, "nativeCaptureAvailable": False, "publicUpdateChannel": False}
    G.need(value["build"] == expected and all(type(value["build"][k]) is bool for k,v in expected.items() if type(v) is bool),
           "DEV startup metadata")


def finalize(stage, source, ci, notice_source, material_source):
    e = stage / "evidence"
    full_inv_path = e / "fdd-inventory.json"
    inv = G.strict_json(full_inv_path.read_bytes())
    G.need(inv["source"] == source and inv["status"] == "REVIEW_REQUIRED_NOT_RELEASE_APPROVAL", "actual inventory owner")
    full_inv_path.rename(e / "fdd-inventory-full.json")
    smoke = G.strict_json((e/"smoke.json").read_bytes())
    G.need(smoke["source"] == source and smoke["ci"] == ci, "actual smoke owner")
    actual = {}
    for variant, name in I.VARIANTS.items():
        row = inv["variants"][variant]
        G.need(row["runtimePacksIncluded"] is False and row["legacyTraceEventIncluded"] is False
            and "Opti.AntiStutterCapture.Experimental.dll" not in row["manifestMembers"], "actual inventory hard-off")
        actual[variant] = I.sha(stage/"binaries"/name)
        G.need(row["sha256"] == actual[variant] == smoke[variant+"Sha256"], "actual binary identity")
        G.verify_metadata(G.strict_json((e/("metadata-"+variant+".json")).read_bytes()), source, variant)
    candidate = {"artifacts": actual}
    selected = stage / "selected-stable-notices"
    notices,texts = P.notice_materials(notice_source,selected,inv,create=True)
    docs = {name: material_source/name for name in DOCS}
    for path in docs.values():
        G.need(0 < P.ordinary(path).st_size <= 64*1024, "bounded candidate document")
        P.N.G.text_document(path.read_bytes())
    compact = dict(source=source, ci=ci, runtimePacksIncluded=False, legacyTraceEventIncluded=False,
        experimentalCaptureIncluded=False, noticeInputsSha256={k:I.sha(notices[k]) for k in
            ("NOTICE-MANIFEST.json","THIRD-PARTY-NOTICES.md")})
    I.write(e/"fdd-inventory.json",compact)
    G.verify_qualification(G.strict_json((e/"qualification.json").read_bytes()),source,ci)
    out = stage / "test-artifacts"
    out.mkdir()
    payload=P.package_payload(candidate,docs,notices,texts)
    P.write_zip(stage,out/PACKAGE,candidate,docs,notices,texts,payload)
    evidence = {k:(e/k).read_bytes() for k in G.REQUIRED}
    pins = dict(source=source,ci=ci,evidenceSha256={k:G.digest(v) for k,v in evidence.items()},
                packageSha256=I.sha(out/PACKAGE))
    result=G.verify_candidate_bytes(pins,evidence,(out/PACKAGE).read_bytes())
    # No externally assigned artifact ID exists yet. Only after immutable hosted retention can
    # a separate verifier combine these producer bytes with independently authenticated pins.
    shutil.copytree(e,out/"evidence")
    shutil.copytree(selected,out/"notice-materials")
    receipt=dict(result,schema=SCHEMA,packageName=PACKAGE,artifacts=actual,payloadSha256=payload,
                 evidenceSha256=P.safe_tree(e),artifactId=None,
                 externalArtifactIdentity="required-after-retention")
    I.write(out/RECEIPT,receipt)
    (out/CHECKSUMS).write_bytes(P.checksum_manifest(P.safe_tree(out)))
    verify_retained(out,source,ci,notice_source)



def verify_retained(out, source, ci, notice_source):
    G.need({p.name for p in out.iterdir()} == {PACKAGE,RECEIPT,CHECKSUMS,"evidence","notice-materials"}, "retention boundary")
    hashes=P.safe_tree(out)
    G.need((out/CHECKSUMS).read_bytes() == P.checksum_manifest({k:v for k,v in hashes.items() if k != CHECKSUMS}),
           "retained checksum bytes")
    r=G.strict_json((out/RECEIPT).read_bytes())
    G.exact(r, {"status","source","ci","packageSha256","releaseApproved","rightsReview","signature","runtime",
                "nativeCaptureAvailable","publicUpdateChannel","gameFrameBenefit","schema","packageName","artifacts",
                "payloadSha256","evidenceSha256","artifactId","externalArtifactIdentity"}, "retained receipt schema")
    e=out/"evidence"
    ev=P.safe_tree(e)
    G.need(ev == r["evidenceSha256"] and G.REQUIRED | {"fdd-inventory-full.json"} <= set(ev)
           and all(k in G.REQUIRED or k == "fdd-inventory-full.json" or k.startswith("notices/") for k in ev),
           "retained evidence identity")
    full=G.strict_json((e/"fdd-inventory-full.json").read_bytes())
    G.need(full["source"] == source and full["status"] == "REVIEW_REQUIRED_NOT_RELEASE_APPROVAL", "retained full inventory identity")
    selected=out/"notice-materials"
    notices,texts=P.notice_materials(notice_source,selected,full)
    # Exact legal archive documents recorded by actual inspected package graph; not a legal conclusion.
    raw_notice={doc["path"]:doc["sha256"] for pkg in full["packages"] for doc in pkg["documents"]}
    G.need({k:v for k,v in ev.items() if k.startswith("notices/")} == raw_notice,
           "retained raw notice set differs from inspected package archive graph")
    evidence={k:(e/k).read_bytes() for k in G.REQUIRED}
    pins=dict(source=source,ci=ci,evidenceSha256={k:G.digest(v) for k,v in evidence.items()},
              packageSha256=I.sha(out/PACKAGE))
    result=G.verify_candidate_bytes(pins,evidence,(out/PACKAGE).read_bytes())
    G.need(all(r.get(k)==v and type(r[k]) is type(v) for k,v in result.items())
           and r["schema"]==SCHEMA and r["packageName"]==PACKAGE and r["artifactId"] is None
           and r["externalArtifactIdentity"]=="required-after-retention", "retained receipt identity")
    P.verify_zip(out/PACKAGE,r["payloadSha256"])
    G.need(all(r["artifacts"][v]==full["variants"][v]["sha256"]==r["payloadSha256"][n]
               for v,n in I.VARIANTS.items()), "retained binary identity")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    subs=parser.add_subparsers(dest="command",required=True)
    for name in ("prepare","finalize","verify-retained","verify-dev-report"):
        sub=subs.add_parser(name);sub.add_argument("--commit",required=True)
        if name=="verify-dev-report":
            sub.add_argument("--report",type=Path,required=True);continue
        for key in ("tree","run","attempt","control-commit","control-tree"):
            sub.add_argument("--"+key,required=True)
        sub.add_argument("--root",type=Path,required=True)
        for key in (("nuget-cache","sdk-root") if name=="prepare" else ("notice-source",) if name=="verify-retained" else ("notice-source","material-source")):
            sub.add_argument("--"+key,type=Path,required=True)
    a=parser.parse_args()
    if a.command=="verify-dev-report":
        verify_dev_report(a.report,a.commit)
    else:
        source,ci=identity(a.commit,a.tree,a.run,a.attempt,a.control_commit,a.control_tree)
        if a.command=="prepare":
            I.prepare(a.root,a.nuget_cache,a.sdk_root,a.commit,a.tree)
        elif a.command=="verify-retained":
            verify_retained(a.root,source,ci,a.notice_source)
        else:
            finalize(a.root,source,ci,a.notice_source,a.material_source)

if __name__=="__main__":
    main()
