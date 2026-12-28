#!/usr/bin/env python3
"""Read-only, fail-closed owner comment authorization for the FDD preview.

The event and REST responses are data. Only the trusted default-branch workflow
may obtain the authenticated PR/current-comment responses and invoke this guard.
The pure validator does not contact GitHub, dispatch, authorize legal rights,
rebuild, or publish. Existing exact CI, stage, receipt and rights gates are still
mandatory. Stage attempt checks deny reruns, not distinct new owner comments.
"""
import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

REPO = "alexkuz2014/Opti"
REPO_ID = 1449877776
OWNER = "alexkuz2014"
OWNER_ID = 75032967
PR_NUMBER = 11
VERSION = "2.2.0-preview"
SDK = "10.0.405"
MAIN = "refs/heads/main"
POLICY = "build/preview-fdd-approval.json"
PROMOTION = "build/preview-fdd-promotion-approval.json"
WORKFLOWS = {
    "stage": ".github/workflows/preview-fdd-stage.yml",
    "promote": ".github/workflows/release-fdd.yml",
}
COMMANDS = {"stage": "/opti-stage " + VERSION, "promote": "/opti-promote " + VERSION}
PRIMARY_ZIP = "Opti-2.2.0-preview-win-x64-desktop-runtime.zip"
LEGAL = {
    "LICENSES.zip", "NOTICE-MANIFEST.json", "THIRD-PARTY-NOTICES.md",
    "PRIVACY-NOTICE.txt", "RELEASE-NOTES.md",
}
PUBLIC_ASSETS = LEGAL | {
    PRIMARY_ZIP, "Opti-2.2.0-preview-ordinary-win-x64.zip",
    "Opti-2.2.0-preview-dev-win-x64.zip", "SHA256SUMS.txt",
    "ZIP-SHA256SUMS.txt", "RELEASE-SHA256SUMS.txt",
}
SHA = re.compile(r"[0-9a-f]{40}\Z")
HASH = re.compile(r"[0-9a-f]{64}\Z")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}\Z")
ID = re.compile(r"[1-9][0-9]{0,18}\Z")
REF = re.compile(r"[A-Za-z0-9][A-Za-z0-9._/-]{0,127}\Z")
UTC = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\Z")
MAX_JSON = 4 * 1024**2
API = "https://api.github.com/repos/" + REPO


class Denied(ValueError):
    """Fixed diagnostic only; never report untrusted payload strings."""


def need(ok, explanation):
    if not ok:
        raise Denied(explanation)


def obj(value):
    need(type(value) is dict, "Missing or invalid object")
    return value


def text(value, pattern):
    return type(value) is str and pattern.fullmatch(value) is not None


def number(value, expected):
    return type(value) is int and value == expected


def canonical_id(value):
    return type(value) is int and text(str(value), ID)


def utc(value):
    need(text(value, UTC), "Missing canonical UTC time")
    try:
        return datetime.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
    except ValueError:
        raise Denied("Invalid UTC time") from None


def owner(value):
    value = obj(value)
    need(number(value.get("id"), OWNER_ID) and value.get("login") == OWNER
         and value.get("type") == "User", "Exact owner identity required")


def repository(value):
    value = obj(value)
    need(number(value.get("id"), REPO_ID) and value.get("full_name") == REPO
         and value.get("fork") is False and value.get("private") is False,
         "Exact public same-repository identity required")
    owner(value.get("owner"))


def runner_gate(runner, command, event_name):
    need(command in COMMANDS, "Unknown requested workflow command")
    need(runner.get("GITHUB_EVENT_NAME") == event_name
         and runner.get("GITHUB_REPOSITORY") == REPO
         and runner.get("GITHUB_REPOSITORY_ID") == str(REPO_ID)
         and runner.get("GITHUB_REPOSITORY_OWNER") == OWNER
         and runner.get("GITHUB_REPOSITORY_OWNER_ID") == str(OWNER_ID)
         and runner.get("GITHUB_SERVER_URL") == "https://github.com"
         and runner.get("GITHUB_API_URL") == "https://api.github.com",
         "Wrong runner event or repository")
    need(runner.get("GITHUB_REF") == MAIN and
         runner.get("GITHUB_WORKFLOW_REF") == f"{REPO}/{WORKFLOWS[command]}@{MAIN}"
         and text(runner.get("GITHUB_SHA"), SHA)
         and runner.get("GITHUB_WORKFLOW_SHA") == runner["GITHUB_SHA"],
         "Wrong default-branch workflow identity")
    need(runner.get("GITHUB_ACTOR") == OWNER and runner.get("GITHUB_ACTOR_ID") == str(OWNER_ID)
         and runner.get("GITHUB_TRIGGERING_ACTOR") == OWNER
         and runner.get("GITHUB_RUN_ATTEMPT") == "1"
         and text(runner.get("GITHUB_RUN_ID"), ID),
         "Only the exact owner and an initial run are allowed")



def manual_ci_event_gate(event, runner, now=None):
    """Owner workflow_dispatch for the already-retained CI artifact, never a build trigger."""
    runner_gate(runner, "promote", "workflow_dispatch")
    event=obj(event)
    repository(event.get("repository"))
    need(event["repository"].get("default_branch")=="main" and event.get("ref") in ("main",MAIN)
         and event.get("action") is None, "Wrong manual default-branch event")
    owner(event.get("sender"))
    inputs=obj(event.get("inputs"))
    required={"expected_commit":SHA,"staging_run_id":ID,"staging_artifact_id":ID,
              "staging_artifact_digest":DIGEST,"expected_zip_sha256":HASH}
    need(set(inputs)==set(required) and all(text(inputs[k],pattern) for k,pattern in required.items()),
         "Exact manual promotion inputs required")
    # workflow_dispatch has no comment timestamp. The authenticated current closed/merged PR
    # and actual clean Git ancestry prove the reviewed source as of this manual owner request.
    return now if now is not None else datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None)


def event_gate(event, current_comment, runner, command):
    runner_gate(runner,command,"issue_comment")
    event = obj(event)
    need(event.get("action") == "created", "Only a newly created comment is allowed")
    repo = obj(event.get("repository"))
    repository(repo)
    need(repo.get("default_branch") == "main", "Unexpected default branch")
    owner(event.get("sender"))
    issue = obj(event.get("issue"))
    need(number(issue.get("number"), PR_NUMBER) and issue.get("state") == "closed"
         and obj(issue.get("pull_request")).get("url") == f"{API}/pulls/{PR_NUMBER}",
         "Only the closed reviewed pull request is allowed")
    comment = obj(event.get("comment"))
    current = obj(current_comment)
    need(canonical_id(comment.get("id")) and number(current.get("id"), comment["id"]),
         "Current comment identity differs")
    for record in (comment, current):
        owner(record.get("user"))
        need(record.get("author_association") == "OWNER"
             and record.get("body") == COMMANDS[command]
             and record.get("issue_url") == f"{API}/issues/{PR_NUMBER}",
             "Exact owner command on the reviewed pull request required")
        created = utc(record.get("created_at"))
        need(record.get("updated_at") == record["created_at"], "Edited comment is not allowed")
    need(current["created_at"] == comment["created_at"], "Comment changed since creation")
    return utc(comment["created_at"])


def policy_gate(policy):
    p = obj(policy)
    need(number(p.get("schema"), 2) and p.get("status") == "APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION",
         "Explicit reviewed FDD distribution policy required")
    source = obj(p.get("source"))
    need(set(source) == {"commit", "tree", "version", "sdk"}
         and text(source.get("commit"), SHA) and text(source.get("tree"), SHA)
         and source.get("version") == VERSION and source.get("sdk") == SDK,
         "Invalid reviewed source identity")
    ref = p.get("reviewedHeadRef")
    need(text(ref, REF) and not ref.startswith("refs/") and not ref.endswith(("/", ".lock"))
         and ".." not in ref and "//" not in ref and ref != "main",
         "Invalid exact reviewed pull request head ref")
    ci = obj(p.get("ci"))
    need(set(ci) == {"runId", "runAttempt", "artifactId", "artifactDigest"}
         and all(text(ci.get(k), ID) for k in ("runId", "runAttempt", "artifactId"))
         and text(ci.get("artifactDigest"), DIGEST),
         "Invalid exact reviewed CI identity")
    artifacts = obj(p.get("artifacts"))
    need(set(artifacts) == {"ordinary", "dev"} and all(text(v, HASH) for v in artifacts.values())
         and text(p.get("candidateSha256"), HASH),
         "Invalid reviewed candidate digests")
    files = obj(p.get("distributionFiles"))
    need(set(files) == LEGAL, "Incomplete reviewed distribution files")
    for name in LEGAL:
        row = obj(files[name])
        need(row.get("path") == f"fdd-notice-materials/{name}" and text(row.get("sha256"), HASH),
             "Invalid reviewed distribution document")
    review = obj(p.get("rightsReview"))
    reviewer = review.get("reviewer")
    need(type(reviewer) is str and 3 <= len(reviewer.strip()) <= 256, "Missing recorded reviewer")
    utc(review.get("reviewedUtc"))
    for name in ("decisionReferences", "exactPackageDecisions", "licenseTexts"):
        need(bool(obj(review.get(name))), "Incomplete recorded review references")
    return source, ci


def pr_gate(pr, policy, source, comment_created):
    pr = obj(pr)
    need(number(pr.get("number"), PR_NUMBER) and pr.get("url") == f"{API}/pulls/{PR_NUMBER}"
         and pr.get("state") == "closed" and pr.get("merged") is True
         and pr.get("author_association") == "OWNER",
         "Authenticated merged reviewed pull request required")
    owner(pr.get("user"))
    need(utc(pr.get("merged_at")) <= comment_created, "Command predates reviewed merge")
    head, base = obj(pr.get("head")), obj(pr.get("base"))
    repository(head.get("repo"))
    repository(base.get("repo"))
    need(head.get("ref") == policy["reviewedHeadRef"] and head.get("sha") == source["commit"]
         and base.get("ref") == "main", "Reviewed PR head or base differs")
    need(text(pr.get("merge_commit_sha"), SHA), "Missing verified merge commit")
    return pr["merge_commit_sha"]


def promotion_gate(promotion, source, ci, policy_sha, control, proof):
    promotion = obj(promotion)
    need(set(promotion) == {
        "schema", "status", "source", "distributionPolicySha256", "retentionControlCommit",
        "stageEvent", "stageRunId", "stageAttempt", "stageArtifactId", "stageArtifactDigest",
        "primaryZipSha256", "publicAssets",
    } and number(promotion.get("schema"), 1)
         and promotion.get("status") == "APPROVED_EXACT_FDD_PROMOTION"
         and promotion.get("source") == source
         and promotion.get("distributionPolicySha256") == policy_sha,
         "Separate exact promotion approval required")
    retention = promotion.get("retentionControlCommit")
    need(text(retention, SHA) and retention != control
         and proof.get("controlParents") == [retention]
         and proof.get("promotionChanges") == [["A", PROMOTION]],
         "Promotion must be the sole manifest addition to the retained control commit")
    stage_event = promotion.get("stageEvent")
    need(stage_event in ("issue_comment", "workflow_dispatch", "pull_request")
         and all(text(promotion.get(k), ID) for k in ("stageRunId", "stageAttempt", "stageArtifactId"))
         and text(promotion.get("stageArtifactDigest"), DIGEST), "Missing exact retention identity")
    if stage_event == "pull_request":
        # The retained pack belongs to the reviewed exact-source CI attempt, not
        # an inferred recent run or the evidence artifact. The trusted workflow
        # independently verifies the actual run/head, artifact and approved bytes.
        need(promotion["stageRunId"] == ci["runId"] and promotion["stageAttempt"] == ci["runAttempt"]
             and promotion["stageArtifactId"] != ci["artifactId"]
             and promotion["stageArtifactDigest"] != ci["artifactDigest"],
             "Retained CI pack must be distinct and match the exact reviewed CI attempt")
    else:
        need(promotion["stageAttempt"] == "1", "Only the initial explicit retention attempt is allowed")
    assets = obj(promotion.get("publicAssets"))
    need(set(assets) == PUBLIC_ASSETS and all(text(v, HASH) for v in assets.values())
         and promotion.get("primaryZipSha256") == assets[PRIMARY_ZIP],
         "Missing exact reviewed public asset hashes")
    return {
        "retentionControlCommit": retention, "stageEvent": promotion["stageEvent"],
        "stageRunId": promotion["stageRunId"], "stageAttempt": promotion["stageAttempt"],
        "stageArtifactId": promotion["stageArtifactId"], "stageArtifactDigest": promotion["stageArtifactDigest"],
        "primaryZipSha256": assets[PRIMARY_ZIP], "publicAssets": dict(assets),
    }


def validate(event, pr, current_comment, runner, policy, policy_sha, promotion, proof, command, manual=False, manual_now=None):
    """Pure check of authenticated responses, trusted policy and local Git proof.

    The proof must be obtained from the actual control checkout by the caller.
    Use collect_git_proof in this module rather than constructing it from event data.
    """
    need(not manual or command=="promote", "Manual CI reuse only supports promotion")
    when = manual_ci_event_gate(event,runner,manual_now) if manual else event_gate(event, current_comment, runner, command)
    source, ci = policy_gate(policy)
    merge = pr_gate(pr, policy, source, when)
    control = runner["GITHUB_SHA"]
    proof = obj(proof)
    need(text(policy_sha, HASH), "Invalid committed distribution policy digest")
    need(proof.get("controlCommit") == control
         and proof.get("sourceCommit") == source["commit"] and proof.get("sourceTree") == source["tree"]
         and proof.get("mergeCommit") == merge and proof.get("mergeTree") == source["tree"]
         and proof.get("sourceAncestorOfMerge") is True and proof.get("mergeAncestorOfControl") is True
         and proof.get("cleanControl") is True, "Exact reviewed source/merge tree is not on trusted main")
    result = {
        "command": command, "sourceCommit": source["commit"], "sourceTree": source["tree"],
        "ciRunId": ci["runId"], "ciRunAttempt": ci["runAttempt"],
        "ciArtifactId": ci["artifactId"], "ciArtifactDigest": ci["artifactDigest"],
        "distributionPolicySha256": policy_sha, "retentionControlCommit": control,
        "stageEvent": "issue_comment",
    }
    if command == "stage":
        need(promotion is None and proof.get("promotionExists") is False,
             "Do not retain after a promotion approval exists")
    else:
        need(proof.get("promotionExists") is True, "No committed promotion manifest")
        result.update(promotion_gate(promotion, source, ci, policy_sha, control, proof))
        if manual:
            need(result["stageEvent"]=="pull_request" and event["inputs"]=={
                "expected_commit":result["sourceCommit"],"staging_run_id":result["stageRunId"],
                "staging_artifact_id":result["stageArtifactId"],"staging_artifact_digest":result["stageArtifactDigest"],
                "expected_zip_sha256":result["primaryZipSha256"]},
                "Manual request does not match the reviewed retained CI package")
    return result


def decode(raw):
    need(len(raw) <= MAX_JSON, "JSON input outside fixed size bound")
    def unique(rows):
        value = dict(rows)
        need(len(value) == len(rows), "Duplicate JSON fields")
        return value
    def bad_constant(_):
        raise Denied("Non-finite JSON value")
    try:
        return obj(json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique, parse_constant=bad_constant))
    except (UnicodeError, json.JSONDecodeError, RecursionError):
        raise Denied("Invalid JSON input") from None


def read_json(path):
    need(path.is_file() and not path.is_symlink() and path.stat().st_size <= MAX_JSON,
         "Missing or invalid JSON input file")
    with path.open("rb") as stream:
        return decode(stream.read(MAX_JSON + 1))


def git_result(repo, *args):
    # Only fixed commands, fixed paths and already validated hex commit IDs reach Git; no shell, network or credentials.
    # The supplied path is the trust boundary; inherited repository overrides must
    # not redirect proof to a different index, worktree or object store.
    env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    env.update(GIT_TERMINAL_PROMPT="0", GIT_OPTIONAL_LOCKS="0", GIT_NO_REPLACE_OBJECTS="1",
               GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull)
    return subprocess.run(["git", "-C", str(repo), *args], env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30, check=False)


def git(repo, *args):
    result = git_result(repo, *args)
    need(result.returncode == 0 and len(result.stdout) <= MAX_JSON, "Trusted Git proof unavailable")
    return result.stdout


def git_sha(repo, ref):
    value = git(repo, "rev-parse", "--verify", ref).decode("ascii").strip()
    need(text(value, SHA), "Invalid trusted Git identity")
    return value


def tracked_json(repo, commit, path, required):
    entry = git(repo, "ls-tree", commit, "--", path)
    if not entry:
        need(not required, "Required committed policy file absent")
        return None, None
    need(re.fullmatch(rb"100644 blob [0-9a-f]{40}\t" + re.escape(path.encode("ascii")) + rb"\n", entry) is not None,
         "Policy must be a committed regular non-executable JSON file")
    raw = git(repo, "show", f"{commit}:{path}")
    return decode(raw), hashlib.sha256(raw).hexdigest()


def ancestor(repo, old, new):
    need(text(old, SHA) and text(new, SHA), "Invalid ancestry identity")
    result = git_result(repo, "merge-base", "--is-ancestor", old, new)
    need(result.returncode in (0, 1), "Trusted Git ancestry unavailable")
    return result.returncode == 0


def collect_git_proof(repo, control, source, merge, promotion):
    need(all(text(s, SHA) for s in (control, source, merge)), "Invalid Git proof input")
    actual = git_sha(repo, "HEAD^{commit}")
    clean = git(repo, "status", "--porcelain", "--untracked-files=normal") == b""
    need(actual == control and clean, "Trusted control checkout is not the clean event commit")
    proof = {
        "controlCommit": actual, "cleanControl": clean,
        "sourceCommit": git_sha(repo, source + "^{commit}"), "sourceTree": git_sha(repo, source + "^{tree}"),
        "mergeCommit": git_sha(repo, merge + "^{commit}"), "mergeTree": git_sha(repo, merge + "^{tree}"),
        "sourceAncestorOfMerge": ancestor(repo, source, merge),
        "mergeAncestorOfControl": ancestor(repo, merge, control),
        "promotionExists": promotion is not None,
    }
    if promotion is not None:
        retention = obj(promotion).get("retentionControlCommit")
        need(text(retention, SHA), "Invalid retained control identity")
        row = git(repo, "rev-list", "--parents", "-n", "1", control).decode("ascii").strip().split()
        need(row and row[0] == control and all(text(v, SHA) for v in row), "Invalid control parent proof")
        proof["controlParents"] = row[1:]
        # Exact sole addition; raw changed paths are not returned or logged.
        changes = git(repo, "diff", "--name-status", "--no-renames", retention, control, "--")
        proof["promotionChanges"] = [["A", PROMOTION]] if changes == f"A\t{PROMOTION}\n".encode() else []
    return proof


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--event", type=Path, required=True)
    parser.add_argument("--pr", type=Path, required=True)
    parser.add_argument("--comment", type=Path)
    parser.add_argument("--manual-ci-promote",action="store_true")
    parser.add_argument("--repo", type=Path, required=True)
    parser.add_argument("--command", choices=tuple(COMMANDS), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        event, pr = read_json(args.event), read_json(args.pr)
        runner = os.environ
        need((args.manual_ci_promote and args.command=="promote" and args.comment is None) or
             (not args.manual_ci_promote and args.comment is not None), "Exact authorization mode required")
        comment=None if args.manual_ci_promote else read_json(args.comment)
        when=manual_ci_event_gate(event,runner) if args.manual_ci_promote else event_gate(event,comment,runner,args.command)
        control = runner["GITHUB_SHA"]
        need(git_sha(args.repo, "HEAD^{commit}") == control
             and git(args.repo, "status", "--porcelain", "--untracked-files=normal") == b"",
             "Trusted control checkout is not the clean event commit")
        policy, policy_sha = tracked_json(args.repo, control, POLICY, True)
        promotion, _ = tracked_json(args.repo, control, PROMOTION, False)
        source, _ = policy_gate(policy)
        merge = pr_gate(pr, policy, source, when)
        proof = collect_git_proof(args.repo, control, source["commit"], merge, promotion)
        result = validate(event, pr, comment, runner, policy, policy_sha, promotion, proof, args.command,manual=args.manual_ci_promote,manual_now=when)
        need(not args.output.resolve().is_relative_to(args.repo.resolve()), "Use a fresh output outside the checkout")
        with args.output.open("x", encoding="utf-8", newline="\n") as out:
            json.dump(result, out, sort_keys=True, separators=(",", ":"))
            out.write("\n")
        return 0
    except Denied as exc:
        print("Denied: " + str(exc), file=sys.stderr)
    except (OSError, ValueError, TypeError, KeyError, UnicodeError, subprocess.SubprocessError):
        print("Denied: trusted input or Git proof unavailable", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
