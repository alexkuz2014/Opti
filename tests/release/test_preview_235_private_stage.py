"""Private 2.3.5 stage tests use only synthetic fixture bytes, never product/CI or release actions."""
from copy import deepcopy
import importlib.util
from pathlib import Path
import unittest
import zipfile

import test_preview_23_private_stage as prior
import test_preview_fdd_inventory as static

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('private_235', ROOT/'build/preview-235-private-stage.py')
P = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(P)
COMMIT,TREE = prior.COMMIT,prior.TREE
RUN,ATTEMPT = prior.RUN,prior.ATTEMPT
# Arbitrary synthetic positive PR: the caller must pin the actual observed PR, not this number.
PR,REF = '37','dots/opti-2.3.5-brain-preview-20261228'
BASE_REF,BASE_COMMIT='dots/opti-2.3.0-engineering-20261228','e'*40
MATERIALS = ROOT/'build/preview-235-test-materials'


class Private235StageTests(unittest.TestCase):
    def setUp(self):
        fixture=prior.PrivateStageTests('test_exact_private_package_and_all_notice_bytes_no_old_release_receipt')
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.f=fixture.f
        self.out=fixture.out
        self.evidence=fixture.evidence
        self.inv=fixture.inv
        self.inv['source']['version']=P.VERSION
        prior.old.write(self.evidence/'fdd-inventory.json',self.inv)
        for v in P.I.VARIANTS:
            path=self.evidence/f'metadata-{v}.json'
            metadata=P.P.read_json(path); metadata['version']=P.VERSION
            for assembly in metadata['assemblies'].values():
                assembly['InformationalVersion']=P.VERSION+'+'+COMMIT
            prior.old.write(path,metadata)

    def pack(self,material=MATERIALS):
        P.finalize_and_pack(self.f.stage,self.f.notice_src,material,COMMIT,TREE,RUN,ATTEMPT,PR,REF,BASE_COMMIT)

    def verify(self,run=RUN,attempt=ATTEMPT,pr=PR,ref=REF,base_commit=BASE_COMMIT):
        P.verify_test_artifacts(self.out,self.f.notice_src,MATERIALS,COMMIT,TREE,run,attempt,pr,ref,base_commit)

    def test_exact_distinct_test_archive_all_notice_and_binary_bytes_no_release_receipt(self):
        self.pack(); self.verify()
        self.assertFalse(self.f.policy.exists())
        self.assertEqual({p.name for p in self.out.iterdir()}, {P.PACKAGE,P.RECEIPT,P.CHECKSUMS,'evidence','notice-materials'})
        self.assertNotEqual(P.PACKAGE,prior.P.PACKAGE)
        self.assertNotEqual(P.RECEIPT,prior.P.RECEIPT)
        receipt=P.P.read_json(self.out/P.RECEIPT)
        self.assertEqual(receipt['status'],P.STATUS)
        self.assertEqual(receipt['schema'],P.SCHEMA)
        self.assertEqual(receipt['source']['version'],P.VERSION)
        self.assertEqual(receipt['ci'],{'runId':RUN,'runAttempt':ATTEMPT,'repositoryId':'1449877776',
                                       'prNumber':int(PR),'headRef':REF,'baseRef':BASE_REF,'baseSha':BASE_COMMIT})
        self.assertEqual(receipt['artifacts'],self.f.hashes)
        self.assertEqual(receipt['rightsReview'],'required-separate-current-candidate-review')
        self.assertEqual(receipt['nativeAcceptance'],'not-executed')
        with zipfile.ZipFile(self.out/P.PACKAGE) as z:
            self.assertEqual(set(z.namelist()),set(P.I.VARIANTS.values())|P.P.TEST_DOCS|
                             (P.P.NOTICE_FILES-{'LICENSES.zip'})|set(self.f.legal_entries)|{'SHA256SUMS.txt'})
            for name in P.I.VARIANTS.values():
                self.assertEqual(z.read(name),(self.f.stage/'binaries'/name).read_bytes())
            for name,data in self.f.legal_entries.items():
                self.assertEqual(z.read(name),data)
            self.assertEqual(z.read('SHA256SUMS.txt'),P.P.checksum_manifest(
                {name:P.P.digest(z.read(name)) for name in z.namelist() if name!='SHA256SUMS.txt'}))
        self.assertFalse(any(self.out.glob('*.exe')))
        self.assertFalse((self.out/'release.json').exists())
        with self.assertRaises(ValueError):
            P.P.verify_evidence(self.out/'evidence',COMMIT,TREE)
        with self.assertRaises(ValueError):
            P.P.N.validate_evidence(self.out/'evidence',COMMIT)
        with self.assertRaises(ValueError):
            prior.P.verify_test_artifacts(self.out,self.f.notice_src,MATERIALS,COMMIT,TREE,RUN,ATTEMPT)

    def test_reject_stale_or_wrong_retention_identity(self):
        self.pack(); self.verify()
        for changes in ({'run':'999'},{'attempt':'2'},{'pr':'14'},{'pr':'38'},
                        {'ref':prior.P.ci_identity(RUN,ATTEMPT)['headRef']},{'base_commit':'f'*40}):
            with self.subTest(changes=changes):
                with self.assertRaises(ValueError): self.verify(**changes)
        with (self.out/P.PACKAGE).open('ab') as stream:
            stream.write(b'changed test archive bytes')
        with self.assertRaises(ValueError): self.verify()

    def test_no_incomplete_notice_or_member_mapping(self):
        self.f.manifest['packages'][1]['includedMembers'][0]['sha256']='1'*64
        prior.old.write(self.f.notice_src/'NOTICE-MANIFEST.json',self.f.manifest)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_no_missing_hidden_smoke(self):
        smoke=P.P.read_json(self.evidence/'smoke.json'); smoke['ordinaryDevReportRefused']=False
        prior.old.write(self.evidence/'smoke.json',smoke)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_no_relabeling_old_source_or_metadata(self):
        for v in ('2.2.0-preview','2.3.0-preview','2.3.5'):
            self.inv['source']['version']=v
            prior.old.write(self.evidence/'fdd-inventory.json',self.inv)
            with self.assertRaises(ValueError): self.pack()
        self.inv['source']['version']=P.VERSION
        prior.old.write(self.evidence/'fdd-inventory.json',self.inv)
        path=self.evidence/'metadata-dev.json'
        md=P.P.read_json(path)
        md['version']='2.3.0-preview'
        prior.old.write(path,md)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_no_false_native_readiness_or_extra_evidence(self):
        path=self.evidence/'metadata-dev.json'
        md=P.P.read_json(path)
        md['assemblies']['Opti']['OptiNativeCaptureAvailable']='true'
        prior.old.write(path,md)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_old_test_docs_refused(self):
        with self.assertRaises(ValueError): self.pack(prior.MATERIALS)
        self.assertFalse(self.out.exists())

    def test_startup_exact_new_version_and_only_bounded_fields(self):
        path=self.f.root/'startup.json'
        data=dict.fromkeys(('hardware','collectorStatus','diagnostics','measurements','actions',
                            'syntheticDemo','systemObservation','analysisCollectedAtUtc'))
        data.update(schema='opti.dev.share.v1',createdAtUtc='2030-01-02T03:04:05Z',stage='startup',includedSections='all',
                    build={'appVersion': P.VERSION, 'sourceRevisionId': COMMIT,'devBuild':True,'legacyDevRawExportEnabled':False,
                           'legacyEtwBlocked':True,'experimentalNativeControlCompiledIn':True,'includeExperimentalCapture':True,
                           'nativeCaptureAvailable':False,'publicUpdateChannel':False})
        prior.old.write(path,data); P.verify_dev_report(path,COMMIT)
        with self.assertRaises(ValueError): prior.P.verify_dev_report(path,COMMIT)
        data['build']['appVersion']='2.3.0-preview'; prior.old.write(path,data)
        prior.P.verify_dev_report(path,COMMIT)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT)
        data['build']['appVersion']=P.VERSION; data['monitoring']={}; prior.old.write(path,data)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT)

    def test_exact_inventory_version_third_opt_in_old_contracts_unchanged(self):
        files,deps,config=static.fixture()
        expected=P.I.framework_contract(files,deps,config)
        for version in ('2.3.0-preview',P.VERSION):
            declared=deepcopy(deps)
            libs={key.replace('/2.2.0-preview','/'+version):value for key,value in declared['libraries'].items()}
            declared['libraries']=libs;declared['targets'][P.C.TARGET]={key:{} for key in libs}
            with self.assertRaises(ValueError): P.I.framework_contract(files,declared,config)
            self.assertEqual(P.I.framework_contract(files,declared,config,expected_version=version),expected)
            with self.assertRaises(ValueError): P.I.framework_contract(files,declared,config,expected_version='2.3.5')
        self.assertEqual(P.I.evidence_status('2.2.0-preview'),'PRIVATE_EVIDENCE_ONLY_RIGHTS_REVIEW_REQUIRED')
        self.assertNotEqual(P.I.evidence_status(P.VERSION),P.I.evidence_status('2.3.0-preview'))


class TrustedContextTests(unittest.TestCase):
    def event(self):
        return {'action':'opened','number':int(PR),'repository':{'id':1449877776},
                'pull_request':{'number':int(PR),'head':{'repo':{'id':1449877776},'ref':REF,'sha':COMMIT},
                                'base':{'repo':{'id':1449877776},'ref':BASE_REF,'sha':BASE_COMMIT}}}

    def env(self):
        return {'GITHUB_ACTIONS':'true','RUNNER_OS':'Windows','GITHUB_EVENT_NAME':'pull_request',
                'GITHUB_REPOSITORY_ID':'1449877776','GITHUB_REPOSITORY':'alexkuz2014/Opti',
                'GITHUB_RUN_ID':RUN,'GITHUB_RUN_ATTEMPT':ATTEMPT}

    def check(self,event=None,env=None,pr=PR,ref=REF,base_commit=BASE_COMMIT):
        P.validate_ci_context(self.event() if event is None else event,self.env() if env is None else env,
                              COMMIT,TREE,RUN,ATTEMPT,pr,ref,base_commit)

    def test_only_exact_branch_and_canonical_positive_pr(self):
        self.check()
        for number in ('0','-1','01','2147483648','1.0','14','38'):
            with self.subTest(number=number):
                with self.assertRaises(ValueError): self.check(pr=number)
        with self.assertRaises(ValueError):
            self.check(ref=prior.P.ci_identity(RUN,ATTEMPT)['headRef'])

    def test_requires_exact_immutable_stacked_base_commit(self):
        for base_commit in ('0'*40,'e'*39,'f'*40, 'E'*40):
            with self.subTest(base_commit=base_commit):
                with self.assertRaises(ValueError): self.check(base_commit=base_commit)

    def test_wrong_event_head_base_repo_pr_or_action_refused(self):
        for keys,v in ((('repository','id'),1),(('number',),14),
                       (('pull_request','number'),14),(('pull_request','number'),str(PR)),
                       (('pull_request','head','repo','id'),1),(('pull_request','base','repo','id'),1),
                       (('pull_request','head','sha'),'c'*40),(('pull_request','head','ref'),'main'),
                       (('pull_request','base','ref'),'main'),(('pull_request','base','sha'),'f'*40),(('action',),'closed')):
            event=self.event(); target=event
            for key in keys[:-1]: target=target[key]
            target[keys[-1]]=v
            with self.subTest(keys=keys):
                with self.assertRaises(ValueError): self.check(event=event)

    def test_wrong_runner_context_refused(self):
        for key,v in (('GITHUB_ACTIONS','false'),('RUNNER_OS','Linux'),('GITHUB_EVENT_NAME','workflow_dispatch'),
                      ('GITHUB_REPOSITORY_ID','99'),('GITHUB_REPOSITORY','other/Opti'),
                      ('GITHUB_RUN_ID','999'),('GITHUB_RUN_ATTEMPT','2')):
            env=self.env();env[key]=v
            with self.subTest(key=key):
                with self.assertRaises(ValueError): self.check(env=env)

    def test_static_windows_entry_pinned_identity_smokes_and_no_publication_commands(self):
        source=(ROOT/'build/stage-235-preview-fdd.ps1').read_text(encoding='utf-8')
        for token in ('$ExpectedCommit','$ExpectedTree','$ExpectedHeadRef','2.3.5-preview','pull_request',
                      '[ValidateRange(1,2147483647)][int]$ExpectedPrNumber','[int]$event.number -ne $ExpectedPrNumber',
                      '[int]$pr.number -ne $ExpectedPrNumber',REF,BASE_REF,'$pr.base.sha -cne $ExpectedBaseCommit','--expected-base-commit','OptiBlockUnsafeLegacyEtw=true',
                      'OptiIncludeExperimentalCapture=true','OptiPublicUpdateChannel=false',
                      'windows-ui-smoke.ps1','--smoke-dev-report','else { 2 }','verify-dev-report',
                      'finalize-and-pack','test-artifacts/private-test-receipt-235.json','--expected-pr-number',
                      'Source must already declare the exact new 2.3.5-preview'):
            self.assertIn(token,source)
        for token in ('gh release','git push','git tag','preview-fdd-approval.json','release.json',
                      'upload-artifact','promotion-approval.json','-ne 14','2.3.0-preview'):
            self.assertNotIn(token,source)


if __name__=='__main__': unittest.main()
