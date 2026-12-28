#!/usr/bin/env python3
"""Exact 2.3.5-preview private FDD evidence and test package only. No publication or release approval."""
import argparse
import importlib.util
import os
from pathlib import Path
import shutil
import sys
import zipfile


def load_23():
    spec = importlib.util.spec_from_file_location("private_23_static_helpers", Path(__file__).with_name("preview-23-private-stage.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# Reuse the exact static byte, PE inventory, ZIP and notice checks; never invoke the
# 2.3.0 PR14 packaging CLI/receipt or the 2.2 distribution/promotion policy.
P = load_23()
I, C, require = P.I, P.C, P.require
VERSION = "2.3.5-preview"
REPOSITORY_ID = "1449877776"
HEAD_REF = "dots/opti-2.3.5-brain-preview-20261228"
BASE_REF = "dots/opti-2.3.0-engineering-20261228"
PACKAGE = "Opti-2.3.5-preview-private-test-win-x64-fdd.zip"
STATUS = "PRIVATE_2_3_5_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL"
SCHEMA = "opti.fdd.private-test.2.3.5.v1"
RECEIPT = "private-test-receipt-235.json"
CHECKSUMS = "TEST-235-SHA256SUMS.txt"


def source_identity(commit, tree):
    return P.source_identity(commit, tree, expected_version=VERSION)


def ci_identity(run, attempt, expected_pr_number, expected_head_ref, expected_base_commit):
    require(P.ID.fullmatch(run) and P.ID.fullmatch(attempt)
            and P.ID.fullmatch(expected_pr_number) and 0 < int(expected_pr_number) <= 2147483647
            and expected_head_ref == HEAD_REF
            and P.COMMIT.fullmatch(expected_base_commit) and int(expected_base_commit,16)!=0,
            "The exact approved Brain preview branch and positive PR/run/attempt and exact stacked base SHA are required")
    return {"runId":run, "runAttempt":attempt, "repositoryId":REPOSITORY_ID,
            "prNumber":int(expected_pr_number), "headRef":HEAD_REF, "baseRef":BASE_REF, "baseSha":expected_base_commit}


def validate_ci_context(event, env, commit, tree, run, attempt, expected_pr_number, expected_head_ref, expected_base_commit):
    """Pure check of the trusted runner event against explicit pins, not an external authorization."""
    source_identity(commit,tree)
    expected=ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit)
    pr=event["pull_request"]
    # The workflow supplies the actually authorized/observed new PR number; do not infer one
    # from branch names, increment an older PR, or accept a fork/dispatch.
    require(env.get("GITHUB_ACTIONS")=="true" and env.get("RUNNER_OS")=="Windows"
            and env.get("GITHUB_EVENT_NAME")=="pull_request"
            and env.get("GITHUB_REPOSITORY_ID")==REPOSITORY_ID
            and env.get("GITHUB_REPOSITORY","").casefold()=="alexkuz2014/opti"
            and env.get("GITHUB_RUN_ID")==run and env.get("GITHUB_RUN_ATTEMPT")==attempt
            and str(event["repository"]["id"])==REPOSITORY_ID
            and str(pr["head"]["repo"]["id"])==REPOSITORY_ID and str(pr["base"]["repo"]["id"])==REPOSITORY_ID
            and type(event["number"]) is int and type(pr["number"]) is int
            and event["number"]==pr["number"]==expected["prNumber"]
            and event["action"] in ("opened","reopened","synchronize","ready_for_review")
            and pr["head"]["sha"]==commit and pr["head"]["ref"]==HEAD_REF
            and pr["base"]["ref"]==BASE_REF and pr["base"]["sha"]==expected_base_commit,
            "Not the approved exact same-repository 2.3.5 CI event")


def verify_dev_report(path, commit):
    P.verify_dev_report(path,commit,expected_version=VERSION)


def receipt(candidate,evidence,package,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit):
    return {"schema":SCHEMA,"status":STATUS,"source":candidate["source"],
            "ci":ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit),
            "signature":"unsigned","nativeAcceptance":"not-executed",
            "rightsReview":"required-separate-current-candidate-review",
            "candidateSha256":P.sha(evidence/"candidate.json"),"packageName":PACKAGE,
            "packageSha256":P.sha(package),"artifacts":candidate["artifacts"],"payloadSha256":payload}


def verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit):
    source_identity(commit,tree);ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit)
    P.ordinary(out,directory=True)
    require({p.name for p in out.iterdir()}=={PACKAGE,RECEIPT,CHECKSUMS,"evidence","notice-materials"},
            "Unexpected 2.3.5 test retention content")
    evidence=out/"evidence"
    candidate,inventory=P.verify_evidence(evidence,commit,tree,expected_version=VERSION)
    notices,texts=P.notice_materials(notice_source,out/"notice-materials",inventory)
    docs=P.test_docs(material_source,expected_version=VERSION)
    payload=P.package_payload(candidate,docs,notices,texts)
    package=out/PACKAGE
    P.verify_zip(package,payload)
    require(P.read_json(out/RECEIPT)==receipt(candidate,evidence,package,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit),
            "2.3.5 private test receipt differs")
    P.ordinary(out/CHECKSUMS)
    require(0<(out/CHECKSUMS).stat().st_size<=1024*1024
            and (out/CHECKSUMS).read_bytes()==P.checksum_manifest(P.safe_tree(out,{CHECKSUMS})),
            "2.3.5 private test checksums differ")


def finalize_and_pack(stage,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit):
    expected=source_identity(commit,tree);ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit)
    require(P.read_json(stage/"evidence"/"fdd-inventory.json")["source"]==expected,"Wrong source before finalizing")
    I.finalize(stage,expected_version=VERSION)
    evidence=stage/"evidence"
    candidate,inventory=P.verify_evidence(evidence,commit,tree,expected_version=VERSION)
    for v,name in I.VARIANTS.items():
        binary=stage/"binaries"/name
        require(P.sha(binary,P.MAX_BINARY)==candidate["artifacts"][v]
                and binary.stat().st_size==inventory["variants"][v]["bytes"],"Staged executable changed")
    docs=P.test_docs(material_source,expected_version=VERSION)
    selected=stage/"selected-private-notices"
    notices,texts=P.notice_materials(notice_source,selected,inventory,create=True)
    out=stage/"test-artifacts"
    require(not out.exists(),"Private test output already exists")
    out.mkdir()
    payload=P.package_payload(candidate,docs,notices,texts)
    P.write_zip(stage,out/PACKAGE,candidate,docs,notices,texts,payload)
    shutil.copytree(evidence,out/"evidence")
    shutil.copytree(selected,out/"notice-materials")
    I.write(out/RECEIPT,receipt(candidate,out/"evidence",out/PACKAGE,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit))
    (out/CHECKSUMS).write_bytes(P.checksum_manifest(P.safe_tree(out)))
    verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit)


def main():
    parser=argparse.ArgumentParser(description=__doc__);sub=parser.add_subparsers(dest="command",required=True)
    prep=sub.add_parser("prepare")
    for name in ("root","nuget-cache","sdk-root"):prep.add_argument("--"+name,type=Path,required=True)
    dev=sub.add_parser("verify-dev-report");dev.add_argument("--report",type=Path,required=True);dev.add_argument("--commit",required=True)
    pack=sub.add_parser("finalize-and-pack");verify=sub.add_parser("verify")
    for command in (pack,verify):
        for name in ("root","notice-source","material-source"):command.add_argument("--"+name,type=Path,required=True)
    for command in (prep,pack,verify):
        for name in ("commit","tree","ci-run","ci-attempt","expected-pr-number","expected-head-ref","expected-base-commit"):
            command.add_argument("--"+name,required=True)
    args=parser.parse_args()
    try:
        if args.command=="verify-dev-report":
            verify_dev_report(args.report,args.commit)
            return 0
        identity=(args.commit,args.tree,args.ci_run,args.ci_attempt,args.expected_pr_number,args.expected_head_ref,args.expected_base_commit)
        if args.command in ("prepare","finalize-and-pack"):
            # Pack only within the actual authorized same-repository runner event; the offline
            # verifier remains usable later with independently pinned source/run/PR/ref.
            event=P.read_json(Path(os.environ["GITHUB_EVENT_PATH"]))
            validate_ci_context(event,os.environ,*identity)
        if args.command=="prepare":
            I.prepare(args.root,args.nuget_cache,args.sdk_root,args.commit,args.tree,expected_version=VERSION)
        elif args.command=="finalize-and-pack":
            finalize_and_pack(args.root,args.notice_source,args.material_source,*identity)
        else:
            verify_test_artifacts(args.root,args.notice_source,args.material_source,*identity)
        return 0
    except (OSError,ValueError,TypeError,KeyError,IndexError,RuntimeError,zipfile.BadZipFile,C.ET.ParseError,C.struct.error,C.zlib.error) as exc:
        print(f"Private 2.3.5 preview evidence failed ({type(exc).__name__}); no test retention or release is authorized.",file=sys.stderr)
        return 1


if __name__=="__main__":raise SystemExit(main())
