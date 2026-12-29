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

G = load("stable_gate", "stable-fdd-candidate-gate.py")
I = load("stable_inventory", "stable-fdd-inventory.py")
P = load("static_notice_and_zip", "preview-23-private-stage.py")
VERSION = "2.4.0"
PACKAGE = "Opti-2.4.0-candidate-win-x64-fdd.zip"
RECEIPT = "stable-candidate-receipt.json"
SCHEMA = "opti.fdd.stable-candidate.2.4.v1"
CHECKSUMS = "STABLE-CANDIDATE-SHA256SUMS.txt"
DOCS = {"START-HERE.txt", "PRIVACY-NOTICE.txt", "RELEASE-NOTES.md"}


def identity(commit, tree, run, attempt):
    source = {"commit": commit, "tree": tree, "sdk": "10.0.405", "version": VERSION}
    ci = {"repositoryId": "1449877776", "runId": run, "runAttempt": attempt}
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


def hardware_proof(value, source, ci):
    G.exact(value, {"passed", "tests", "receipts", "productAction", "gameFrameEffect"}, "RO disposition")
    G.need(value["passed"] is True and type(value["tests"]) is int and value["tests"] == 3
           and value["productAction"] is False and value["gameFrameEffect"] is False, "actual RO disposition")
    r = value["receipts"]
    methods = ["OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage",
               "OptInSecurityStatusAndRetainedEventsTypedCoverage", "OptInActualOwnedTestHostSameHeldPair"]
    G.exact(r, methods, "RO exact methods")
    h,s,o = (r[m] for m in methods)
    G.exact(h, {"memoryFields", "cpu", "disk", "power", "acpi", "unsupported"}, "hardware fields")
    G.need(type(h["memoryFields"]) is int and h["memoryFields"] == 4 and type(h["unsupported"]) is int
           and h["unsupported"] == 4, "actual memory positive")
    G.exact(s, {"center", "defender", "events"}, "security fields")
    own = {"enumerated": 1, "opened": 1, "paired": 1, "cpu": 1, "commit": 1, "action": 0}
    G.need(o == own and all(type(v) is int for v in o.values()), "own pair")
    def field(obj):
        G.exact(obj, {"coverage", "fields"}, "typed field")
        G.need(type(obj["coverage"]) is str and type(obj["fields"]) is int, "typed field values")
        return obj["coverage"] + "," + str(obj["fields"])
    proof = dict(source=source, ci=ci, hardwareMarker="OPTI_HOSTED_RO_HARDWARE_V1=memory:4;" +
        ";".join(k+":"+field(h[k]) for k in ("cpu","disk","power","acpi"))+";unsupported:4",
        securityMarker="OPTI_HOSTED_RO_SECURITY_V1="+";".join(k+":"+field(s[k]) for k in ("center","defender","events")),
        ownPairMarker="OPTI_HOSTED_RO_OWN_PAIR_V1=enumerated:1;opened:1;paired:1;cpu:1;commit:1;action:0")
    G.verify_hardware(proof, source, ci)
    return proof



def workload_proof(data, source, ci):
    """Actual own workload result. Passive=true comes only from the separate trusted workflow dependency.

    No console fallback, raw retention, or standalone authentication of caller authorization.
    """
    G.need(type(data) is bytes and 0 < len(data) <= 1024*1024,"bounded workload TRX")
    try:
        text=data.decode("utf-8-sig")
        G.need("\0" not in text and re.search(r"<!\s*(?:DOCTYPE|ENTITY)",text,re.I) is None,
               "DTD/entity not allowed")
        root=ET.fromstring(text)
    except (UnicodeError,ET.ParseError):
        raise ValueError("invalid bounded workload TRX") from None
    ns={"t":"http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    q=lambda n:"{"+ns["t"]+"}"+n
    G.need(root.tag==q("TestRun"),"exact TRX root")
    counters=root.findall("t:ResultSummary/t:Counters",ns)
    G.need(len(counters)==1,"exact counters")
    c=counters[0].attrib
    G.need(all(c.get(k)=="1" for k in ("total","executed","passed"))
           and all(c.get(k)=="0" for k in ("failed","error","timeout","aborted","inconclusive",
            "passedButRunAborted","notRunnable","notExecuted","disconnected","warning","completed","inProgress","pending")),
           "actual single passing test counters")
    defs=root.findall("t:TestDefinitions/t:UnitTest",ns)
    rows=root.findall("t:Results/t:UnitTestResult",ns)
    G.need(len(defs)==len(rows)==sum(n.tag.rsplit("}",1)[-1]=="UnitTestResult" for n in root.iter())==1,"actual exact result count")
    method=defs[0].findall("t:TestMethod",ns)
    fqn="Opti.Tests.WorkloadResourceEvidenceTests.WindowsOptInReadOnlySmoke"
    ident=defs[0].get("id")
    G.need(len(method)==1 and method[0].get("className")=="Opti.Tests.WorkloadResourceEvidenceTests"
           and method[0].get("name")=="WindowsOptInReadOnlySmoke" and type(ident) is str
           and re.fullmatch(r"[0-9a-fA-F-]{36}",ident) and rows[0].get("testId")==ident
           and rows[0].get("testName")==fqn and rows[0].get("outcome")=="Passed","exact workload FQN")
    stdout=rows[0].findall("t:Output/t:StdOut",ns)
    G.need(len(stdout)==1 and len(stdout[0])==0 and 0<len(stdout[0].text or "")<=65536,
           "bounded structured per-test stdout")
    markers=[line.strip() for line in stdout[0].text.splitlines() if "OPTI_WORKLOAD_RESOURCE_NATIVE_" in line]
    expected={"OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE","OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED",
              "OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE"}
    G.need(len(markers)==3 and set(markers)==expected,"positive own workload markers")
    return dict(schema="opti.windows.readonly-workload-proof.v1",source=source,ci=ci,
                passiveBrainPositive=True,ownProcessCountersPositive=True,productionCohortAccepted=True,
                privateResidentCoverage="available-on-own-process")


def finalize(stage, source, ci, notice_source, material_source, hardware_json):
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
    G.need(0 < P.ordinary(hardware_json).st_size <= 8192, "bounded hardware receipt")
    I.write(e/"hardware-readonly-proof.json",hardware_proof(G.strict_json(hardware_json.read_bytes()),source,ci))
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
    for name in ("prepare","finalize","verify-retained","verify-dev-report","verify-workload-trx"):
        sub=subs.add_parser(name);sub.add_argument("--commit",required=True)
        if name=="verify-dev-report":
            sub.add_argument("--report",type=Path,required=True);continue
        for key in ("tree","run","attempt"):
            sub.add_argument("--"+key,required=True)
        if name=="verify-workload-trx":
            sub.add_argument("--trx",type=Path,required=True);continue
        sub.add_argument("--root",type=Path,required=True)
        for key in (("nuget-cache","sdk-root") if name=="prepare" else ("notice-source",) if name=="verify-retained" else ("notice-source","material-source","hardware-proof")):
            sub.add_argument("--"+key,type=Path,required=True)
    a=parser.parse_args()
    if a.command=="verify-dev-report":
        verify_dev_report(a.report,a.commit)
    else:
        source,ci=identity(a.commit,a.tree,a.run,a.attempt)
        if a.command=="verify-workload-trx":
            G.need(0<P.ordinary(a.trx).st_size<=1024*1024,"bounded workload TRX file")
            print(json.dumps(workload_proof(a.trx.read_bytes(),source,ci)))
        elif a.command=="prepare":
            I.prepare(a.root,a.nuget_cache,a.sdk_root,a.commit,a.tree)
        elif a.command=="verify-retained":
            verify_retained(a.root,source,ci,a.notice_source)
        else:
            finalize(a.root,source,ci,a.notice_source,a.material_source,a.hardware_proof)

if __name__=="__main__":
    main()
