#!/usr/bin/env python3
"""Exact 2.3.5/2.4 preview private FDD evidence and test packages only. No publication or release approval."""
import argparse
import importlib.util
import os
from pathlib import Path
import shutil
import sys
import zipfile
from typing import NamedTuple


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


class StageConfig(NamedTuple):
    version: str
    head_ref: str
    base_ref: str
    base_commit: str | None
    package: str
    status: str
    schema: str
    receipt: str
    checksums: str


ORIGINAL = StageConfig(VERSION, HEAD_REF, BASE_REF, None, PACKAGE, STATUS, SCHEMA, RECEIPT, CHECKSUMS)
FEEDBACK = StageConfig(I.PRIVATE_TEST_VERSION_235_FEEDBACK,
    "dots/opti-2.3.5-feedback-preview-20261228", HEAD_REF,
    "50520c90f85e8dd526b8dd41e76d177a4a902d2b",
    "Opti-2.3.5-preview.2-private-test-win-x64-fdd.zip",
    "PRIVATE_2_3_5_PREVIEW_2_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL",
    "opti.fdd.private-test.2.3.5-preview.2.v1",
    "private-test-receipt-235-preview2.json", "TEST-235-PREVIEW2-SHA256SUMS.txt")
OPTI24 = StageConfig(I.PRIVATE_TEST_VERSION_24,
    "dots/opti-2.4.0-preview-20261228", FEEDBACK.head_ref,
    "7cf263f174696bbfb78397c5e8413934f66921ac",
    "Opti-2.4.0-preview-private-test-win-x64-fdd.zip",
    "PRIVATE_2_4_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL",
    "opti.fdd.private-test.2.4.v1",
    "private-test-receipt-24.json", "TEST-24-SHA256SUMS.txt")
OPTI24_FEEDBACK = StageConfig(I.PRIVATE_TEST_VERSION_24_FEEDBACK,
    "dots/opti-2.4.0-feedback-preview-20261229", OPTI24.head_ref,
    "e62c151bdca901c5df95445b47bffa5e91e12ad4",
    "Opti-2.4.0-preview.2-private-test-win-x64-fdd.zip",
    "PRIVATE_2_4_PREVIEW_2_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL",
    "opti.fdd.private-test.2.4-preview.2.v1",
    "private-test-receipt-24-preview2.json", "TEST-24-PREVIEW2-SHA256SUMS.txt")
OPTI24_BRAIN = StageConfig(I.PRIVATE_TEST_VERSION_24_BRAIN,
    "dots/opti-2.4.0-brain-preview3-20261229", OPTI24_FEEDBACK.head_ref,
    "5bf00b7911624afce5ebcd3b2f7c69d6923a3197",
    "Opti-2.4.0-preview.3-private-test-win-x64-fdd.zip",
    "PRIVATE_2_4_PREVIEW_3_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL",
    "opti.fdd.private-test.2.4-preview.3.v1",
    "private-test-receipt-24-preview3.json", "TEST-24-PREVIEW3-SHA256SUMS.txt")
OPTI24_DIAGNOSTICS = StageConfig(I.PRIVATE_TEST_VERSION_24_DIAGNOSTICS,
    "dots/opti-2.4.0-diagnostics-preview4-20261229", OPTI24_BRAIN.head_ref,
    "2a38019d53ca725092f6b56a30b90b980f9c3a9e",
    "Opti-2.4.0-preview.4-private-test-win-x64-fdd.zip",
    "PRIVATE_2_4_PREVIEW_4_TEST_ARTIFACT_ONLY_NOT_RELEASE_APPROVAL",
    "opti.fdd.private-test.2.4-preview.4.v1",
    "private-test-receipt-24-preview4.json", "TEST-24-PREVIEW4-SHA256SUMS.txt")
CONFIGS = (ORIGINAL, FEEDBACK, OPTI24, OPTI24_FEEDBACK, OPTI24_BRAIN, OPTI24_DIAGNOSTICS)
READONLY_PROOF_CONFIGS = (FEEDBACK, OPTI24, OPTI24_FEEDBACK, OPTI24_BRAIN, OPTI24_DIAGNOSTICS)
STRICT_24_CONFIGS = (OPTI24, OPTI24_FEEDBACK, OPTI24_BRAIN, OPTI24_DIAGNOSTICS)


def feedback_proof(evidence, expected_source, expected_ci):
    """Fixed positive receipt from actual same-head hosted Windows gate; never a frame or causal benchmark."""
    path = evidence / "workload-native-proof.json"
    require(0 < P.ordinary(path).st_size <= 4096, "Missing/oversized workload proof")
    proof = P.read_json(path)
    require(set(proof) == {"schema", "source", "ci", "passiveBrainPositive", "ownProcessCountersPositive",
                           "productionCohortAccepted", "privateResidentCoverage"}
            and proof["schema"] == "opti.windows.readonly-workload-proof.v1"
            and proof["source"] == expected_source and proof["ci"] == expected_ci
            and type(proof["ci"]["prNumber"]) is int
            and all(proof[k] is True for k in ("passiveBrainPositive", "ownProcessCountersPositive", "productionCohortAccepted"))
            and proof["privateResidentCoverage"] in ("available-on-own-process", "not-confirmed"),
            "No exact positive passive/workload read-only gate receipt")
    return proof


def source_identity(commit, tree, config=ORIGINAL):
    require(config in CONFIGS, "Unknown private stage configuration")
    return P.source_identity(commit, tree, expected_version=config.version)


def ci_identity(run, attempt, expected_pr_number, expected_head_ref, expected_base_commit, config=ORIGINAL):
    require(P.ID.fullmatch(run) and P.ID.fullmatch(attempt)
            and P.ID.fullmatch(expected_pr_number) and 0 < int(expected_pr_number) <= 2147483647
            and expected_head_ref == config.head_ref
            and P.COMMIT.fullmatch(expected_base_commit) and int(expected_base_commit,16)!=0
            and config in CONFIGS and (config.base_commit is None or expected_base_commit == config.base_commit)
            and (config not in STRICT_24_CONFIGS or attempt == "1"),
            "The exact approved Brain preview branch and positive PR/run/attempt and exact stacked base SHA are required")
    return {"runId":run, "runAttempt":attempt, "repositoryId":REPOSITORY_ID,
            "prNumber":int(expected_pr_number), "headRef":config.head_ref, "baseRef":config.base_ref, "baseSha":expected_base_commit}


def validate_ci_context(event, env, commit, tree, run, attempt, expected_pr_number, expected_head_ref, expected_base_commit, config=ORIGINAL):
    """Pure check of the trusted runner event against explicit pins, not an external authorization."""
    source_identity(commit,tree,config)
    expected=ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config)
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
            and pr["head"]["sha"]==commit and pr["head"]["ref"]==config.head_ref
            and pr["base"]["ref"]==config.base_ref and pr["base"]["sha"]==expected_base_commit,
            "Not the approved exact same-repository preview CI event")
    if config in STRICT_24_CONFIGS:
        require(env.get("RUNNER_ENVIRONMENT")=="github-hosted" and env.get("RUNNER_ARCH")=="X64"
                and attempt == "1" and event["action"] == "opened", "2.4 private stage requires a fresh hosted x64 opened PR attempt")


def verify_dev_report(path, commit, config=ORIGINAL):
    require(config in CONFIGS, "Unknown private stage configuration")
    P.verify_dev_report(path,commit,expected_version=config.version)


def receipt(candidate,evidence,package,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit, config=ORIGINAL):
    value = {"schema":config.schema,"status":config.status,"source":candidate["source"],
            "ci":ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config),
            "signature":"unsigned","nativeAcceptance":"not-executed",
            "rightsReview":"required-separate-current-candidate-review",
            "candidateSha256":P.sha(evidence/"candidate.json"),"packageName":config.package,
            "packageSha256":P.sha(package),"artifacts":candidate["artifacts"],"payloadSha256":payload}
    if config in READONLY_PROOF_CONFIGS:
        value["windowsReadOnlyProof"] = feedback_proof(evidence, candidate["source"], value["ci"])
    if config in STRICT_24_CONFIGS:
        # Preview retention is independent of the separately authorized exact own-child
        # experiment. Do not label its unreported outcome as an actual native success.
        value["closedLoopTrial"] = {"productionAvailable":False,
                                   "ownChildProof":"not-verified-by-this-stage",
                                   "gameFrameBenefit":"not-verified"}
    return value


def verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit, config=ORIGINAL):
    source_identity(commit,tree,config);ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config)
    P.ordinary(out,directory=True)
    require({p.name for p in out.iterdir()}=={config.package,config.receipt,config.checksums,"evidence","notice-materials"},
            "Unexpected 2.3.5 test retention content")
    evidence=out/"evidence"
    candidate,inventory=P.verify_evidence(evidence,commit,tree,expected_version=config.version)
    notices,texts=P.notice_materials(notice_source,out/"notice-materials",inventory)
    docs=P.test_docs(material_source,expected_version=config.version)
    payload=P.package_payload(candidate,docs,notices,texts)
    package=out/config.package
    P.verify_zip(package,payload)
    require(P.read_json(out/config.receipt)==receipt(candidate,evidence,package,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config),
            "2.3.5 private test receipt differs")
    P.ordinary(out/config.checksums)
    require(0<(out/config.checksums).stat().st_size<=1024*1024
            and (out/config.checksums).read_bytes()==P.checksum_manifest(P.safe_tree(out,{config.checksums})),
            "2.3.5 private test checksums differ")


def finalize_and_pack(stage,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit, config=ORIGINAL):
    expected=source_identity(commit,tree,config);ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config)
    require(P.read_json(stage/"evidence"/"fdd-inventory.json")["source"]==expected,"Wrong source before finalizing")
    if config in READONLY_PROOF_CONFIGS:
        feedback_proof(stage/"evidence", expected, ci_identity(run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config))
    I.finalize(stage,expected_version=config.version)
    evidence=stage/"evidence"
    candidate,inventory=P.verify_evidence(evidence,commit,tree,expected_version=config.version)
    for v,name in I.VARIANTS.items():
        binary=stage/"binaries"/name
        require(P.sha(binary,P.MAX_BINARY)==candidate["artifacts"][v]
                and binary.stat().st_size==inventory["variants"][v]["bytes"],"Staged executable changed")
    docs=P.test_docs(material_source,expected_version=config.version)
    selected=stage/"selected-private-notices"
    notices,texts=P.notice_materials(notice_source,selected,inventory,create=True)
    out=stage/"test-artifacts"
    require(not out.exists(),"Private test output already exists")
    out.mkdir()
    payload=P.package_payload(candidate,docs,notices,texts)
    P.write_zip(stage,out/config.package,candidate,docs,notices,texts,payload)
    shutil.copytree(evidence,out/"evidence")
    shutil.copytree(selected,out/"notice-materials")
    I.write(out/config.receipt,receipt(candidate,out/"evidence",out/config.package,payload,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config))
    (out/config.checksums).write_bytes(P.checksum_manifest(P.safe_tree(out)))
    verify_test_artifacts(out,notice_source,material_source,commit,tree,run,attempt,expected_pr_number,expected_head_ref,expected_base_commit,config)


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
    for command in (prep,dev,pack,verify):
        variants=command.add_mutually_exclusive_group()
        variants.add_argument("--feedback-preview", action="store_true", help="Explicit separate preview.2 test-only configuration")
        variants.add_argument("--opti24-preview", action="store_true", help="Explicit separate 2.4 test-only configuration")
        variants.add_argument("--opti24-feedback-preview", action="store_true", help="Explicit separate 2.4 preview.2 test-only configuration")
        variants.add_argument("--opti24-brain-preview", action="store_true", help="Explicit separate 2.4 preview.3 test-only configuration")
        variants.add_argument("--opti24-diagnostics-preview", action="store_true", help="Explicit separate 2.4 preview.4 test-only configuration")
    args=parser.parse_args()
    config = OPTI24_DIAGNOSTICS if args.opti24_diagnostics_preview else OPTI24_BRAIN if args.opti24_brain_preview else OPTI24_FEEDBACK if args.opti24_feedback_preview else OPTI24 if args.opti24_preview else FEEDBACK if args.feedback_preview else ORIGINAL
    try:
        if args.command=="verify-dev-report":
            verify_dev_report(args.report,args.commit,config)
            return 0
        identity=(args.commit,args.tree,args.ci_run,args.ci_attempt,args.expected_pr_number,args.expected_head_ref,args.expected_base_commit)
        if args.command in ("prepare","finalize-and-pack"):
            # Pack only within the actual authorized same-repository runner event; the offline
            # verifier remains usable later with independently pinned source/run/PR/ref.
            event=P.read_json(Path(os.environ["GITHUB_EVENT_PATH"]))
            validate_ci_context(event,os.environ,*identity,config=config)
        if args.command=="prepare":
            I.prepare(args.root,args.nuget_cache,args.sdk_root,args.commit,args.tree,expected_version=config.version)
        elif args.command=="finalize-and-pack":
            finalize_and_pack(args.root,args.notice_source,args.material_source,*identity,config=config)
        else:
            verify_test_artifacts(args.root,args.notice_source,args.material_source,*identity,config=config)
        return 0
    except (OSError,ValueError,TypeError,KeyError,IndexError,RuntimeError,zipfile.BadZipFile,C.ET.ParseError,C.struct.error,C.zlib.error) as exc:
        print(f"Private 2.3.5 preview evidence failed ({type(exc).__name__}); no test retention or release is authorized.",file=sys.stderr)
        return 1


if __name__=="__main__":raise SystemExit(main())
