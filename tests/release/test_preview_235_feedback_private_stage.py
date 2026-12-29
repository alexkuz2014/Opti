"""Synthetic packaged bytes/identity fixtures only; actual Windows marker proof runs separately."""
from copy import deepcopy
from hashlib import sha256
from pathlib import Path
import subprocess
import unittest
import zipfile

import test_preview_235_private_stage as prior
import test_preview_fdd_inventory as static

P = prior.P
F = P.FEEDBACK
COMMIT, TREE, RUN, ATTEMPT, PR = prior.COMMIT, prior.TREE, prior.RUN, prior.ATTEMPT, prior.PR
MATERIALS = prior.ROOT/'build/preview-235-feedback-test-materials'

# These files are historical test inputs, not active CI or build policy. Exact original bytes are required.
HISTORICAL_CI_SHA256 = '3425c0c32b5b989145f8552c099bd55b1eb90ce625b589b492246a3100c772da'
HISTORICAL_PROPS_SHA256 = 'ec811971dd04244225548dbfa1a397c61fd3fd87475f89f627e913bc8bf2be59'
ACTIVE_CI_SHA256 = 'd4f51baa1541140bc953830a677b78edc4aff6b02ac514ca5ca730f7d2355a4e'

def historical_text(test, name, expected_digest):
    raw = (prior.ROOT/'build/archive'/name).read_bytes()
    test.assertEqual(sha256(raw).hexdigest(), expected_digest)
    return raw.decode('utf-8')

def historical_preview_props(test):
    return historical_text(test, 'Directory.Build.preview4.props.txt', HISTORICAL_PROPS_SHA256)


class FeedbackStageTests(unittest.TestCase):
    def setUp(self):
        fixture = prior.Private235StageTests('test_exact_distinct_test_archive_all_notice_and_binary_bytes_no_release_receipt')
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.fixture = fixture
        self.stage, self.out, self.evidence = fixture.f.stage, fixture.out, fixture.evidence
        self.source = P.source_identity(COMMIT, TREE, F)
        self.ci = P.ci_identity(RUN, ATTEMPT, PR, F.head_ref, F.base_commit, F)
        fixture.inv['source'] = self.source
        prior.prior.old.write(self.evidence/'fdd-inventory.json', fixture.inv)
        for variant in P.I.VARIANTS:
            path = self.evidence/f'metadata-{variant}.json'
            md = P.P.read_json(path); md['version'] = F.version
            for row in md['assemblies'].values(): row['InformationalVersion'] = F.version+'+'+COMMIT
            prior.prior.old.write(path, md)
        self.proof_path = self.evidence/'workload-native-proof.json'
        self.proof = dict(schema='opti.windows.readonly-workload-proof.v1', source=self.source, ci=self.ci,
                          passiveBrainPositive=True, ownProcessCountersPositive=True, productionCohortAccepted=True,
                          privateResidentCoverage='not-confirmed')
        prior.prior.old.write(self.proof_path, self.proof)

    def pack(self, material=MATERIALS):
        P.finalize_and_pack(self.stage, self.fixture.f.notice_src, material, COMMIT, TREE, RUN, ATTEMPT, PR, F.head_ref, F.base_commit, F)

    def verify(self, config=F, run=RUN, attempt=ATTEMPT):
        P.verify_test_artifacts(self.out, self.fixture.f.notice_src, MATERIALS, COMMIT, TREE,
                                run, attempt, PR, config.head_ref, config.base_commit or prior.BASE_COMMIT, config)

    def test_exact_distinct_version_and_native_readonly_receipt_not_release_or_frame_proof(self):
        self.pack(); self.verify()
        self.assertEqual({p.name for p in self.out.iterdir()}, {F.package,F.receipt,F.checksums,'evidence','notice-materials'})
        receipt=P.P.read_json(self.out/F.receipt)
        self.assertEqual(receipt['source'],self.source)
        self.assertEqual(receipt['ci'],self.ci)
        self.assertEqual(receipt['schema'],F.schema)
        self.assertEqual(receipt['status'],F.status)
        self.assertEqual(receipt['nativeAcceptance'],'not-executed')
        self.assertEqual(receipt['windowsReadOnlyProof'],self.proof)
        self.assertEqual(receipt['signature'],'unsigned')
        self.assertEqual(receipt['rightsReview'],'required-separate-current-candidate-review')
        self.assertNotEqual(F.package,P.PACKAGE)
        self.assertNotEqual(F.receipt,P.RECEIPT)
        self.assertFalse(any(self.out.glob('*.exe')))
        self.assertFalse((self.out/'release.json').exists())
        with zipfile.ZipFile(self.out/F.package) as archive:
            self.assertEqual(set(archive.namelist()),set(P.I.VARIANTS.values())|P.P.TEST_DOCS|
                             (P.P.NOTICE_FILES-{'LICENSES.zip'})|set(self.fixture.f.legal_entries)|{'SHA256SUMS.txt'})
            for name in P.I.VARIANTS.values(): self.assertEqual(archive.read(name),(self.stage/'binaries'/name).read_bytes())
            for name,data in self.fixture.f.legal_entries.items(): self.assertEqual(archive.read(name),data)
            self.assertEqual(archive.read('SHA256SUMS.txt'),P.P.checksum_manifest(
                {name:P.P.digest(archive.read(name)) for name in archive.namelist() if name!='SHA256SUMS.txt'}))
        with self.assertRaises(ValueError): self.verify(config=P.ORIGINAL)
        with self.assertRaises(ValueError): self.verify(run='999')
        with self.assertRaises(ValueError): self.verify(attempt='2')
        with self.assertRaises(ValueError): P.P.N.validate_evidence(self.out/'evidence',COMMIT)

    def test_no_missing_skipped_false_raw_or_stale_workload_proof(self):
        self.proof_path.unlink()
        with self.assertRaises((ValueError,OSError)): self.pack()
        for bad in ({'passiveBrainPositive':False},{'ownProcessCountersPositive':False},{'productionCohortAccepted':0},
                    {'privateResidentCoverage':'unknown-arbitrary'},{'source':dict(self.source,tree='a'*40)},
                    {'ci':dict(self.ci,runAttempt='2')},{'rawPath':'do-not-serialize'}):
            with self.subTest(bad=bad):
                prior.prior.old.write(self.proof_path,dict(self.proof,**bad))
                with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_supported_ex2_optional_has_same_positive_separate_scope(self):
        self.proof['privateResidentCoverage']='available-on-own-process'
        prior.prior.old.write(self.proof_path,self.proof)
        self.pack(); self.verify()
        self.assertEqual(P.P.read_json(self.out/F.receipt)['windowsReadOnlyProof']['privateResidentCoverage'],'available-on-own-process')

    def test_new_and_old_version_test_docs_are_not_interchangeable(self):
        for material in (prior.MATERIALS, prior.prior.MATERIALS):
            with self.assertRaises(ValueError): P.P.test_docs(material,expected_version=F.version)
        with self.assertRaises(ValueError): P.P.test_docs(MATERIALS,expected_version=P.VERSION)
        with self.assertRaises(ValueError): self.pack(prior.MATERIALS)
        self.assertFalse(self.out.exists())

    def test_metadata_and_package_graph_exact_fourth_allowlist(self):
        files,deps,config=static.fixture()
        expected=P.I.framework_contract(files,deps,config)
        declared=deepcopy(deps)
        libs={key.replace('/2.2.0-preview','/'+F.version):value for key,value in declared['libraries'].items()}
        declared['libraries']=libs;declared['targets'][P.C.TARGET]={key:{} for key in libs}
        self.assertEqual(P.I.framework_contract(files,declared,config,expected_version=F.version),expected)
        for version in (P.VERSION,P.P.VERSION,'2.3.5-preview.3'):
            with self.assertRaises(ValueError): P.I.framework_contract(files,declared,config,expected_version=version)
        path=self.evidence/'metadata-dev.json'; md=P.P.read_json(path); md['version']=P.VERSION
        prior.prior.old.write(path,md)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_startup_version_and_no_additional_receipt_context(self):
        path=self.fixture.f.root/'startup.json'
        data=dict.fromkeys(('hardware','collectorStatus','diagnostics','measurements','actions','syntheticDemo','systemObservation','analysisCollectedAtUtc'))
        data.update(schema='opti.dev.share.v1',createdAtUtc='2030-01-02T03:04:05Z',stage='startup',includedSections='all',
                    build={'appVersion':F.version,'sourceRevisionId':COMMIT,'devBuild':True,'legacyDevRawExportEnabled':False,
                           'legacyEtwBlocked':True,'experimentalNativeControlCompiledIn':True,'includeExperimentalCapture':True,
                           'nativeCaptureAvailable':False,'publicUpdateChannel':False})
        prior.prior.old.write(path,data); P.verify_dev_report(path,COMMIT,F)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT)
        data['resumeTasks']={}; prior.prior.old.write(path,data)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT,F)


class FeedbackTrustedContextTests(unittest.TestCase):
    def test_explicit_closed_exact_branch_base_and_event_context(self):
        prior_context=prior.TrustedContextTests()
        event=prior_context.event(); env=prior_context.env()
        event['pull_request']['head']['ref']=F.head_ref
        event['pull_request']['base'].update(ref=F.base_ref,sha=F.base_commit)
        P.validate_ci_context(event,env,COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit,F)
        with self.assertRaises(ValueError): P.validate_ci_context(event,env,COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit)
        for base in (prior.BASE_COMMIT,'0'*40,'f'*40):
            modified=deepcopy(event);modified['pull_request']['base']['sha']=base
            with self.assertRaises(ValueError): P.validate_ci_context(modified,env,COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,base,F)
        for changes in (('head','ref','main'),('base','ref','main'),('head','sha','c'*40),('head','repo',{'id':11}),('base','repo',{'id':11})):
            modified=deepcopy(event); modified['pull_request'][changes[0]][changes[1]]=changes[2]
            with self.assertRaises(ValueError): P.validate_ci_context(modified,env,COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit,F)
        with self.assertRaises(ValueError): P.validate_ci_context(event,dict(env,GITHUB_EVENT_NAME='workflow_dispatch'),COMMIT,TREE,RUN,ATTEMPT,PR,F.head_ref,F.base_commit,F)

    def test_active_ci_restored_exactly_without_broad_native_authorization(self):
        # Git blob bytes are the immutable source authority. Windows checkout may apply
        # uniform CRLF conversion; reject every other worktree alteration, including mixed endings.
        canonical = subprocess.check_output(['git', 'cat-file', 'blob', 'HEAD:.github/workflows/ci.yml'], cwd=prior.ROOT)
        self.assertEqual(sha256(canonical).hexdigest(), ACTIVE_CI_SHA256)
        self.assertNotIn(b'\r', canonical)
        raw = (prior.ROOT/'.github/workflows/ci.yml').read_bytes()
        self.assertIn(raw, (canonical, canonical.replace(b'\n', b'\r\n')))
        ci = canonical.decode('utf-8')
        for token in ('diagnostics-native-smoke:', 'diagnostics-owned-etw-fixture:',
                      'diagnostics-warp-sdk-metadata:', 'OPTI_NATIVE_ETW_SMOKE_AUTHORIZED',
                      'OPTI_RESUME_TASK_WINDOWS_SMOKE', 'workflow_dispatch:'):
            self.assertNotIn(token, ci)
        attrs = (prior.ROOT/'build/.gitattributes').read_text(encoding='utf-8')
        for archived in ('ci-preview-235-feedback.yml.txt', 'Directory.Build.preview4.props.txt'):
            self.assertIn('/archive/'+archived+' -text', attrs)

    def test_windows_gate_actual_positive_markers_exact_trx_and_no_native_capture_or_release(self):
        script=(prior.ROOT/'build/stage-235-preview-fdd.ps1').read_text(encoding='utf-8')
        ci=historical_text(self, 'ci-preview-235-feedback.yml.txt', HISTORICAL_CI_SHA256)
        props=historical_preview_props(self)
        for token in ('[switch]$FeedbackPreview',F.head_ref,F.base_ref,F.base_commit,F.version,F.receipt,
                      'OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE', 'OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE',
                      'OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED','OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE',
                      'OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_NOT_CONFIRMED','workload.trx',
                      'UnitTestResult',"GetAttribute('outcome') -cne 'Passed'",'OptiBlockUnsafeLegacyEtw=true',
                      'OptiPublicUpdateChannel=false','nativeCaptureRan=$false','--feedback-preview'):
            self.assertIn(token,script)
        for token in ('diagnostics-235-feedback-preview-test:',F.head_ref,F.base_ref,F.base_commit,
                      'needs.diagnostics-native-smoke.outputs.brain-positive-head == github.event.pull_request.head.sha',
                      '-FeedbackPreview -PassiveBrainProofHead','opti-235-preview2-private/test-artifacts/',
                      'OPTI_BRAIN_WINDOWS_FULL:', 'contents: read', '-p:DevBuild=true'):
            self.assertIn(token,ci)
        for token in ('gh release','git push','git tag','upload-artifact','OPTI_NATIVE_ETW_SMOKE_AUTHORIZED','OPTI_RESUME_TASK_WINDOWS_SMOKE'):
            self.assertNotIn(token,script)
        self.assertIn("$version = '"+F.version+"'",script)
        self.assertIn('<Version>'+P.OPTI24_DIAGNOSTICS.version+'</Version>',props)
        self.assertIn('/preview-235-feedback-test-materials/* -text',(prior.ROOT/'build/.gitattributes').read_text(encoding='utf-8'))
        for document in MATERIALS.iterdir():
            raw=document.read_bytes()
            self.assertFalse(raw.startswith(b'\xef\xbb\xbf'))
            self.assertNotIn(b'\r',raw)
            self.assertTrue(raw.decode('utf-8').endswith('\n'))


if __name__=='__main__': unittest.main()
