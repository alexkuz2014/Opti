#!/usr/bin/env python3
"""Fail-closed exact-byte promotion gate; requires separately reviewed checked-in rights evidence."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import sys
import zipfile

VERSION = "2.2.0-preview"
ARTIFACTS = {"Opti.exe", "Opti.Dev.exe", "opti-cli.exe"}
LEGAL = {"LICENSES.zip", "TERMS.txt", "PRIVACY-NOTICE.txt"}
PACKAGE = "Opti-2.2.0-preview.zip"
H = re.compile(r"[0-9a-f]{64}\Z")
C = re.compile(r"[0-9a-f]{40}\Z")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def json_read(path):
    def unique(rows):
        value = dict(rows)
        require(len(value) == len(rows), "Duplicate JSON fields")
        return value
    return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)


def sha(path):
    require(path.is_file() and not path.is_symlink(), "Missing/linked review or distribution file")
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def relative(root, name):
    require(isinstance(name, str) and name and not any(x in ("", ".", "..") for x in name.split("/"))
            and not any(ch in name for ch in "\\:\0"), "Unexpected relative file name")
    path = root.joinpath(*name.split("/"))
    require(path.resolve().is_relative_to(root.resolve()) and not path.is_symlink(), "Path escaped approved root")
    return path


def references(items, keys):
    require(isinstance(items, dict) and set(items) == set(keys)
            and all(isinstance(v, str) and len(v.strip()) >= 8 for v in items.values()), "Reviewed reference coverage incomplete")


def check_policy(policy_path, evidence, expected_commit):
    # This file MUST come from the trusted control/main checkout, not workflow inputs, candidate PR or downloaded artifact.
    require(C.fullmatch(expected_commit), "Invalid source commit")
    policy = json_read(policy_path)
    candidate_path = evidence / "candidate.json"
    candidate = json_read(candidate_path)
    require(policy.get("status") == "APPROVED_EXACT_PREVIEW_DISTRIBUTION" and policy.get("schema") == 1,
            "Missing explicit reviewed distribution policy")
    require(policy.get("candidateSha256") == sha(candidate_path) and H.fullmatch(policy["candidateSha256"]), "Candidate review digest mismatches")
    source = candidate["source"]
    require(policy.get("source") == source and source["commit"] == expected_commit and C.fullmatch(source["tree"])
            and source["version"] == VERSION and source["sdk"] == "10.0.405"
            and source["flags"] == {"OptiBlockUnsafeLegacyEtw": True, "OptiIncludeExperimentalCapture": True,
                                    "OptiPublicUpdateChannel": False, "OptiNativeCaptureAvailable": False}, "Source/flags not exact")
    require(candidate.get("status") == "BLOCKED_PENDING_RIGHTS_REVIEW" and candidate.get("signature") == "unsigned"
            and candidate["nativeAcceptance"] == "not-executed", "Unexpected candidate claims")
    artifacts = candidate["artifacts"]
    require(set(artifacts) == ARTIFACTS and all(H.fullmatch(x) for x in artifacts.values()) and policy.get("artifacts") == artifacts,
            "Artifact hash review differs")
    declared = candidate["evidenceFiles"]
    seen = {p.relative_to(evidence).as_posix() for p in evidence.rglob("*") if p.is_file()} - {"candidate.json"}
    require(set(declared) == seen and all(H.fullmatch(h) and sha(relative(evidence, n)) == h for n, h in declared.items()), "Evidence files differ")
    review = json_read(evidence / "composition/review.json")
    require(review.get("status") == "BLOCKED_PENDING_REVIEW" and {a["name"]: a["sha256"] for a in review["artifacts"]} == artifacts,
            "Composition review not bound to exact executables")
    bundle = json_read(evidence / "bundle-inputs.json")
    require(set(bundle) == {"ordinary", "dev", "cli"} and all(x["allMembersMatched"] is True for x in bundle.values()),
            "Unmatched build input/member hashes; distribution blocked")
    reviewed = policy["rightsReview"]
    require(isinstance(reviewed.get("reviewer"), str) and len(reviewed["reviewer"].strip()) >= 3
            and re.fullmatch(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z", reviewed.get("reviewedUtc", "")), "Missing independent reviewer record")
    references(reviewed["decisionReferences"], {
        "projectRedistributionAuthority", "allRuntimeAndSingleFileHostTerms", "windowsSdkRedistributionTerms",
        "endUserAgreementMechanism", "privacyAndThirdPartyNotices", "exactByteMapping", "unsignedPreviewAcceptance",
    })
    references(reviewed["resolvedOpenChecks"], review["openChecks"])
    references(reviewed["exactPackageDecisions"], [p["purl"] for p in review["packages"]])
    legal = policy["distributionFiles"]
    require(set(legal) == LEGAL, "Complete reviewed notice/terms distribution files are required")
    legal_paths = {}
    for name, row in legal.items():
        require(row["path"].startswith("reviewed-distribution/") and H.fullmatch(row["sha256"]), "Distribution document not in trusted policy directory")
        doc = relative(policy_path.parent, row["path"])
        require(sha(doc) == row["sha256"] and 0 < doc.stat().st_size <= 64 * 1024**2, "Distribution document differs")
        legal_paths[name] = doc
    check_legal_archive(legal_paths, review)
    # The reviewed policy and references are a procedural gate, not software-generated legal clearance.
    return candidate, legal_paths


def text_document(raw):
    require(0 < len(raw) <= 2 * 1024**2, "Empty or oversized legal text")
    encoding = "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
    value = raw.decode(encoding)
    require(bool(value.strip()) and "\0" not in value, "Invalid legal text")


def check_legal_archive(legal, review):
    for name in ("TERMS.txt", "PRIVACY-NOTICE.txt"):
        text_document(legal[name].read_bytes())
    # Verify the reviewed archive includes all exact package documents found by the composer. Missing upstream
    # license texts are not synthesized: a reviewer must supply original component/version-specific documents.
    with zipfile.ZipFile(legal["LICENSES.zip"]) as z:
        documents = {}
        for entry in z.infolist():
            name = entry.filename
            if entry.is_dir(): continue
            require(len(documents) < 1024 and all(re.fullmatch(r"[A-Za-z0-9._ +()-]+", part) is not None and part not in {".", ".."}
                for part in name.split("/")) and name.casefold() not in documents and (entry.external_attr >> 16) & 0xF000 != 0xA000
                and 0 < entry.file_size <= 2 * 1024**2 and Path(name).suffix.lower() in {"", ".txt", ".md", ".rst", ".html", ".htm"}, "Unsafe legal archive")
            raw = z.read(entry); text_document(raw)
            documents[name.casefold()] = hashlib.sha256(raw).hexdigest()
        require({"terms/microsoft-dotnet-library.txt", "terms/microsoft-windows-sdk.txt"} <= documents.keys(), "Separate Microsoft terms missing")
        for package in review["packages"]:
            entries = package["documents"]
            for doc in entries:
                require(documents.get(doc["path"].casefold()) == doc["sha256"], "Exact packaged notice/license omitted or changed")
            if not any(d["kind"] == "license-text" for d in entries):
                prefix = f"licenses/{package['name'].lower()}/{package['version'].lower()}/"
                require(any(n.startswith(prefix) for n in documents), "Missing reviewed component/version license text")


def digest_member(archive, name):
    row = archive.getinfo(name)
    require(0 < row.file_size <= 256 * 1024**2 and (row.external_attr >> 16) & 0xF000 != 0xA000, "Unsafe distribution member")
    with archive.open(row) as entry:
        return hashlib.file_digest(entry, "sha256").hexdigest()


def expected_members(candidate, evidence, legal):
    files = dict(candidate["artifacts"])
    files.update({name: sha(path) for name, path in legal.items()})
    for name in ("SHA256SUMS.txt", "RELEASE-NOTES.md", "THIRD-PARTY-NOTICES.md"):
        files[name] = sha(evidence / name)
    return files


def prepare(policy, stage, out, commit):
    evidence = stage / "evidence"
    candidate, legal = check_policy(policy, evidence, commit)
    require(not out.exists(), "Reviewed staging destination exists")
    for name, digest in candidate["artifacts"].items():
        require(sha(stage / "binaries" / name) == digest, "Tested artifact bytes differ")
    out.mkdir()
    # No naked public EXEs: reviewed terms and exact license files accompany all executables in the ZIP.
    archive_path = out / PACKAGE
    with zipfile.ZipFile(archive_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=1) as archive:
        for name in sorted(ARTIFACTS): archive.write(stage / "binaries" / name, name)
        for name, path in sorted(legal.items()): archive.write(path, name)
        for name in ("SHA256SUMS.txt", "RELEASE-NOTES.md", "THIRD-PARTY-NOTICES.md"): archive.write(evidence / name, name)
    shutil.copytree(evidence, out / "evidence")
    (out / "release.json").write_text(json.dumps({"sourceCommit": commit, "policySha256": sha(policy),
        "candidateSha256": sha(evidence / "candidate.json"), "archiveSha256": sha(archive_path), "archiveName": PACKAGE},
        sort_keys=True, indent=2) + "\n", encoding="utf-8")
    (out / "ZIP-SHA256SUMS.txt").write_text(f"{sha(archive_path)}  {PACKAGE}\n", encoding="utf-8")
    verify(policy, out, commit)


def verify(policy, reviewed, commit):
    evidence = reviewed / "evidence"
    candidate, legal = check_policy(policy, evidence, commit)
    release = json_read(reviewed / "release.json")
    archive_path = reviewed / PACKAGE
    wanted = {"sourceCommit": commit, "policySha256": sha(policy), "candidateSha256": sha(evidence / "candidate.json"),
              "archiveSha256": sha(archive_path), "archiveName": PACKAGE}
    require(release == wanted, "Reviewed staging provenance differs")
    require((reviewed / "ZIP-SHA256SUMS.txt").read_text(encoding="utf-8") == f"{wanted['archiveSha256']}  {PACKAGE}\n", "ZIP checksum differs")
    allowed = expected_members(candidate, evidence, legal)
    with zipfile.ZipFile(archive_path) as archive:
        names = archive.namelist()
        require(len(names) == len(set(names)) and set(names) == set(allowed), "Unexpected or duplicate archive entries")
        require(all(digest_member(archive, name) == digest for name, digest in allowed.items()), "Reviewed ZIP content changed")
    require({p.name for p in reviewed.iterdir()} == {PACKAGE, "release.json", "ZIP-SHA256SUMS.txt", "evidence"}, "Unexpected staged payload")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("command", choices=("prepare", "verify"))
    p.add_argument("--policy", type=Path, required=True)
    p.add_argument("--commit", required=True)
    p.add_argument("--stage", type=Path)
    p.add_argument("--reviewed", type=Path, required=True)
    a = p.parse_args()
    try:
        if a.command == "prepare": prepare(a.policy, a.stage, a.reviewed, a.commit)
        else: verify(a.policy, a.reviewed, a.commit)
        print("Exact reviewed staging evidence and distribution bytes verified; no upload or release performed by this tool.")
        return 0
    except (OSError, UnicodeError, ValueError, KeyError, TypeError, zipfile.BadZipFile) as exc:
        print(f"Distribution gate blocked ({type(exc).__name__}); no publication authorized.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
