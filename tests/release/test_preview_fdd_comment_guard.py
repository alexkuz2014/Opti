import contextlib
import copy
import hashlib
import io
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("comment_guard", ROOT / "build/preview-fdd-comment-guard.py")
G = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(G)

SOURCE, TREE, MERGE, CONTROL, RETENTION = ("1"*40, "2"*40, "3"*40, "4"*40, "5"*40)
POLICY_HASH = "6"*64
CREATED = "2030-01-02T03:04:05Z"
MERGED = "2030-01-01T03:04:05Z"
HEAD_REF = "reviewed/synthetic-preview"


def owner():
    return {"id": G.OWNER_ID, "login": G.OWNER, "type": "User"}


def repo():
    return {"id": G.REPO_ID, "full_name": G.REPO, "owner": owner(),
            "private": False, "fork": False, "default_branch": "main"}


def policy():
    return {
        "schema": 2, "status": "APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION",
        "source": {"commit": SOURCE, "tree": TREE, "version": G.VERSION, "sdk": G.SDK},
        "reviewedHeadRef": HEAD_REF,
        "ci": {"runId": "101", "runAttempt": "2", "artifactId": "201", "artifactDigest": "sha256:" + "7"*64},
        "artifacts": {"ordinary": "8"*64, "dev": "9"*64}, "candidateSha256": "a"*64,
        "distributionFiles": {name: {"path": "fdd-notice-materials/"+name, "sha256": "b"*64} for name in G.LEGAL},
        "rightsReview": {"reviewer": "Synthetic test fixture", "reviewedUtc": CREATED,
                         "decisionReferences": {"synthetic": "test fixture only"},
                         "exactPackageDecisions": {"synthetic": "test fixture only"},
                         "licenseTexts": {"synthetic": "test fixture only"}},
    }


def fixtures(command):
    comment = {"id": 301, "user": owner(), "author_association": "OWNER",
               "body": G.COMMANDS[command], "created_at": CREATED, "updated_at": CREATED,
               "issue_url": f"{G.API}/issues/{G.PR_NUMBER}"}
    event = {"action": "created", "repository": repo(), "sender": owner(),
             "issue": {"number": G.PR_NUMBER, "state": "closed",
                       "pull_request": {"url": f"{G.API}/pulls/{G.PR_NUMBER}"}},
             "comment": copy.deepcopy(comment)}
    pr = {"number": G.PR_NUMBER, "url": f"{G.API}/pulls/{G.PR_NUMBER}",
          "state": "closed", "merged": True, "merged_at": MERGED,
          "author_association": "OWNER", "user": owner(),
          "head": {"repo": repo(), "ref": HEAD_REF, "sha": SOURCE},
          "base": {"repo": repo(), "ref": "main"}, "merge_commit_sha": MERGE}
    runner = {"GITHUB_EVENT_NAME": "issue_comment", "GITHUB_REPOSITORY": G.REPO,
              "GITHUB_REPOSITORY_ID": str(G.REPO_ID), "GITHUB_REPOSITORY_OWNER": G.OWNER,
              "GITHUB_REPOSITORY_OWNER_ID": str(G.OWNER_ID), "GITHUB_SERVER_URL": "https://github.com",
              "GITHUB_API_URL": "https://api.github.com", "GITHUB_REF": G.MAIN,
              "GITHUB_WORKFLOW_REF": f"{G.REPO}/{G.WORKFLOWS[command]}@{G.MAIN}",
              "GITHUB_SHA": CONTROL, "GITHUB_WORKFLOW_SHA": CONTROL, "GITHUB_ACTOR": G.OWNER,
              "GITHUB_ACTOR_ID": str(G.OWNER_ID), "GITHUB_TRIGGERING_ACTOR": G.OWNER,
              "GITHUB_RUN_ATTEMPT": "1", "GITHUB_RUN_ID": "401"}
    proof = {"controlCommit": CONTROL, "cleanControl": True, "sourceCommit": SOURCE,
             "sourceTree": TREE, "mergeCommit": MERGE, "mergeTree": TREE,
             "sourceAncestorOfMerge": True, "mergeAncestorOfControl": True,
             "promotionExists": command == "promote"}
    promotion = None
    if command == "promote":
        promotion = {"schema": 1, "status": "APPROVED_EXACT_FDD_PROMOTION",
                     "source": policy()["source"], "distributionPolicySha256": POLICY_HASH,
                     "retentionControlCommit": RETENTION, "stageEvent": "issue_comment",
                     "stageRunId": "501", "stageAttempt": "1", "stageArtifactId": "601",
                     "stageArtifactDigest": "sha256:" + "c"*64, "primaryZipSha256": "d"*64,
                     "publicAssets": {name: "d"*64 for name in G.PUBLIC_ASSETS}}
        proof.update(controlParents=[RETENTION], promotionChanges=[["A", G.PROMOTION]])
    return [event, pr, comment, runner, policy(), POLICY_HASH, promotion, proof, command]


class CommentAuthorization(unittest.TestCase):
    def assert_rejects(self, command, mutations):
        for index, key_path, value in mutations:
            with self.subTest(command=command, field=key_path):
                args = fixtures(command)
                item = args[index]
                for part in key_path[:-1]:
                    item = item[part]
                item[key_path[-1]] = value
                with self.assertRaises(G.Denied):
                    G.validate(*args)

    def test_owner_stage_requires_exact_closed_pr_and_returns_only_safe_ids(self):
        result = G.validate(*fixtures("stage"))
        self.assertEqual(result, {"command": "stage", "sourceCommit": SOURCE, "sourceTree": TREE,
                                  "ciRunId": "101", "ciRunAttempt": "2", "ciArtifactId": "201",
                                  "ciArtifactDigest": "sha256:" + "7"*64,
                                  "distributionPolicySha256": POLICY_HASH, "retentionControlCommit": CONTROL,
                                  "stageEvent": "issue_comment"})
        self.assertNotIn(G.COMMANDS["stage"], json.dumps(result))

    def test_promotion_requires_separately_reviewed_exact_asset_and_stage_identity(self):
        args = fixtures("promote")
        result = G.validate(*args)
        self.assertEqual(result["command"], "promote")
        self.assertEqual(result["retentionControlCommit"], RETENTION)
        self.assertEqual(result["stageRunId"], "501")
        self.assertEqual(result["stageArtifactId"], "601")
        self.assertEqual(result["stageArtifactDigest"], "sha256:" + "c"*64)
        self.assertEqual(result["primaryZipSha256"], result["publicAssets"][G.PRIMARY_ZIP])
        self.assertEqual(set(result["publicAssets"]), G.PUBLIC_ASSETS)
        args[6]["stageEvent"] = "workflow_dispatch"
        self.assertEqual(G.validate(*args)["stageEvent"], "workflow_dispatch")

    def test_ci_retained_pack_must_match_reviewed_run_attempt_and_not_be_the_evidence(self):
        args = fixtures("promote")
        ci, promotion = args[4]["ci"], args[6]
        promotion.update(stageEvent="pull_request", stageRunId=ci["runId"],
                         stageAttempt=ci["runAttempt"])
        result = G.validate(*args)
        self.assertEqual(result["stageEvent"], "pull_request")
        self.assertEqual(result["stageRunId"], ci["runId"])
        self.assertEqual(result["stageAttempt"], ci["runAttempt"])
        self.assertEqual(result["publicAssets"], promotion["publicAssets"])
        for field, value in (("stageRunId", "999"), ("stageAttempt", "1"),
                             ("stageArtifactId", ci["artifactId"]),
                             ("stageArtifactDigest", ci["artifactDigest"])):
            with self.subTest(field=field):
                changed = copy.deepcopy(args)
                changed[6][field] = value
                with self.assertRaises(G.Denied):
                    G.validate(*changed)

    def test_owner_manual_dispatch_reuses_only_exact_reviewed_ci_pack(self):
        def manual():
            args=fixtures("promote")
            event,pr,comment,runner,policy,policy_sha,promotion,proof,cmd=args
            promotion.update(stageEvent="pull_request",stageRunId=policy["ci"]["runId"],stageAttempt=policy["ci"]["runAttempt"])
            args[0]={"repository":repo(),"sender":owner(),"ref":"main","inputs":{
                "expected_commit":SOURCE,"staging_run_id":promotion["stageRunId"],"staging_artifact_id":promotion["stageArtifactId"],
                "staging_artifact_digest":promotion["stageArtifactDigest"],"expected_zip_sha256":promotion["primaryZipSha256"]}}
            args[2]=None;runner["GITHUB_EVENT_NAME"]="workflow_dispatch"
            return args
        args=manual()
        result=G.validate(*args,manual=True,manual_now=G.utc(CREATED))
        self.assertEqual(result["stageEvent"],"pull_request")
        self.assertEqual(result["publicAssets"],args[6]["publicAssets"])
        for group,key,value in ((3,"GITHUB_ACTOR_ID","123"),(3,"GITHUB_RUN_ATTEMPT","2"),(3,"GITHUB_REF","refs/heads/other"),
                                (0,"sender",{"id":123,"login":"other","type":"User"}),(0,"ref","other"),
                                (1,"merged",False),(7,"mergeTree","0"*40),(6,"stageEvent","issue_comment")):
            altered=manual();altered[group][key]=value
            with self.subTest(group=group,key=key),self.assertRaises(G.Denied):
                G.validate(*altered,manual=True,manual_now=G.utc(CREATED))
        for key in ("expected_commit","staging_run_id","staging_artifact_id","staging_artifact_digest","expected_zip_sha256"):
            altered=manual();altered[0]["inputs"][key]="9"*64
            with self.subTest(key=key),self.assertRaises(G.Denied):
                G.validate(*altered,manual=True,manual_now=G.utc(CREATED))
        altered=manual();altered[0]["inputs"]["extra"]="unexpected"
        with self.assertRaises(G.Denied):G.validate(*altered,manual=True,manual_now=G.utc(CREATED))

    def test_owner_repo_event_pr_and_command_mismatches_are_denied(self):
        self.assert_rejects("stage", [
            (0, ["action"], "edited"), (0, ["action"], "deleted"),
            (0, ["repository", "id"], G.REPO_ID + 1), (0, ["repository", "fork"], True),
            (0, ["repository", "owner", "id"], G.OWNER_ID + 1),
            (0, ["repository", "default_branch"], "other"),
            (0, ["sender", "id"], G.OWNER_ID + 1), (0, ["sender", "type"], "Bot"),
            (0, ["issue", "number"], G.PR_NUMBER + 1), (0, ["issue", "state"], "open"),
            (0, ["issue", "pull_request"], None),
            (0, ["comment", "user", "id"], G.OWNER_ID + 1),
            (0, ["comment", "author_association"], "MEMBER"),
            (0, ["comment", "body"], G.COMMANDS["stage"] + "\n"),
            (0, ["comment", "body"], G.COMMANDS["promote"]),
            (0, ["comment", "updated_at"], "2030-01-02T03:04:06Z"),
            (0, ["comment", "id"], True),
            (2, ["id"], 302), (2, ["body"], "not the same requested command"),
            (2, ["user", "id"], G.OWNER_ID + 1),
            (2, ["updated_at"], "2030-01-02T03:04:06Z"),
            (2, ["issue_url"], f"{G.API}/issues/12"),
            (1, ["merged"], False), (1, ["state"], "open"),
            (1, ["merged_at"], "2030-01-03T03:04:05Z"),
            (1, ["user", "id"], G.OWNER_ID + 1),
            (1, ["head", "repo", "id"], G.REPO_ID + 1),
            (1, ["head", "repo", "fork"], True),
            (1, ["head", "ref"], "different-ref"),
            (1, ["head", "sha"], "f"*40),
            (1, ["base", "ref"], "different-base"),
            (1, ["base", "repo", "id"], G.REPO_ID + 1),
            (1, ["merge_commit_sha"], None),
        ])

    def test_runner_and_trusted_source_proof_mismatches_are_denied(self):
        self.assert_rejects("stage", [
            (3, ["GITHUB_EVENT_NAME"], "workflow_dispatch"),
            (3, ["GITHUB_REPOSITORY_ID"], str(G.REPO_ID + 1)),
            (3, ["GITHUB_REF"], "refs/heads/another"),
            (3, ["GITHUB_WORKFLOW_REF"], f"{G.REPO}/{G.WORKFLOWS['promote']}@{G.MAIN}"),
            (3, ["GITHUB_WORKFLOW_SHA"], "f"*40),
            (3, ["GITHUB_ACTOR_ID"], str(G.OWNER_ID + 1)),
            (3, ["GITHUB_TRIGGERING_ACTOR"], "different-user"),
            (3, ["GITHUB_RUN_ATTEMPT"], "2"),
            (4, ["schema"], 1), (4, ["status"], "PENDING_REVIEW"),
            (4, ["source", "tree"], "f"*40), (4, ["reviewedHeadRef"], "other"),
            (4, ["ci", "artifactDigest"], "not-a-digest"), (4, ["candidateSha256"], "short"),
            (7, ["cleanControl"], False), (7, ["controlCommit"], "f"*40),
            (7, ["sourceTree"], "f"*40), (7, ["mergeTree"], "f"*40),
            (7, ["sourceAncestorOfMerge"], False), (7, ["mergeAncestorOfControl"], False),
            (7, ["promotionExists"], True),
        ])

    def test_missing_or_changed_promotion_approval_is_denied(self):
        args = fixtures("promote")
        args[6] = None
        with self.assertRaises(G.Denied):
            G.validate(*args)
        self.assert_rejects("promote", [
            (6, ["distributionPolicySha256"], "f"*64), (6, ["source", "commit"], "f"*40),
            (6, ["retentionControlCommit"], "f"*40),
            (6, ["stageEvent"], "push"), (6, ["stageAttempt"], "2"),
            (6, ["stageArtifactDigest"], "not-a-digest"), (6, ["stageArtifactId"], "0"),
            (6, ["publicAssets", G.PRIMARY_ZIP], "f"*64),
            (6, ["publicAssets", "Opti-2.2.0-preview-dev-win-x64.zip"], "short"),
            (7, ["controlParents"], [RETENTION, MERGE]),
            (7, ["promotionChanges"], [["A", G.PROMOTION], ["M", "another-file"]]),
            (7, ["promotionExists"], False),
        ])
        args = fixtures("promote")
        del args[6]["publicAssets"]["Opti-2.2.0-preview-dev-win-x64.zip"]
        with self.assertRaises(G.Denied):
            G.validate(*args)

    def test_duplicate_and_nonfinite_json_refused(self):
        for raw in (b'{"schema":1,"schema":2}', b'{"value":NaN}'):
            with self.assertRaises(G.Denied):
                G.decode(raw)


class LocalGitProof(unittest.TestCase):
    # Local synthetic repository only: no remote, Actions, comments, credentials or release.
    def test_exact_policy_json_git_autocrlf_checkout_preserves_blob_bytes(self):
        # A tiny independent repository, explicitly invalid synthetic policy-shaped names.
        # Neither file represents approval and nothing is added to the actual Opti checkout.
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp)/"repo"
            root.mkdir()
            build=root/"build"
            build.mkdir()
            (build/".gitattributes").write_bytes((ROOT/"build/.gitattributes").read_bytes())
            fixtures={
                G.POLICY: b'{\n  "fixtureOnly": true\n}\n',
                G.PROMOTION: b'{\r\n  "fixtureOnly": true\r\n}\r\n',
            }
            control=build/"nested"/"preview-fdd-approval.json"
            control.parent.mkdir()
            control_bytes=b'{\n  "unrelatedFixture": true\n}\n'
            control.write_bytes(control_bytes)
            for path,data in fixtures.items():
                (root/path).write_bytes(data)
            def git(*args):
                return subprocess.check_output(["git","-C",str(root),*args],stderr=subprocess.DEVNULL)
            git("init","-q","-b","main")
            git("config","core.autocrlf","true")
            git("add",".")
            git("-c","user.name=Fixture","-c","user.email=fixture@example.invalid","commit","-qm","synthetic policy byte fixture")
            for path,data in fixtures.items():
                self.assertEqual(git("check-attr","text","--",path),f"{path}: text: unset\n".encode("ascii"))
                self.assertEqual(git("show",f"HEAD:{path}"),data)
                (root/path).unlink()
                git("checkout","HEAD","--",path)
                self.assertEqual((root/path).read_bytes(),data)
                self.assertEqual(hashlib.sha256((root/path).read_bytes()).digest(),hashlib.sha256(git("show",f"HEAD:{path}")).digest())
            control_path=control.relative_to(root).as_posix()
            self.assertEqual(git("check-attr","text","--",control_path),f"{control_path}: text: unspecified\n".encode("ascii"))
            control.unlink()
            git("checkout","HEAD","--",control_path)
            self.assertEqual(control.read_bytes(),control_bytes.replace(b"\n",b"\r\n"))

    def test_actual_local_tree_and_sole_promotion_addition(self):
        # Exercise the runner's inherited autocrlf setting on every OS, including
        # an actual CRLF marker. Neither mode changes the host Git configuration.
        for autocrlf in ("false", "true"):
            with self.subTest(inherited_autocrlf=autocrlf):
                self._assert_local_tree_and_sole_promotion_addition(autocrlf)

    def _assert_local_tree_and_sole_promotion_addition(self, inherited_autocrlf):
        with tempfile.TemporaryDirectory() as temp, mock.patch.dict(
                os.environ, GIT_CONFIG_GLOBAL=str(Path(temp) / "gitconfig"), GIT_CONFIG_NOSYSTEM="1"):
            config = Path(temp) / "gitconfig"
            config.write_bytes(f"[core]\n\tautocrlf = {inherited_autocrlf}\n".encode("ascii"))
            root = Path(temp) / "repo"
            root.mkdir()
            # Mirror the guard's clean Git environment except the explicitly
            # simulated global setting. Local config controls the fixture's bytes.
            env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
            env.update(GIT_CONFIG_GLOBAL=str(Path(temp) / "gitconfig"), GIT_CONFIG_NOSYSTEM="1",
                       GIT_TERMINAL_PROMPT="0", GIT_OPTIONAL_LOCKS="0", GIT_NO_REPLACE_OBJECTS="1")
            def git(*args):
                return subprocess.check_output(["git", "-C", str(root), *args], env=env,
                                               stderr=subprocess.DEVNULL).decode().strip()
            def commit(message):
                git("add", ".")
                git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", message)
                return git("rev-parse", "HEAD")
            git("init", "-q", "-b", "main")
            self.assertEqual(git("config", "--global", "--get", "core.autocrlf"), inherited_autocrlf)
            git("config", "--local", "core.autocrlf", "false")
            git("config", "--local", "core.eol", "lf")
            self.assertEqual(git("config", "--get", "core.autocrlf"), "false")
            marker_eol = b"\r\n" if inherited_autocrlf == "true" else b"\n"
            (root/"marker.txt").write_bytes(b"base synthetic fixture" + marker_eol)
            commit("base")
            git("switch", "-qc", "reviewed")
            (root/"marker.txt").write_bytes(b"reviewed synthetic fixture" + marker_eol)
            source = commit("reviewed")
            tree = git("rev-parse", "HEAD^{tree}")
            self.assertEqual(G.git(root, "show", "HEAD:marker.txt"), b"reviewed synthetic fixture" + marker_eol)
            git("switch", "-q", "main")
            git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "merge", "--no-ff", "-qm", "merge fixture", "reviewed")
            merge = git("rev-parse", "HEAD")
            self.assertEqual(git("rev-parse", "HEAD^{tree}"), tree)

            p = policy()
            p["source"]["commit"], p["source"]["tree"] = source, tree
            path = root/G.POLICY
            path.parent.mkdir()
            path.write_bytes(json.dumps(p).encode("utf-8"))
            retained = commit("trusted control policy")
            p_from_git, p_hash = G.tracked_json(root, retained, G.POLICY, True)
            self.assertEqual(p_from_git, p)
            self.assertEqual(p_hash, hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertEqual(G.tracked_json(root, retained, G.PROMOTION, False), (None, None))
            stage_proof = G.collect_git_proof(root, retained, source, merge, None)
            self.assertTrue(stage_proof["sourceAncestorOfMerge"])
            self.assertTrue(stage_proof["mergeAncestorOfControl"])
            self.assertEqual(stage_proof["sourceTree"], stage_proof["mergeTree"])

            def run_cli(command, control):
                event, pr, comment, runner, *_ = fixtures(command)
                pr["head"]["sha"], pr["merge_commit_sha"] = source, merge
                runner["GITHUB_SHA"] = runner["GITHUB_WORKFLOW_SHA"] = control
                args = ["guard"]
                for name, value in (("event", event), ("pr", pr), ("comment", comment)):
                    file = Path(temp) / (command + "-" + name + ".json")
                    file.write_bytes(json.dumps(value).encode("utf-8"))
                    args += ["--" + name, str(file)]
                output = Path(temp) / (command + "-decision.json")
                args += ["--repo", str(root), "--command", command, "--output", str(output)]
                with mock.patch.dict(os.environ, runner), mock.patch.object(sys, "argv", args):
                    self.assertEqual(G.main(), 0)
                    initial = output.read_bytes()
                    with contextlib.redirect_stderr(io.StringIO()):
                        self.assertEqual(G.main(), 2)
                    self.assertEqual(output.read_bytes(), initial)
                return json.loads(initial)

            stage_decision = run_cli("stage", retained)
            self.assertEqual(stage_decision["sourceCommit"], source)
            self.assertEqual(stage_decision["sourceTree"], tree)
            self.assertEqual(stage_decision["retentionControlCommit"], retained)
            self.assertEqual(stage_decision["distributionPolicySha256"], p_hash)
            self.assertEqual(stage_decision["stageEvent"], "issue_comment")

            manifest = fixtures("promote")[6]
            manifest["source"], manifest["distributionPolicySha256"] = p["source"], p_hash
            manifest["retentionControlCommit"] = retained
            manifest.update(stageEvent="pull_request", stageRunId=p["ci"]["runId"],
                            stageAttempt=p["ci"]["runAttempt"])
            (root/G.PROMOTION).write_bytes(json.dumps(manifest).encode("utf-8"))
            promotion = commit("only manifest added")
            proof = G.collect_git_proof(root, promotion, source, merge, manifest)
            self.assertEqual(proof["controlParents"], [retained])
            self.assertEqual(proof["promotionChanges"], [["A", G.PROMOTION]])
            decision = G.promotion_gate(manifest, p["source"], p["ci"], p_hash, promotion, proof)
            self.assertEqual(decision["retentionControlCommit"], retained)
            promotion_decision = run_cli("promote", promotion)
            self.assertEqual(promotion_decision["retentionControlCommit"], retained)
            self.assertEqual(promotion_decision["sourceCommit"], source)
            self.assertEqual(promotion_decision["stageEvent"], "pull_request")
            self.assertEqual(promotion_decision["stageRunId"], manifest["stageRunId"])
            self.assertEqual(promotion_decision["stageAttempt"], p["ci"]["runAttempt"])
            self.assertEqual(promotion_decision["stageArtifactDigest"], manifest["stageArtifactDigest"])
            self.assertEqual(promotion_decision["publicAssets"], manifest["publicAssets"])

            # Real tiny repository ancestry plus an independently authenticated-shaped manual
            # event: the CLI reads the committed exact approval and reuses the same CI receipt.
            event, pr, _, runner, *_=fixtures("promote")
            pr["head"]["sha"],pr["merge_commit_sha"],pr["merged_at"]=source,merge,"2020-01-01T00:00:00Z"
            runner["GITHUB_EVENT_NAME"]="workflow_dispatch"
            runner["GITHUB_SHA"]=runner["GITHUB_WORKFLOW_SHA"]=promotion
            event={"repository":repo(),"sender":owner(),"ref":"refs/heads/main","inputs":{
                "expected_commit":source,"staging_run_id":manifest["stageRunId"],"staging_artifact_id":manifest["stageArtifactId"],
                "staging_artifact_digest":manifest["stageArtifactDigest"],"expected_zip_sha256":manifest["primaryZipSha256"]}}
            args=["guard","--manual-ci-promote"]
            for name,value in (("event",event),("pr",pr)):
                file=Path(temp)/("manual-"+name+".json");file.write_bytes(json.dumps(value).encode("utf-8"))
                args += ["--"+name,str(file)]
            output=Path(temp)/"manual-decision.json"
            args += ["--repo",str(root),"--command","promote","--output",str(output)]
            with mock.patch.dict(os.environ,runner),mock.patch.object(sys,"argv",args):
                self.assertEqual(G.main(),0)
                self.assertEqual(json.loads(output.read_text(encoding="utf-8"))["stageEvent"],"pull_request")

            (root/"marker.txt").write_bytes(b"different synthetic file" + marker_eol)
            with self.assertRaises(G.Denied):
                G.collect_git_proof(root, promotion, source, merge, manifest)


if __name__ == "__main__":
    unittest.main()
