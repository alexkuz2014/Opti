"""Only synthetic local bytes/evidence. No real EXE, GitHub call or legal approval."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("fdd_gate", ROOT/"build/preview-fdd-release-gate.py")
F = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(F)
COMMIT="a"*40
TREE="b"*40
CI="101"
STAGE="202"
ATTEMPT="1"


def write(path, value):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_text(json.dumps(value),encoding="utf-8")


class FddGateTests(unittest.TestCase):
    def setUp(self):
        tmp=tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root=Path(tmp.name)
        self.stage=self.root/"stage"
        self.evidence=self.stage/"evidence"
        self.policy=self.root/"control/preview-fdd-approval.json"
        self.notice_src=self.policy.parent/"fdd-notice-materials"
        self.out=self.root/"reviewed"
        self.source={"commit":COMMIT,"tree":TREE,"version":F.VERSION,"sdk":"10.0.405"}
        self.hashes={}
        for v,name in F.VARIANTS.items():
            dest=self.stage/"binaries"/name
            dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(("fixture only:"+name).encode())
            self.hashes[v]=F.sha(dest)
        self.host="Microsoft.NETCore.App.Host.win-x64"
        self.host_id=self.host+"/10.0.16"
        self.host_bytes="a"*64
        self.packages=[]
        self.legal_entries={}
        self.texts={}
        self.notice_docs={};self.notice_packages=[]
        for name,version,license in ((self.host,"10.0.16","MIT"),("Fixture.Mit","1.0","MIT"),("Fixture.Apache","2.0","Apache-2.0")):
            purl=f"pkg:nuget/{name.lower()}@{version}"
            docs=[]; mapped=[]
            if name==self.host:
                for basename,kind in (("LICENSE.TXT","license-text"),("THIRD-PARTY-NOTICES.TXT","notice-or-other")):
                    path=f"notices/{name.lower()}/{version}/{basename}"
                    text=("synthetic "+basename).encode()
                    dest=self.evidence/path;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(text)
                    h=F.sha(dest);docs.append({"path":path,"kind":kind,"sha256":h})
                    mapped_path=f"licenses/package/{name.lower()}/{version}/{basename}"
                    self.legal_entries[mapped_path]=text
                    role="license" if kind=="license-text" else "notice"
                    self.notice_docs[mapped_path]={"bytes":len(text),"kind":role,"sha256":h,"archivePath":basename,"packageArchiveSha256":F.HOST_SHA}
                    mapped.append({"path":mapped_path,"role":role,"sha256":h})
                    if kind=="license-text": self.texts[purl]={"path":mapped_path,"sha256":h}
            else:
                path=f"licenses/upstream/{name}/{version}/LICENSE.txt"; text=("synthetic "+license).encode()
                self.legal_entries[path]=text;self.texts[purl]={"path":path,"sha256":F.digest_bytes(text)}
                self.notice_docs[path]={"bytes":len(text),"kind":"license","sha256":F.digest_bytes(text)}
                mapped.append({"path":path,"role":"license","sha256":F.digest_bytes(text)})
            archive_hash=F.HOST_SHA if name==self.host else "c"*64
            self.packages.append({"name":name,"version":version,"purl":purl,"nupkgSha256":archive_hash,
                "legalReview":"required","licenseDeclaration":{"type":"expression","value":license},"documents":docs})
            row={"name":name,"version":version,"packageArchiveSha256":archive_hash,"license":license,"documents":mapped,"includedMembers":[]}
            if name==self.host:row["appHost"]={"archivePath":"runtimes/win-x64/native/apphost.exe","sha256":self.host_bytes}
            if name=="Fixture.Mit":row["includedMembers"]=[{"name":"Fixture.dll","sha256":"e"*64,"archivePaths":["lib/Fixture.dll"]}]
            self.notice_packages.append(row)
        self.inv={"status":"REVIEW_REQUIRED_NOT_RELEASE_APPROVAL","source":self.source,"runtimePrerequisite":F.PREREQUISITE,
                  "packages":self.packages,"variants":{}}
        smoke={"ordinaryHiddenUiPassed":True,"devHiddenUiPassed":True,"desktopRuntimeVerified":True,
               "devSyntheticReportPassed":True,"ordinaryDevReportRefused":True,"nativeCaptureRan":False}
        for v,name in F.VARIANTS.items():
            self.inv["variants"][v]={"artifact":name,"sha256":self.hashes[v],"officialHostArchiveSha256":F.HOST_SHA,
                "runtimePacksIncluded":False,"legacyTraceEventIncluded":False,"host":{"sha256":self.host_bytes},"packageIdentities":["Fixture.Mit/1.0","Fixture.Apache/2.0"],
                "frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}],
                "manifestMembers":{"Opti.dll":{"sha256":"d"*64,"bytes":42,"sourceKind":"Opti project or bundle metadata"},
                                   "Fixture.dll":{"sha256":"e"*64,"bytes":15,"exactPackageMatches":[{"package":"Fixture.Mit/1.0","archivePath":"lib/Fixture.dll"}]}}}
            smoke[v+"Sha256"]=self.hashes[v]
            assembly={key:{"InformationalVersion":F.VERSION+"+"+COMMIT} for key in ("Opti","Opti.Workflow","Opti.Measure","Opti.AntiStutterCapture.Experimental")}
            assembly["Opti"].update({"OptiSourceRevisionId":COMMIT,"OptiDevBuild":"true" if v=="dev" else "false",
                "OptiLegacyDevRawExportEnabled":"false","OptiLegacyEtwBlocked":"true","OptiExperimentalNativeControlCompiledIn":"true",
                "OptiIncludeExperimentalCapture":"true","OptiNativeCaptureAvailable":"false","OptiPublicUpdateChannel":"false"})
            assembly["Opti.Workflow"].update({"OptiIncludeExperimentalCapture":"true","OptiPublicUpdateChannel":"false"})
            write(self.evidence/f"metadata-{v}.json",{"variant":v,"version":F.VERSION,"sourceRevisionId":COMMIT,"assemblies":assembly})
        write(self.evidence/"fdd-inventory.json",self.inv)
        write(self.evidence/"smoke.json",smoke)
        self.ci={"runId":CI,"runAttempt":"1","artifactId":"303","artifactDigest":"sha256:"+"f"*64}
        legal={}
        for path,data in self.legal_entries.items():
            dest=self.notice_src/path;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(data)
        self.manifest={"schema":"opti.fdd.notices.v1","distribution":"Opti framework-dependent Windows x64",
                  "frameworks":self.inv["variants"]["ordinary"]["frameworks"],"documents":self.notice_docs,"packages":self.notice_packages}
        write(self.notice_src/"NOTICE-MANIFEST.json",self.manifest)
        for name in F.LEGAL:
            path=self.notice_src/name
            if name=="LICENSES.zip":F.compose_notices(self.notice_src,path)
            elif name!="NOTICE-MANIFEST.json":path.write_text("synthetic reviewed "+name,encoding="utf-8")
            legal[name]={"path":"fdd-notice-materials/"+name,"sha256":F.sha(path)}
        self.approval={"schema":2,"status":"APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION","ci":self.ci,"source":self.source,
            "artifacts":self.hashes,"distributionFiles":legal,"rightsReview":{
              "reviewer":"Synthetic reviewer","reviewedUtc":"2030-01-02T03:04:05Z",
              "decisionReferences":{k:"synthetic decision" for k in ("projectRedistributionAuthority","hostLicenseAndNotices","nativeSQLiteSourceAndTerms",
                  "allMitApacheNotices","exactByteMapping","privacyDisclosure","unsignedPreviewAcceptance","runtimePrerequisite")},
              "exactPackageDecisions":{p["purl"]:"synthetic decision" for p in self.packages},"licenseTexts":self.texts}}
        self.seal()

    def seal(self):
        candidate={"status":F.SOURCE_STATUS,"signature":"unsigned","nativeAcceptance":"not-executed","source":self.source,"artifacts":self.hashes,
                   "evidenceFiles":{p.relative_to(self.evidence).as_posix():F.sha(p) for p in self.evidence.rglob("*")
                                    if p.is_file() and p.name!="candidate.json"}}
        write(self.evidence/"candidate.json",candidate)
        self.approval["candidateSha256"]=F.sha(self.evidence/"candidate.json")

    def approve_fixture(self): write(self.policy,self.approval)
    def prepare(self): F.prepare(self.policy,self.stage,self.evidence,self.out,COMMIT,CI,STAGE,ATTEMPT)

    def test_authenticated_ci_receipt_checks_exact_head_jobs_attempt_and_immutable_artifact(self):
        import copy
        self.approve_fixture()
        receipt={"run":{"id":101,"run_attempt":1,"event":"pull_request","path":".github/workflows/ci.yml",
                        "head_sha":COMMIT,"head_repository":{"full_name":"Owner/Opti"},"status":"completed","conclusion":"success"},
                 "jobs":{"total_count":3,"jobs":[{"name":n,"status":"completed","conclusion":"success"}
                                               for n in ("test","preview-evidence","preview-framework-dependent-evidence")]},
                 "artifact":{"id":303,"workflow_run":{"id":101},"name":"opti-preview-fdd-evidence-"+COMMIT,
                             "expired":False,"digest":self.ci["artifactDigest"]}}
        self.assertEqual(F.validate_ci_receipt(self.policy,COMMIT,CI,"Owner/Opti",receipt),"303")
        for group,key,value in (("run","head_sha","9"*40),("run","run_attempt",2),("run","conclusion","failure"),
                                  ("run","head_repository",{"full_name":"Other/Opti"}),("jobs","total_count",4),
                                  ("artifact","digest","sha256:"+"0"*64),("artifact","expired",True)):
            altered=copy.deepcopy(receipt);altered[group][key]=value
            with self.subTest(group=group,key=key),self.assertRaises(ValueError):
                F.validate_ci_receipt(self.policy,COMMIT,CI,"Owner/Opti",altered)
        altered=copy.deepcopy(receipt);altered["jobs"]["jobs"][2]["conclusion"]="skipped"
        with self.assertRaises(ValueError):F.validate_ci_receipt(self.policy,COMMIT,CI,"Owner/Opti",altered)

    def test_scoped_pr_ci_test_context_and_same_already_tested_bytes(self):
        import copy
        event={"action":"synchronize","number":11,"repository":{"id":1449877776},
               "pull_request":{"number":11,"head":{"repo":{"id":1449877776},"ref":"roadmap/2.2.0-preview","sha":COMMIT},
                               "base":{"repo":{"id":1449877776},"ref":"main"}}}
        env={"GITHUB_ACTIONS":"true","GITHUB_EVENT_NAME":"pull_request","RUNNER_OS":"Windows",
             "GITHUB_REPOSITORY_ID":"1449877776","GITHUB_REPOSITORY":"alexkuz2014/Opti",
             "GITHUB_RUN_ID":CI,"GITHUB_RUN_ATTEMPT":ATTEMPT}
        F.validate_ci_retention_context(event,env,COMMIT,CI,ATTEMPT)
        for key,value in (("GITHUB_EVENT_NAME","push"),("GITHUB_REPOSITORY_ID","123"),("RUNNER_OS","Linux"),
                          ("GITHUB_RUN_ATTEMPT","2")):
            altered=copy.deepcopy(env);altered[key]=value
            with self.assertRaises(ValueError):F.validate_ci_retention_context(event,altered,COMMIT,CI,ATTEMPT)
        for key,value in (("ref","other-branch"),("sha","9"*40),("repo",{"id":123})):
            altered=copy.deepcopy(event);altered["pull_request"]["head"][key]=value
            with self.assertRaises(ValueError):F.validate_ci_retention_context(altered,env,COMMIT,CI,ATTEMPT)
        selected=self.root/"selected"
        # This synthetic fixture deliberately has NO distribution policy or promotion approval.
        F.retain_ci_for_test(self.stage,self.notice_src,selected,self.out,COMMIT,CI,ATTEMPT)
        self.assertFalse(self.policy.exists())
        c,h=F.verify_ci_test_artifact(self.notice_src,self.out,COMMIT,CI,ATTEMPT)
        self.assertEqual(c["artifacts"],self.hashes)
        receipt=F.json_read(self.out/"release.json")
        self.assertEqual(receipt["status"],F.TEST_STATUS)
        self.assertEqual(receipt["publicAssets"],h)
        self.assertFalse(any(self.out.glob("*.exe")))
        with self.assertRaises(FileNotFoundError):F.verify_ci_promotion(self.policy,self.root/"absent.json",self.out,COMMIT,CI,ATTEMPT,"404","sha256:"+"a"*64,h[F.PACKAGE])

    def test_test_artifact_cannot_be_promoted_without_separate_exact_policy_and_manifest(self):
        F.retain_ci_for_test(self.stage,self.notice_src,self.root/"selected",self.out,COMMIT,CI,ATTEMPT)
        receipt=F.json_read(self.out/"release.json");hashes=receipt["publicAssets"]
        self.approve_fixture();approval=self.root/"control/preview-fdd-promotion-approval.json"
        with self.assertRaises(FileNotFoundError):F.verify_ci_promotion(self.policy,approval,self.out,COMMIT,CI,ATTEMPT,"404","sha256:"+"a"*64,hashes[F.PACKAGE])
        synthetic={"schema":1,"status":"APPROVED_EXACT_FDD_PROMOTION","source":self.source,"distributionPolicySha256":F.sha(self.policy),
            "stageEvent":"pull_request","retentionControlCommit":COMMIT,"stageRunId":CI,"stageAttempt":ATTEMPT,
            "stageArtifactId":"404","stageArtifactDigest":"sha256:"+"a"*64,"primaryZipSha256":hashes[F.PACKAGE],"publicAssets":hashes}
        write(approval,synthetic)
        F.verify_ci_promotion(self.policy,approval,self.out,COMMIT,CI,ATTEMPT,"404","sha256:"+"a"*64,hashes[F.PACKAGE])
        with self.assertRaises(ValueError):F.verify_ci_promotion(self.policy,approval,self.out,COMMIT,CI,ATTEMPT,"405","sha256:"+"a"*64,hashes[F.PACKAGE])

    def test_exact_fdd_package_only_and_promotion_reuses_zip(self):
        self.approve_fixture();self.prepare()
        archive=self.out/F.PACKAGE; digest=F.sha(archive)
        F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,digest)
        for package,variants in F.PACKAGES.items():
            with zipfile.ZipFile(self.out/package) as z:
                self.assertEqual(set(z.namelist()),{F.VARIANTS[v] for v in variants}|(F.LEGAL-{"LICENSES.zip"})|set(self.legal_entries)|{"START-HERE.txt","SHA256SUMS.txt"})
                for v in variants:
                    name=F.VARIANTS[v];self.assertEqual(z.read(name),(self.stage/"binaries"/name).read_bytes())
                for name,data in self.legal_entries.items():self.assertEqual(z.read(name),data)
                self.assertIn(b"Desktop Runtime",z.read("START-HERE.txt"))
        self.assertFalse(any(self.out.glob("*.exe")))
        self.assertEqual({p.name for p in self.out.iterdir() if p.is_file()}-{"release.json"}, F.PUBLIC_ASSETS)
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,"203",ATTEMPT,digest)
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,"9"*64)
        with archive.open("ab") as f:f.write(b"altered")
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,digest)

    def test_no_trusted_policy_or_exact_ci_run_is_blocked(self):
        with self.assertRaises(FileNotFoundError): self.prepare()
        self.approve_fixture()
        with self.assertRaises(ValueError):F.check_policy(self.policy,self.evidence,COMMIT,"999")
        self.assertFalse(self.out.exists())

    def test_no_reproduction_of_unreviewed_candidate(self):
        self.approve_fixture()
        other=self.root/"prior-ci-evidence"
        import shutil
        shutil.copytree(self.evidence,other)
        (self.evidence/"metadata-dev.json").write_text("different synthetic candidate",encoding="utf-8")
        with self.assertRaises(ValueError):F.prepare(self.policy,self.stage,other,self.out,COMMIT,CI,STAGE,ATTEMPT)
        self.assertFalse(self.out.exists())
        shutil.copy2(other/"metadata-dev.json",self.evidence/"metadata-dev.json")
        (self.stage/"binaries/Opti.Dev.exe").write_bytes(b"different test candidate")
        with self.assertRaises(ValueError):self.prepare()

    def test_omitted_or_changed_original_notice_blocks_even_with_new_zip_hash(self):
        path=self.notice_src/"LICENSES.zip"
        with zipfile.ZipFile(path,"w") as z:
            for n,t in self.legal_entries.items():
                if "THIRD-PARTY-NOTICES" not in n:z.writestr(n,t)
        self.approval["distributionFiles"]["LICENSES.zip"]["sha256"]=F.sha(path)
        self.approve_fixture()
        with self.assertRaises(ValueError): self.prepare()

    def test_missing_exact_native_or_other_package_review_blocks(self):
        del self.approval["rightsReview"]["exactPackageDecisions"]["pkg:nuget/fixture.apache@2.0"]
        self.approve_fixture()
        with self.assertRaises(ValueError): self.prepare()

    def test_deterministic_text_only_notice_zip_and_manifest_member_tamper(self):
        other=self.root/"other-notices.zip";F.compose_notices(self.notice_src,other)
        self.assertEqual(F.sha(other),F.sha(self.notice_src/"LICENSES.zip"))
        self.manifest["packages"][1]["includedMembers"][0]["sha256"]="a"*64
        write(self.notice_src/"NOTICE-MANIFEST.json",self.manifest)
        self.approval["distributionFiles"]["NOTICE-MANIFEST.json"]["sha256"]=F.sha(self.notice_src/"NOTICE-MANIFEST.json")
        self.approve_fixture()
        with self.assertRaises(ValueError):self.prepare()

    def test_variant_cannot_omit_text_even_when_all_outer_hashes_recomputed(self):
        self.approve_fixture();self.prepare()
        digest=F.sha(self.out/F.PACKAGE)
        chosen=self.out/"Opti-2.2.0-preview-dev-win-x64.zip"
        with zipfile.ZipFile(chosen) as z:entries={n:z.read(n) for n in z.namelist() if not n.endswith("THIRD-PARTY-NOTICES.TXT")}
        with zipfile.ZipFile(chosen,"w") as z:
            for n,data in entries.items():z.writestr(n,data)
        (self.out/"ZIP-SHA256SUMS.txt").write_bytes(F.checksum_manifest({name:F.sha(self.out/name) for name in set(F.PACKAGES)|{"LICENSES.zip"}}))
        (self.out/"RELEASE-SHA256SUMS.txt").write_bytes(F.checksum_manifest({name:F.sha(self.out/name) for name in F.PUBLIC_ASSETS-{"RELEASE-SHA256SUMS.txt"}}))
        receipt=F.json_read(self.out/"release.json");receipt["publicAssets"]={name:F.sha(self.out/name) for name in F.PUBLIC_ASSETS}
        write(self.out/"release.json",receipt)
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,digest)

    def test_tampered_variant_or_companion_blocks_promotion(self):
        self.approve_fixture();self.prepare()
        digest=F.sha(self.out/F.PACKAGE)
        chosen=self.out/"Opti-2.2.0-preview-dev-win-x64.zip"
        original=chosen.read_bytes()
        with chosen.open("ab") as f:f.write(b"altered variant")
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,digest)
        chosen.write_bytes(original)
        (self.out/"THIRD-PARTY-NOTICES.md").write_text("wrong notice",encoding="utf-8")
        with self.assertRaises(ValueError):F.verify(self.policy,self.out,COMMIT,CI,STAGE,ATTEMPT,digest)

    def test_native_or_scd_member_is_disallowed_even_with_updated_policy_hash(self):
        self.inv["variants"]["dev"]["manifestMembers"]["PresentationNative_cor3.dll"]={"sha256":"d"*64,"bytes":1,"sourceKind":"Opti project or bundle metadata"}
        write(self.evidence/"fdd-inventory.json",self.inv);self.seal();self.approve_fixture()
        with self.assertRaises(ValueError):self.prepare()

    def test_hidden_smoke_and_guard_flags_required_even_when_review_digest_matches(self):
        path=self.evidence/"metadata-dev.json";m=F.json_read(path);m["assemblies"]["Opti"]["OptiDevBuild"]="false"
        write(path,m);self.seal();self.approve_fixture()
        with self.assertRaises(ValueError):self.prepare()


class FddWorkflowSourceTests(unittest.TestCase):
    def test_ci_retention_scoped_and_only_after_prior_green_jobs(self):
        ci=(ROOT/".github/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertIn("needs: [test, preview-evidence]",ci)
        self.assertIn("github.event.number == 11",ci)
        self.assertIn("github.event.pull_request.head.ref == 'roadmap/2.2.0-preview'",ci)
        self.assertIn("retain-ci-test",ci)
        self.assertIn("path: ${{ runner.temp }}/opti-fdd-ci-test-pack/",ci)
        self.assertNotIn("path: ${{ runner.temp }}/opti-preview-fdd/binaries",ci)

    def test_committed_notice_material_is_exact_and_zip_is_deterministic(self):
        source=ROOT/"build/fdd-notice-materials"
        manifest=F.json_read(source/"NOTICE-MANIFEST.json")
        self.assertEqual(len(manifest["packages"]),17)
        self.assertEqual(len(manifest["documents"]),16)
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"LICENSES.zip"
            self.assertEqual(len(F.compose_notices(source,path)),16)
            self.assertEqual(F.sha(path),"91f076eb18c19bc583da4a12851c729f4c63f8bd2b0d074ba74d1b03968c2bcb")
            with zipfile.ZipFile(path) as z:self.assertTrue(all(not n.lower().endswith(".exe") for n in z.namelist()))

    def test_only_audited_optional_eventlog_delta_can_select_notices(self):
        import copy
        source=ROOT/"build/fdd-notice-materials"
        manifest=F.json_read(source/"NOTICE-MANIFEST.json")
        inventory={"packages":[p for p in manifest["packages"] if p["name"]!="System.Diagnostics.EventLog"],
                   "variants":{"ordinary":{"manifestMembers":{}},"dev":{"manifestMembers":{}}}}
        with tempfile.TemporaryDirectory() as temp:
            dest=Path(temp)/"selected"
            self.assertEqual(len(F.compose_selected_notices(source,inventory,dest)),15)
            self.assertEqual(F.sha(dest/"LICENSES.zip"),"e84bce90b1db9204b2acd6cdbbac6b677bd4514f43ebafcf8619957ac46b80b0")
            self.assertEqual(F.sha(dest/"NOTICE-MANIFEST.json"),"250d481cc891170159cb6d4611aef0fd96c5cad788b547587f3139cd591f579b")
            selected=F.json_read(dest/"NOTICE-MANIFEST.json")
            self.assertEqual(len(selected["packages"]),16)
            self.assertIn("licenses/upstream/dotnet-runtime/10.0.0/THIRD-PARTY-NOTICES.TXT",selected["documents"])
            self.assertNotIn("System.Diagnostics.EventLog",(dest/"THIRD-PARTY-NOTICES.md").read_text(encoding="utf-8"))
        extra_missing=copy.deepcopy(inventory);extra_missing["packages"].pop()
        with self.assertRaises(ValueError):F.select_notice_source(source,extra_missing)
        wrong_version=copy.deepcopy(inventory);wrong_version["packages"][0]["version"]="9.0.0"
        with self.assertRaises(ValueError):F.select_notice_source(source,wrong_version)
        still_present=copy.deepcopy(inventory);still_present["variants"]["dev"]["manifestMembers"]["arm64/SYSTEM.DIAGNOSTICS.EVENTLOG.MESSAGES.DLL"]={}
        with self.assertRaises(ValueError):F.select_notice_source(source,still_present)

    def test_comment_guard_and_archive_gate_allow_exact_same_public_assets(self):
        spec=importlib.util.spec_from_file_location("comment_guard",ROOT/"build/preview-fdd-comment-guard.py")
        guard=importlib.util.module_from_spec(spec);spec.loader.exec_module(guard)
        self.assertEqual(guard.PUBLIC_ASSETS,F.PUBLIC_ASSETS)
        self.assertEqual(guard.LEGAL,F.LEGAL)
        self.assertEqual(guard.PRIMARY_ZIP,F.PACKAGE)

    def test_owner_comment_or_manual_never_raw_upload_or_rebuild(self):
        stage=(ROOT/".github/workflows/preview-fdd-stage.yml").read_text(encoding="utf-8")
        promote=(ROOT/".github/workflows/release-fdd.yml").read_text(encoding="utf-8")
        for text in (stage,promote):
            self.assertIn("  workflow_dispatch:",text)
            self.assertIn("  issue_comment:\n    types: [created]",text)
            self.assertIn("github.actor_id == '75032967'",text)
            self.assertIn("github.repository_id == '1449877776'",text)
            self.assertIn("github.event.issue.number == 11",text)
            self.assertIn("github.event.comment.author_association == 'OWNER'",text)
            self.assertIn("github.run_attempt == 1",text)
            self.assertIn("needs: authorize",text)
            self.assertIn("assert-live-fdd-control.ps1",text)
            self.assertNotIn("${{ github.event.comment.body }}",text)
            self.assertNotIn("  push:",text)
            self.assertNotIn("  pull_request:",text)
            self.assertIn("github.ref == 'refs/heads/main'",text)
            self.assertIn("artifact-ids:",text)
        self.assertIn("/opti-stage v2.2.0-preview",stage)
        self.assertIn("/opti-promote v2.2.0-preview",promote)
        self.assertIn("APPROVED_PUBLIC_ASSETS",promote)
        self.assertIn("RETENTION_CONTROL",promote)
        self.assertIn("verify-ci-promote",promote)
        self.assertIn("owner-manual-ci",promote)
        resolver=(ROOT/"build/resolve-fdd-workflow-authorization.ps1").read_text(encoding="utf-8")
        self.assertIn("--manual-ci-promote",resolver)
        self.assertIn("stageEvent",resolver)
        self.assertIn("opti-preview-fdd-test-$env:EXPECTED_COMMIT",promote)
        self.assertIn("opti-reviewed-fdd/",stage)
        self.assertNotIn("opti-fdd-retention/binaries",stage)
        self.assertNotIn("dotnet publish",promote)
        self.assertNotIn("preview-fdd-evidence.ps1",promote)
        self.assertIn("RequireAbsent",promote)
        for name in F.PUBLIC_ASSETS:self.assertIn(name,promote)
        self.assertIn("foreach ($n in $names)",promote)
        self.assertNotIn("'Opti.exe'",promote)
        self.assertNotIn("'Opti.Dev.exe'",promote)


if __name__=="__main__":unittest.main()
