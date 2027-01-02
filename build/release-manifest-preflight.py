#!/usr/bin/env python3
"""Offline consistency validator. Never authorizes or performs a release."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import sys

MAX_JSON = 128 * 1024
M_SCHEMA = "opti.release-manifest.v1"
R_SCHEMA = "opti.release-observation.v1"
ROLES = ("archive", "receipt", "checksums")


def need(ok, reason):
    if not ok:
        raise ValueError(reason)


def fields(obj, keys):
    need(type(obj) is dict and obj.keys() == set(keys), "object fields")


def strict(raw):
    need(type(raw) is bytes and 0 < len(raw) <= MAX_JSON, "JSON size")
    def pairs(items):
        result = {}
        for k, v in items:
            need(k not in result, "duplicate JSON key")
            result[k] = v
        return result
    return json.loads(raw.decode("utf-8"), object_pairs_hook=pairs,
                      parse_constant=lambda _: need(False, "nonfinite JSON"))


def positive(value):
    need(type(value) is int and 0 < value <= 2**63 - 1, "positive integer")


def digest(value, n=64):
    need(type(value) is str and re.fullmatch(r"[a-f0-9]{%d}" % n, value) is not None
         and value != "0"*n, "digest")


def time(value):
    # Explicit offsets only; equivalence is evaluated as an instant, not strings.
    need(type(value) is str and re.fullmatch(
        r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,6})?(?:Z|[+-]\d{2}:\d{2})", value) is not None, "timestamp")
    return datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone(timezone.utc)


def asset_map(rows, typed_ids):
    need(type(rows) is list and len(rows) == 3, "exact asset array")
    result = {}
    names, ids = set(), set()
    for row in rows:
        keys = {"role", "name", "bytes", "sha256"} | ({"id"} if typed_ids else set())
        fields(row, keys)
        role, name = row["role"], row["name"]
        need(type(role) is str and role in ROLES and role not in result, "asset role")
        need(type(name) is str and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,127}", name) is not None
             and name.casefold() not in names, "asset name")
        positive(row["bytes"])
        digest(row["sha256"])
        if typed_ids:
            positive(row["id"])
            need(row["id"] not in ids, "duplicate asset ID")
            ids.add(row["id"])
        names.add(name.casefold())
        result[role] = row
    need(result["archive"]["name"].endswith(".zip") and result["receipt"]["name"].endswith(".json")
         and result["checksums"]["name"].endswith(".txt"), "asset file kinds")
    return result


def same_payload(assets, observed):
    need(all({k: v for k, v in observed[role].items() if k != "id"} == assets[role]
             for role in ROLES), "asset payload mismatch")


def validate(raw_manifest, r, pinned_manifest_sha256):
    digest(pinned_manifest_sha256)
    need(hashlib.sha256(raw_manifest).hexdigest() == pinned_manifest_sha256, "manifest byte pin")
    m = strict(raw_manifest)
    fields(m, {"schema", "version", "tag", "disposition", "audience", "repositoryId", "source",
               "ci", "artifact", "rights", "assets", "operation", "existing"})
    need(m["schema"] == M_SCHEMA and type(m["version"]) is str and re.fullmatch(
        r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-preview\.[1-9]\d*)?", m["version"]) is not None, "version")
    need(m["tag"] == "v" + m["version"] and m["disposition"] == (
         "prerelease" if "-" in m["version"] else "stable") and m["audience"] == "public", "release identity")
    positive(m["repositoryId"])
    fields(m["source"], {"head", "tree", "base", "merge", "pr", "associationReviewSha256"})
    for k in ("head", "tree", "base", "merge"):
        digest(m["source"][k], 40)
    need(len({m["source"][k] for k in ("head", "base", "merge")}) == 3, "source ancestry pins")
    positive(m["source"]["pr"])
    digest(m["source"]["associationReviewSha256"])
    fields(m["ci"], {"runId", "attempt", "workflowId", "completedAt", "jobIds"})
    for k in ("runId", "attempt", "workflowId"):
        positive(m["ci"][k])
    need(type(m["ci"]["jobIds"]) is list and len(m["ci"]["jobIds"]) in range(1, 101), "job list")
    for job in m["ci"]["jobIds"]:
        positive(job)
    need(len(set(m["ci"]["jobIds"])) == len(m["ci"]["jobIds"]), "duplicate job ID")
    completed = time(m["ci"]["completedAt"])
    fields(m["artifact"], {"id", "bytes", "sha256", "expiresAt"})
    positive(m["artifact"]["id"])
    positive(m["artifact"]["bytes"])
    digest(m["artifact"]["sha256"])
    expiry = time(m["artifact"]["expiresAt"])
    assets = asset_map(m["assets"], False)
    fields(m["rights"], {"disposition", "audience", "archiveSha256", "receiptSha256",
                          "noticeSha256", "reviewSha256"})
    need(m["rights"]["disposition"] == "approved-for-exact-package" and m["rights"]["audience"] == m["audience"]
         and m["rights"]["archiveSha256"] == assets["archive"]["sha256"]
         and m["rights"]["receiptSha256"] == assets["receipt"]["sha256"], "rights binding")
    for k in ("noticeSha256", "reviewSha256"):
        digest(m["rights"][k])
    fields(r, {"schema", "observedAt", "repositoryId", "source", "association", "ci",
               "artifact", "tagTarget", "release", "rawAssets", "byteReadbacks"})
    need(r["schema"] == R_SCHEMA and type(r["repositoryId"]) is int and r["repositoryId"] == m["repositoryId"], "repository")
    now = time(r["observedAt"])
    need(completed <= now < expiry, "CI/artifact chronology")
    need(r["source"] == {k: m["source"][k] for k in ("head", "tree", "base", "merge")}
         and type(r["source"]) is dict, "source observation")
    fields(r["association"], {"pr", "head", "base", "merge", "tree", "reviewSha256",
                              "commitToPr", "mergeAncestryVerified"})
    expected = m["source"]
    need(type(r["association"]["pr"]) is int and r["association"]["pr"] == expected["pr"]
         and all(r["association"][k] == expected[k] for k in ("head", "base", "merge", "tree"))
         and r["association"]["reviewSha256"] == expected["associationReviewSha256"]
         and type(r["association"]["commitToPr"]) is list and len(r["association"]["commitToPr"]) == 1
         and type(r["association"]["commitToPr"][0]) is int and r["association"]["commitToPr"][0] == expected["pr"]
         and r["association"]["mergeAncestryVerified"] is True, "independent PR association")
    fields(r["ci"], {"runId", "attempt", "workflowId", "head", "base", "repositoryId", "conclusion",
                     "completedAt", "pull_requests", "jobs"})
    for k in ("runId", "attempt", "workflowId"):
        need(type(r["ci"][k]) is int and r["ci"][k] == m["ci"][k], "CI identity")
    need(type(r["ci"]["repositoryId"]) is int and r["ci"]["repositoryId"] == m["repositoryId"]
         and r["ci"]["head"] == expected["head"] and r["ci"]["base"] == expected["base"]
         and r["ci"]["conclusion"] == "success" and time(r["ci"]["completedAt"]) == completed, "CI result")
    prs = r["ci"]["pull_requests"]
    need(type(prs) is list and (not prs or (len(prs) == 1 and type(prs[0]) is int and prs[0] == expected["pr"])),
         "historical CI PR array")
    need(type(r["ci"]["jobs"]) is list and len(r["ci"]["jobs"]) == len(m["ci"]["jobIds"]), "CI job count")
    ids = set()
    for job in r["ci"]["jobs"]:
        fields(job, {"id", "conclusion"})
        positive(job["id"])
        need(job["id"] not in ids and job["conclusion"] == "success", "CI job result")
        ids.add(job["id"])
    need(ids == set(m["ci"]["jobIds"]), "CI jobs")
    fields(r["artifact"], {"id", "bytes", "sha256", "expiresAt", "expired", "runId"})
    for k in ("id", "bytes"):
        need(type(r["artifact"][k]) is int and r["artifact"][k] == m["artifact"][k], "artifact number")
    need(r["artifact"]["sha256"] == m["artifact"]["sha256"] and r["artifact"]["expired"] is False
         and type(r["artifact"]["runId"]) is int and r["artifact"]["runId"] == m["ci"]["runId"]
         and time(r["artifact"]["expiresAt"]) == expiry, "retained artifact")
    op = m["operation"]
    if op == "create":
        need(m["existing"] is None and r["tagTarget"] is None and r["release"] is None
             and type(r["rawAssets"]) is list and not r["rawAssets"]
             and type(r["byteReadbacks"]) is list and not r["byteReadbacks"], "create conflict")
    elif op in ("recover-existing-draft", "verify-published"):
        fields(m["existing"], {"releaseId", "assets"})
        positive(m["existing"]["releaseId"])
        pinned = asset_map(m["existing"]["assets"], True)
        same_payload(assets, pinned)
        fields(r["release"], {"id", "tag", "target", "draft", "prerelease", "assets"})
        need(type(r["release"]["id"]) is int and r["release"]["id"] == m["existing"]["releaseId"]
             and r["release"]["tag"] == m["tag"] and r["release"]["target"] == expected["head"]
             and r["tagTarget"] == expected["head"] and r["release"]["draft"] is (op == "recover-existing-draft")
             and r["release"]["prerelease"] is (m["disposition"] == "prerelease"), "existing release identity/state")
        for rows in (r["release"]["assets"], r["rawAssets"], r["byteReadbacks"]):
            need(asset_map(rows, True) == pinned, "existing asset identity/readback")
    else:
        need(False, "unknown operation")
    return {"status": "OFFLINE_CONSISTENCY_ONLY", "operation": op, "assetCount": 3,
            "evidenceAuthenticated": False, "artifactBytesVerified": False,
            "releaseApproved": False, "publicationAllowed": False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("observation", type=Path)
    parser.add_argument("manifest_sha256")
    args = parser.parse_args()
    try:
        # Bounded reads, no paths from untrusted JSON are opened.
        with args.manifest.open("rb") as f:
            raw = f.read(MAX_JSON + 1)
        with args.observation.open("rb") as f:
            observed = strict(f.read(MAX_JSON + 1))
        print(json.dumps(validate(raw, observed, args.manifest_sha256), sort_keys=True))
    except (ValueError, TypeError, KeyError, OSError, UnicodeError, RecursionError, OverflowError):
        print("Offline release consistency check failed.", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
