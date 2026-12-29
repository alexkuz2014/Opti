import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location("release_manifest", Path(__file__).resolve().parents[2] /
                                             "build/release-manifest-preflight.py")
C = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(C)


def fixture(op="create"):
    assets = [dict(role=role, name=name, bytes=i+10, sha256=str(i+4)*64)
              for i, (role, name) in enumerate(zip(C.ROLES, ("Opti.zip", "receipt.json", "SHA256SUMS.txt")))]
    source = dict(head="1"*40, tree="2"*40, base="3"*40, merge="4"*40, pr=10,
                  associationReviewSha256="a"*64)
    ci = dict(runId=20, attempt=1, workflowId=30, completedAt="2030-01-01T10:00:00Z", jobIds=[40, 41])
    artifact = dict(id=50, bytes=999, sha256="b"*64, expiresAt="2030-01-03T10:00:00Z")
    m = dict(schema=C.M_SCHEMA, version="2.5.0", tag="v2.5.0", disposition="stable", audience="public",
             repositoryId=60, source=source, ci=ci, artifact=artifact,
             rights=dict(disposition="approved-for-exact-package", audience="public",
                         archiveSha256=assets[0]["sha256"], receiptSha256=assets[1]["sha256"],
                         noticeSha256="c"*64, reviewSha256="d"*64), assets=assets, operation=op, existing=None)
    identity = {k: source[k] for k in ("head", "tree", "base", "merge")}
    r = dict(schema=C.R_SCHEMA, observedAt="2030-01-02T10:00:00Z", repositoryId=60, source=identity,
             association=dict(identity, pr=10, reviewSha256="a"*64, commitToPr=[10], mergeAncestryVerified=True),
             ci=dict({k: ci[k] for k in ("runId", "attempt", "workflowId")}, head=source["head"], base=source["base"],
                     repositoryId=60, conclusion="success", completedAt="2030-01-01T11:00:00+01:00",
                     pull_requests=[], jobs=[dict(id=i, conclusion="success") for i in ci["jobIds"]]),
             artifact=dict(artifact, expired=False, runId=20), tagTarget=None, release=None, rawAssets=[],
             byteReadbacks=[])
    if op != "create":
        rows = [dict(asset, id=100+i) for i, asset in enumerate(assets)]
        m["existing"] = dict(releaseId=200, assets=copy.deepcopy(rows))
        r["tagTarget"] = source["head"]
        r["release"] = dict(id=200, tag=m["tag"], target=source["head"], draft=(op == "recover-existing-draft"),
                            prerelease=False, assets=copy.deepcopy(rows))
        r["rawAssets"] = list(reversed(copy.deepcopy(rows)))
        r["byteReadbacks"] = copy.deepcopy(rows)
    return m, r


def verify(m, r):
    raw = json.dumps(m).encode()
    return C.validate(raw, C.strict(json.dumps(r).encode()), hashlib.sha256(raw).hexdigest())


class ManifestPreflightTests(unittest.TestCase):
    def test_create_and_post_merge_empty_array_are_inert(self):
        verdict = verify(*fixture())
        self.assertEqual(verdict["status"], "OFFLINE_CONSISTENCY_ONLY")
        for field in ("evidenceAuthenticated", "artifactBytesVerified", "releaseApproved", "publicationAllowed"):
            self.assertIs(verdict[field], False)

    def test_empty_pr_array_needs_independent_association(self):
        for bad in (None, [], [11], [10, 11], [True]):
            m,r = fixture()
            r["association"]["commitToPr"] = bad
            with self.assertRaises(ValueError):
                verify(m,r)
        for bad in (None, {}, [11], [10, 10], [True]):
            m,r = fixture()
            r["ci"]["pull_requests"] = bad
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_nonempty_matching_pr_array(self):
        m,r = fixture()
        r["ci"]["pull_requests"] = [10]
        verify(m,r)

    def test_chronology_and_typed_offsets(self):
        m,r = fixture()
        r["artifact"]["expiresAt"] = "2030-01-03T09:00:00-01:00"
        verify(m,r)
        for bad in ("2030-01-03T10:00:00Z", "2029-01-02T10:00:00Z", "2030-01-02T10:00:00", None):
            m,r = fixture()
            r["observedAt"] = bad
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_rights_and_source_pins(self):
        for group,key,value in [("rights","archiveSha256","f"*64), ("rights","audience","private"),
                                ("source","associationReviewSha256","e"*64), ("ci","workflowId",31),
                                ("artifact","id",51)]:
            m,r = fixture()
            m[group][key] = value
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_job_failure_duplicate_unknown(self):
        for jobs in ([dict(id=40, conclusion="success")]*2, [dict(id=41, conclusion="success"),dict(id=42, conclusion="success")],
                     [dict(id=40, conclusion="success"),dict(id=41, conclusion="failure")], {}):
            m,r = fixture()
            r["ci"]["jobs"] = jobs
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_create_rejects_partial_or_wrong_array_state(self):
        for key,value in (("tagTarget","1"*40), ("release",{}), ("rawAssets",{}), ("byteReadbacks",None)):
            m,r = fixture()
            r[key] = value
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_recovery_and_public_verification(self):
        for op in ("recover-existing-draft", "verify-published"):
            verdict = verify(*fixture(op))
            self.assertEqual(verdict["operation"], op)
            self.assertIs(verdict["publicationAllowed"], False)

    def test_recovery_requires_all_three_exact_array_views(self):
        for view in ("rawAssets","byteReadbacks","nested"):
            for bad in ("missing","duplicate","scalar","wrong-id","wrong-size","wrong-digest","wrong-name"):
                m,r = fixture("recover-existing-draft")
                owner,key = (r["release"],"assets") if view == "nested" else (r,view)
                rows = owner[key]
                if bad == "missing":
                    rows.pop()
                elif bad == "duplicate":
                    rows[2] = rows[1]
                elif bad == "scalar":
                    owner[key] = rows[0]
                else:
                    field,val = {"wrong-id":("id",500),"wrong-size":("bytes",500),
                                 "wrong-digest":("sha256","e"*64),"wrong-name":("name","other.zip")}[bad]
                    rows[0][field] = val
                with self.subTest(view=view,bad=bad), self.assertRaises(ValueError):
                    verify(m,r)

    def test_recovery_wrong_target_state_id(self):
        for key,value in (("id",201), ("target","3"*40), ("draft",False), ("draft",1), ("prerelease",True)):
            m,r = fixture("recover-existing-draft")
            r["release"][key] = value
            with self.assertRaises(ValueError):
                verify(m,r)

    def test_manifest_digest_duplicate_json_and_nonfinite(self):
        m,r = fixture()
        raw = json.dumps(m).encode()
        with self.assertRaises(ValueError):
            C.validate(raw,r,"e"*64)
        for raw in (b'{"x":1,"x":2}', b'{"x":NaN}', b'{"x":Infinity}'):
            with self.assertRaises(ValueError):
                C.strict(raw)


if __name__ == "__main__":
    unittest.main()
