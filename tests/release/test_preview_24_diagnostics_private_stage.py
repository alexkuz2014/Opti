"""Synthetic exact 2.4 preview.4 packaging/version/authorization receipts only; no native action or CI."""
from copy import deepcopy
import unittest
import zipfile

import test_preview_235_private_stage as prior
import test_preview_235_feedback_private_stage as feedback
import test_preview_fdd_inventory as static

P = prior.P
F = P.OPTI24_DIAGNOSTICS
COMMIT, TREE, RUN, ATTEMPT, PR = prior.COMMIT, prior.TREE, prior.RUN, prior.ATTEMPT, prior.PR
MATERIALS = prior.ROOT/'build/preview-24-diagnostics-test-materials'


class Private24DiagnosticsStageTests(unittest.TestCase):
    def setUp(self):
        fixture = feedback.FeedbackStageTests('test_exact_distinct_version_and_native_readonly_receipt_not_release_or_frame_proof')
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.fixture = fixture
        self.stage, self.out, self.evidence = fixture.stage, fixture.out, fixture.evidence
        self.source = P.source_identity(COMMIT, TREE, F)
        self.ci = P.ci_identity(RUN, ATTEMPT, PR, F.head_ref, F.base_commit, F)
        fixture.fixture.inv['source'] = self.source
        prior.prior.old.write(self.evidence/'fdd-inventory.json', fixture.fixture.inv)
        for variant in P.I.VARIANTS:
            path = self.evidence/f'metadata-{variant}.json'
            md = P.P.read_json(path); md['version'] = F.version
            for row in md['assemblies'].values(): row['InformationalVersion'] = F.version+'+'+COMMIT
            prior.prior.old.write(path, md)
        self.proof_path = self.evidence/'workload-native-proof.json'
        self.proof = dict(fixture.proof, source=self.source, ci=self.ci)
        prior.prior.old.write(self.proof_path, self.proof)

    def pack(self, materials=MATERIALS):
        P.finalize_and_pack(self.stage,self.fixture.fixture.f.notice_src,materials,
                            COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit,F)

    def verify(self, config=F, attempt=ATTEMPT):
        P.verify_test_artifacts(self.out,self.fixture.fixture.f.notice_src,MATERIALS,
                                COMMIT,TREE,RUN,attempt,PR,config.head_ref,config.base_commit or prior.BASE_COMMIT,config)

    def test_exact_package_preserves_tested_bytes_not_native_trial_approval(self):
        self.pack(); self.verify()
        self.assertEqual({p.name for p in self.out.iterdir()}, {F.package,F.receipt,F.checksums,'evidence','notice-materials'})
        receipt=P.P.read_json(self.out/F.receipt)
        self.assertEqual(receipt['source'],self.source)
        self.assertEqual(receipt['ci'],self.ci)
        self.assertEqual(receipt['status'],F.status)
        self.assertEqual(receipt['schema'],F.schema)
        self.assertEqual(receipt['nativeAcceptance'],'not-executed')
        self.assertEqual(receipt['windowsReadOnlyProof'],self.proof)
        self.assertEqual(receipt['closedLoopTrial'], {'productionAvailable':False,
                         'ownChildProof':'not-verified-by-this-stage','gameFrameBenefit':'not-verified'})
        self.assertEqual(receipt['signature'],'unsigned')
        self.assertEqual(receipt['rightsReview'],'required-separate-current-candidate-review')
        self.assertNotEqual(F.package,P.OPTI24_BRAIN.package)
        self.assertFalse(any(self.out.glob('*.exe')))
        self.assertFalse((self.out/'release.json').exists())
        with zipfile.ZipFile(self.out/F.package) as archive:
            self.assertEqual(set(archive.namelist()),set(P.I.VARIANTS.values())|P.P.TEST_DOCS|
                             (P.P.NOTICE_FILES-{'LICENSES.zip'})|set(self.fixture.fixture.f.legal_entries)|{'SHA256SUMS.txt'})
            for name in P.I.VARIANTS.values(): self.assertEqual(archive.read(name),(self.stage/'binaries'/name).read_bytes())
            for name,data in self.fixture.fixture.f.legal_entries.items(): self.assertEqual(archive.read(name),data)
            self.assertEqual(archive.read('SHA256SUMS.txt'),P.P.checksum_manifest(
                {name:P.P.digest(archive.read(name)) for name in archive.namelist() if name!='SHA256SUMS.txt'}))
        with self.assertRaises((ValueError,OSError)): self.verify(P.OPTI24_BRAIN)
        with self.assertRaises(ValueError): self.verify(attempt='2')
        with self.assertRaises(ValueError): P.P.N.validate_evidence(self.out/'evidence',COMMIT)
        receipt['closedLoopTrial']['ownChildProof']='positive'
        prior.prior.old.write(self.out/F.receipt,receipt)
        with self.assertRaises(ValueError): self.verify()

    def test_exact_readonly_gate_required_no_fixture_artefacts_or_raw_fields(self):
        self.proof_path.unlink()
        with self.assertRaises((ValueError,OSError)): self.pack()
        for bad in ({'passiveBrainPositive':False},{'ownProcessCountersPositive':0},{'productionCohortAccepted':False},
                    {'source':dict(self.source,version=P.OPTI24_BRAIN.version)},{'ci':dict(self.ci,runAttempt='2')},
                    {'nativeTrialProof':True},{'rawPath':'synthetic'}):
            with self.subTest(bad=bad):
                prior.prior.old.write(self.proof_path,dict(self.proof,**bad))
                with self.assertRaises(ValueError): self.pack()
        prior.prior.old.write(self.proof_path,self.proof)
        (self.evidence/'own-child-fixture.log').write_text('synthetic unrelated log')
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_exact_version_docs_and_graph_no_old_stage_relabel(self):
        for materials in (feedback.MATERIALS,prior.MATERIALS,prior.prior.MATERIALS, prior.ROOT/'build/preview-24-brain-test-materials'):
            with self.assertRaises(ValueError): P.P.test_docs(materials,expected_version=F.version)
        with self.assertRaises(ValueError): P.P.test_docs(MATERIALS,expected_version=P.OPTI24_BRAIN.version)
        with self.assertRaises(ValueError): self.pack(prior.ROOT/'build/preview-24-brain-test-materials')
        files,deps,config=static.fixture()
        expected=P.I.framework_contract(files,deps,config)
        declared=deepcopy(deps)
        libs={key.replace('/2.2.0-preview','/'+F.version):value for key,value in declared['libraries'].items()}
        declared['libraries']=libs;declared['targets'][P.C.TARGET]={key:{} for key in libs}
        self.assertEqual(P.I.framework_contract(files,declared,config,expected_version=F.version),expected)
        for v in (P.FEEDBACK.version,P.VERSION,P.OPTI24.version,P.OPTI24_FEEDBACK.version,P.OPTI24_BRAIN.version,'2.4.0','2.4.0-preview.1'):
            with self.assertRaises(ValueError): P.I.framework_contract(files,declared,config,expected_version=v)

    def test_startup_exact_new_version_and_only_bounded_fields(self):
        path=self.fixture.fixture.f.root/'startup24.json'
        data=dict.fromkeys(('hardware','collectorStatus','diagnostics','measurements','actions','syntheticDemo','systemObservation','analysisCollectedAtUtc'))
        data.update(schema='opti.dev.share.v1',createdAtUtc='2030-01-02T03:04:05Z',stage='startup',includedSections='hardware, collectorStatus, diagnostics, measurements, actions, syntheticDemo, systemObservation, monitoring, reliabilityEvidence, browserMemory, adaptive, workloadResources, uiIssues, resumeTasks, gpuResources',
                    build={'appVersion':F.version,'sourceRevisionId':COMMIT,'devBuild':True,'legacyDevRawExportEnabled':False,
                           'legacyEtwBlocked':True,'experimentalNativeControlCompiledIn':True,'includeExperimentalCapture':True,
                           'nativeCaptureAvailable':False,'publicUpdateChannel':False})
        prior.prior.old.write(path,data); P.verify_dev_report(path,COMMIT,F)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT,P.OPTI24_BRAIN)
        # Both optional aggregate sections must be absent in an unselected startup smoke.
        expected = data['includedSections']
        for value in ('all', expected+', securityEvidence', expected+', idleHardwareEvidence'):
            data['includedSections']=value;prior.prior.old.write(path,data)
            with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT,F)
        data['includedSections']=expected
        data['closedLoopTrial']={};prior.prior.old.write(path,data)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT,F)


class Private24DiagnosticsContextTests(unittest.TestCase):
    def setUp(self):
        old=prior.TrustedContextTests()
        self.event=old.event(); self.env=dict(old.env(),RUNNER_ENVIRONMENT='github-hosted',RUNNER_ARCH='X64')
        self.event['pull_request']['head']['ref']=F.head_ref
        self.event['pull_request']['base'].update(ref=F.base_ref,sha=F.base_commit)

    def check(self,event=None,env=None,attempt=ATTEMPT,base=F.base_commit):
        P.validate_ci_context(self.event if event is None else event,self.env if env is None else env,
                              COMMIT,TREE,RUN,attempt,PR,F.head_ref,base,F)

    def test_exact_fresh_hosted_attempt_only(self):
        self.check()
        for key,value in (('RUNNER_ENVIRONMENT','self-hosted'),('RUNNER_ARCH','ARM64'),('GITHUB_EVENT_NAME','workflow_dispatch'),
                          ('GITHUB_REPOSITORY_ID','99'),('GITHUB_RUN_ATTEMPT','2')):
            with self.subTest(key=key):
                with self.assertRaises(ValueError): self.check(env=dict(self.env,**{key:value}))
        with self.assertRaises(ValueError): self.check(env=dict(self.env,GITHUB_RUN_ATTEMPT='2'),attempt='2')
        for action in ('reopened','synchronize','ready_for_review','closed'):
            with self.assertRaises(ValueError): self.check(event=dict(self.event,action=action))
        for key,value in (('ref','main'),('sha','c'*40),('repo',{'id':11})):
            for side in ('head','base'):
                ev=deepcopy(self.event);ev['pull_request'][side][key]=value
                with self.assertRaises(ValueError): self.check(event=ev)
        with self.assertRaises(ValueError): self.check(base=P.OPTI24_BRAIN.base_commit)
        with self.assertRaises(ValueError): P.validate_ci_context(self.event,self.env,COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit,P.OPTI24_BRAIN)

    def test_explicit_reused_fdd_stage_unchanged_native_and_shipping_boundaries(self):
        root=prior.ROOT
        script=(root/'build/stage-235-preview-fdd.ps1').read_text(encoding='utf-8')
        for value in ('[switch]$Opti24DiagnosticsPreview','[switch]$FeedbackPreview',F.head_ref,F.base_ref,F.base_commit,F.receipt,
                      "$Opti24ProductProofHead -cne $ExpectedCommit","$PassiveBrainProofHead -cne $ExpectedCommit",
                      "$env:RUNNER_ENVIRONMENT -cne 'github-hosted'","$env:GITHUB_RUN_ATTEMPT -cne '1'",
                      'OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE','OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED',
                      'ordinaryDevReportRefused=$true','nativeCaptureRan=$false',"'--self-contained','false'",
                      'OptiBlockUnsafeLegacyEtw=true','OptiPublicUpdateChannel=false','--opti24-diagnostics-preview'):
            self.assertIn(value,script)
        for token in ('git push','git tag','gh release','upload-artifact','OPTI_ECOQOS_OWNED_CHILD_WINDOWS_SMOKE','OPTI_NATIVE_ETW_SMOKE_AUTHORIZED','OPTI_RESUME_TASK_WINDOWS_SMOKE'):
            self.assertNotIn(token,script)
        self.assertIn('<Version>'+P.OPTI24_DIAGNOSTICS.version+'</Version>',(root/'Directory.Build.props').read_text())
        self.assertIn('/preview-24-diagnostics-test-materials/* -text',(root/'build/.gitattributes').read_text())
        for doc in MATERIALS.iterdir():
            raw=doc.read_bytes();self.assertNotIn(b'\r',raw);self.assertFalse(raw.startswith(b'\xef\xbb\xbf'))
            self.assertTrue(raw.decode('utf-8').endswith('\n'))


if __name__=='__main__': unittest.main()
