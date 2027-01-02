"""Offline, non-publishing candidate check. Caller must independently authenticate pins.

This module cannot authenticate GitHub, a TRX producer, an owner, or permissions.
Matching a supplied pin is necessary, never release authorization.
"""
import hashlib
import io
import json
import re
import zipfile

STATUS = "STABLE_CANDIDATE_ONLY_NOT_RELEASE_APPROVAL"
VERSION = "2.4.1"
REQUIRED = {"metadata-ordinary.json", "metadata-dev.json", "smoke.json",
            "qualification.json",
            "fdd-inventory.json"}
PACKAGE = {"Opti.exe", "Opti.Dev.exe", "NOTICE-MANIFEST.json",
           "THIRD-PARTY-NOTICES.md", "SHA256SUMS.txt", "START-HERE.txt", "PRIVACY-NOTICE.txt", "RELEASE-NOTES.md"}
COVERAGE = "Unknown Available Partial Unavailable Failed LimitReached BudgetElapsed Busy".split()


def need(condition, reason):
    if not condition:
        raise ValueError(reason)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def exact(obj, expected, reason):
    need(type(obj) is dict and obj.keys() == set(expected), reason)


def hex_value(value, length):
    return type(value) is str and re.fullmatch("[0-9a-f]{%d}" % length, value) is not None


def strict_json(data):
    def pairs(items):
        result = {}
        for key, value in items:
            need(key not in result, "duplicate JSON key")
            result[key] = value
        return result
    need(type(data) is bytes and 0 < len(data) <= 4 * 1024 * 1024, "JSON extent")
    return json.loads(data, object_pairs_hook=pairs, parse_constant=lambda _: need(False, "nonfinite JSON"))


def match_source(source):
    exact(source, {"commit", "tree", "sdk", "version"}, "source schema")
    need(hex_value(source["commit"], 40) and hex_value(source["tree"], 40)
         and source["version"] == VERSION and source["sdk"] == "10.0.405", "source identity")


def match_ci(ci):
    exact(ci, {"repositoryId", "runId", "runAttempt", "controlCommit", "controlTree"}, "CI schema")
    need(ci["repositoryId"] == "1449877776" and ci["runAttempt"] == "1" and
         all(type(ci[k]) is str and re.fullmatch("[1-9][0-9]{0,19}", ci[k]) for k in ("repositoryId", "runId", "runAttempt"))
         and hex_value(ci["controlCommit"], 40) and hex_value(ci["controlTree"], 40), "CI identity")


def verify_metadata(metadata, source, variant):
    exact(metadata, {"variant", "version", "sourceRevisionId", "assemblies"}, "metadata schema")
    need(metadata["variant"] == variant and metadata["version"] == VERSION
         and metadata["sourceRevisionId"] == source["commit"], "metadata identity")
    a = metadata["assemblies"]
    exact(a, {"Opti", "Opti.Measure", "Opti.Workflow"}, "assembly composition")
    info = VERSION + "+" + source["commit"]
    need(a["Opti"] == {
        "InformationalVersion": info, "OptiSourceRevisionId": source["commit"],
        "OptiDevBuild": "true" if variant == "dev" else "false",
        "OptiLegacyDevRawExportEnabled": "false", "OptiLegacyEtwBlocked": "true",
        "OptiExperimentalNativeControlCompiledIn": "false", "OptiIncludeExperimentalCapture": "false",
        "OptiNativeCaptureAvailable": "false", "OptiPublicUpdateChannel": "false"
    }, "application metadata hard-off")
    need(a["Opti.Measure"] == {"InformationalVersion": info}
         and a["Opti.Workflow"] == {"InformationalVersion": info, "OptiPublicUpdateChannel": "false",
                                   "OptiIncludeExperimentalCapture": "false"}, "workflow metadata hard-off")


def verify_qualification(q, source, ci):
    # Exact workflow dependencies, not caller-supplied native hardware positive markers.
    # Actual CI job identity and typed native results must be authenticated separately.
    exact(q, {"source", "ci", "verifyResult", "nativeResult", "nativeCoverage"}, "qualification schema")
    need(q["source"] == source and q["ci"] == ci and
         q["verifyResult"] == "success" and q["nativeResult"] == "success" and
         q["nativeCoverage"] == "typed-results-reviewed-separately", "qualification scope")


def verify_candidate_bytes(pins, evidence_bytes, package_bytes):
    """Pure byte consistency check, usable before retention; never establishes CI authority.

    This inner check accepts locally computed hashes for consistency only. The external
    verify_candidate entry additionally requires independently acquired artifact identity.
    Neither establishes authority or approves release.
    """
    exact(pins, {"source", "ci", "evidenceSha256", "packageSha256"}, "external pin schema")
    source, ci, hashes = pins["source"], pins["ci"], pins["evidenceSha256"]
    match_source(source)
    match_ci(ci)
    exact(hashes, REQUIRED, "external evidence pins")
    exact(evidence_bytes, REQUIRED, "evidence files")
    need(all(hex_value(h, 64) and digest(evidence_bytes[k]) == h for k, h in hashes.items()), "evidence hash")
    need(type(package_bytes) is bytes and 0 < len(package_bytes) <= 50 * 1024 * 1024
         and hex_value(pins["packageSha256"], 64) and digest(package_bytes) == pins["packageSha256"], "package pin")
    e = {k: strict_json(v) for k, v in evidence_bytes.items()}
    for variant in ("ordinary", "dev"):
        verify_metadata(e["metadata-" + variant + ".json"], source, variant)
    s = e["smoke.json"]
    exact(s, {"source", "ci", "ordinarySha256", "devSha256", "ordinaryHiddenUiPassed", "devHiddenUiPassed",
              "desktopRuntimeVerified", "devSyntheticReportPassed", "ordinaryDevReportRefused",
              "nativeCaptureRan"}, "smoke schema")
    need(s["source"] == source and s["ci"] == ci, "smoke owner")
    for k in ("ordinaryHiddenUiPassed", "devHiddenUiPassed", "desktopRuntimeVerified", "devSyntheticReportPassed",
              "ordinaryDevReportRefused"):
        need(s[k] is True, "missing positive smoke")
    need(s["nativeCaptureRan"] is False, "native capture hard off")
    verify_qualification(e["qualification.json"], source, ci)
    # This thin gate checks a deliberately narrow inventory schema; raw .NET/notice graph
    # inspection must also be qualified separately. It cannot certify rights or self-certify.
    inventory = e["fdd-inventory.json"]
    exact(inventory, {"source", "ci", "runtimePacksIncluded", "legacyTraceEventIncluded",
                      "experimentalCaptureIncluded", "noticeInputsSha256"}, "inventory schema")
    need(inventory["source"] == source and inventory["ci"] == ci and
         all(inventory[k] is False for k in ("runtimePacksIncluded", "legacyTraceEventIncluded",
                                            "experimentalCaptureIncluded")), "FDD composition")
    notices = {"NOTICE-MANIFEST.json", "THIRD-PARTY-NOTICES.md"}
    exact(inventory["noticeInputsSha256"], notices, "notice file pins")
    with zipfile.ZipFile(io.BytesIO(package_bytes)) as z:
        entries = z.infolist()
        need(len(entries) <= 32 and len({i.filename.casefold() for i in entries}) == len(entries), "package member extent")
        names = {i.filename for i in entries}
        license_names = {n for n in names if re.fullmatch(r"licenses/(?:[A-Za-z0-9._-]+/)+[A-Za-z0-9._-]+", n)
                         and all(c not in {".", ".."} for c in n.split("/"))}
        need(PACKAGE <= names and names <= PACKAGE | license_names
             and license_names, "package member set")
        need(sum(i.file_size for i in entries) <= 100 * 1024 * 1024 and all(not i.is_dir() and 0 < i.file_size and (i.external_attr >> 16) & 0xF000 != 0xA000 for i in entries), "package extent")
        actual = {n: digest(z.read(n)) for n in names}
        need(s["ordinarySha256"] == actual["Opti.exe"] and s["devSha256"] == actual["Opti.Dev.exe"]
             and s["ordinarySha256"] != s["devSha256"], "binary identity")
        need(all(inventory["noticeInputsSha256"][n] == actual[n] for n in notices), "notice identity")
        manifest = strict_json(z.read("NOTICE-MANIFEST.json"))
        need(type(manifest) is dict and type(manifest.get("documents")) is dict
             and set(manifest["documents"]) == license_names, "notice manifest member set")
        for name, doc in manifest["documents"].items():
            need(type(doc) is dict and doc.get("sha256") == actual[name]
                 and type(doc.get("bytes")) is int and doc["bytes"] == z.getinfo(name).file_size
                 and doc["bytes"] > 0, "notice material identity")
        checksum = z.read("SHA256SUMS.txt").decode("ascii").splitlines()
        need(len(checksum) == len(names) - 1 and set(checksum) ==
             {actual[n] + "  " + n for n in names - {"SHA256SUMS.txt"}}, "payload checksums")
    return {"status": STATUS, "source": source, "ci": ci, "packageSha256": pins["packageSha256"],
            "releaseApproved": False, "rightsReview": "required-separate-current-candidate-review",
            "signature": "unsigned", "runtime": "requires .NET Desktop Runtime 10 x64",
            "nativeCaptureAvailable": False, "publicUpdateChannel": False,
            "gameFrameBenefit": "not-verified"}


def verify_candidate(pins, evidence_bytes, package_bytes):
    """External check: authenticate these pins independently after actual artifact retention.

    Artifact ID does not exist until upload; never write a predicted ID into producer evidence.
    This checks identity/bytes, not authenticity of caller-supplied pins or rights.
    """
    exact(pins, {"source", "ci", "artifactId", "evidenceSha256", "packageSha256"}, "external pin schema")
    artifact = pins["artifactId"]
    need(type(artifact) is str and re.fullmatch("[1-9][0-9]{0,19}", artifact), "external artifact identity")
    result = verify_candidate_bytes({k:v for k,v in pins.items() if k != "artifactId"}, evidence_bytes, package_bytes)
    return dict(result, artifactId=artifact)
