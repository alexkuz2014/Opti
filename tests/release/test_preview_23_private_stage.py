"""Synthetic private 2.3 artifact contracts; no product execution, CI, or rights approval."""
import importlib.util
import json
from pathlib import Path
import unittest
import zipfile

import test_preview_fdd_release_gate as old
import test_preview_fdd_inventory as static

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('private_23', ROOT/'build/preview-23-private-stage.py')
P = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(P)
COMMIT, TREE = 'a'*40, 'b'*40
RUN, ATTEMPT = '101', '1'
MATERIALS = ROOT/'build/preview-23-test-materials'


class PrivateStageTests(unittest.TestCase):
    def setUp(self):
        # Reuse only the established synthetic notice byte fixture, never its approval machinery.
        fixture = old.FddGateTests('test_no_trusted_policy_or_exact_ci_run_is_blocked')
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.f = fixture
        self.out = fixture.stage/'test-artifacts'
        self.evidence = fixture.evidence
        self.inv = fixture.inv
        fixture.source['version'] = P.VERSION
        self.inv['source'] = fixture.source
        fixture.manifest['packages'][0]['appHost']['sha256'] = P.I.APPHOST_SHA
        old.write(fixture.notice_src/'NOTICE-MANIFEST.json', fixture.manifest)
        for variant, name in P.I.VARIANTS.items():
            row = self.inv['variants'][variant]
            row['bytes'] = (fixture.stage/'binaries'/name).stat().st_size
            row['host'] = {'sha256': P.I.APPHOST_SHA, 'source': {'root':'sdk','relativePath':'native/apphost.exe'}}
            row['hostTextSha256'] = 'f'*64
            for member in ({name+'.dll' for name in P.I.PROJECTS}|{'Opti.deps.json','Opti.runtimeconfig.json'}):
                row['manifestMembers'][member] = {'sha256':'d'*64,'bytes':42,'sourceKind':'Opti project or bundle metadata'}
            for path,member in row['manifestMembers'].items():
                member['input'] = {'root':'source','relativePath':'bin/'+path}
            md_path = self.evidence/f'metadata-{variant}.json'
            metadata = P.read_json(md_path)
            metadata['version'] = P.VERSION
            for assembly in metadata['assemblies'].values(): assembly['InformationalVersion'] = P.VERSION+'+'+COMMIT
            old.write(md_path,metadata)
        old.write(self.evidence/'fdd-inventory.json',self.inv)
        (self.evidence/'candidate.json').unlink()

    def pack(self):
        P.finalize_and_pack(self.f.stage,self.f.notice_src,MATERIALS,COMMIT,TREE,RUN,ATTEMPT)

    def verify(self,run=RUN,attempt=ATTEMPT):
        P.verify_test_artifacts(self.out,self.f.notice_src,MATERIALS,COMMIT,TREE,run,attempt)

    def test_exact_private_package_and_all_notice_bytes_no_old_release_receipt(self):
        self.pack(); self.verify()
        self.assertFalse(self.f.policy.exists())
        self.assertEqual({p.name for p in self.out.iterdir()}, {P.PACKAGE,P.RECEIPT,P.CHECKSUMS,'evidence','notice-materials'})
        receipt=P.read_json(self.out/P.RECEIPT)
        self.assertEqual(receipt['status'],P.STATUS)
        self.assertEqual(receipt['source']['version'],'2.3.0-preview')
        self.assertEqual(receipt['ci'],{'runId':RUN,'runAttempt':ATTEMPT,'repositoryId':'1449877776','prNumber':14,
                                        'headRef':'dots/opti-2.3.0-engineering-20261228','baseRef':'main'})
        self.assertEqual(receipt['artifacts'],self.f.hashes)
        self.assertEqual(receipt['rightsReview'],'required-separate-current-candidate-review')
        with zipfile.ZipFile(self.out/P.PACKAGE) as z:
            self.assertEqual(set(z.namelist()),set(P.I.VARIANTS.values())|P.TEST_DOCS|(P.NOTICE_FILES-{'LICENSES.zip'})|set(self.f.legal_entries)|{'SHA256SUMS.txt'})
            for name in P.I.VARIANTS.values(): self.assertEqual(z.read(name),(self.f.stage/'binaries'/name).read_bytes())
            for name,data in self.f.legal_entries.items(): self.assertEqual(z.read(name),data)
            self.assertEqual(z.read('SHA256SUMS.txt'),P.checksum_manifest({name:P.digest(z.read(name)) for name in z.namelist() if name!='SHA256SUMS.txt'}))
        self.assertFalse(any(self.out.glob('*.exe')))
        with self.assertRaises(ValueError): P.N.validate_evidence(self.out/'evidence',COMMIT)
        with self.assertRaises(ValueError): self.verify('999')
        with self.assertRaises(ValueError): self.verify(attempt='2')

    def test_byte_tamper_fails_verification(self):
        self.pack(); self.verify()
        with (self.out/P.PACKAGE).open('ab') as stream: stream.write(b'changed test bytes')
        with self.assertRaises(ValueError): self.verify()

    def test_incomplete_notice_or_member_mapping_is_not_packaged(self):
        self.f.manifest['packages'][1]['includedMembers'][0]['sha256']='1'*64
        old.write(self.f.notice_src/'NOTICE-MANIFEST.json',self.f.manifest)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_no_missing_hidden_smoke_or_wrong_source(self):
        smoke=P.read_json(self.evidence/'smoke.json'); smoke['ordinaryDevReportRefused']=False
        old.write(self.evidence/'smoke.json',smoke)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_no_stale_version_or_native_claim(self):
        for v in ('2.2.0-preview','2.3.0'):
            self.inv['source']['version']=v
            old.write(self.evidence/'fdd-inventory.json',self.inv)
            with self.assertRaises(ValueError): self.pack()
        self.inv['source']['version']=P.VERSION
        old.write(self.evidence/'fdd-inventory.json',self.inv)
        md=P.read_json(self.evidence/'metadata-dev.json');md['assemblies']['Opti']['OptiNativeCaptureAvailable']='true'
        old.write(self.evidence/'metadata-dev.json',md)
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_unknown_profile_or_evidence_file_fails_closed(self):
        (self.evidence/'report.json').write_text('synthetic unrelated file',encoding='utf-8')
        with self.assertRaises(ValueError): self.pack()
        self.assertFalse(self.out.exists())

    def test_linked_evidence_is_not_read_or_copied(self):
        target=self.f.root/'unrelated.txt';target.write_bytes(b'synthetic unrelated bytes')
        link=self.evidence/'linked.txt'
        try:link.symlink_to(target)
        except (OSError,NotImplementedError):self.skipTest('Synthetic symlink creation unavailable')
        with self.assertRaises(ValueError): P.safe_tree(self.evidence)
        self.assertEqual(target.read_bytes(),b'synthetic unrelated bytes')

    def test_startup_dev_schema_version_flags_and_no_extra_data(self):
        path=self.f.root/'startup.json'
        data=dict.fromkeys(('hardware','collectorStatus','diagnostics','measurements','actions','syntheticDemo','systemObservation','analysisCollectedAtUtc'))
        data.update(schema='opti.dev.share.v1',createdAtUtc='2030-01-02T03:04:05Z',stage='startup',includedSections='all',
                    build={'appVersion': P.VERSION, 'sourceRevisionId': COMMIT,'devBuild':True,'legacyDevRawExportEnabled':False,
                           'legacyEtwBlocked':True,'experimentalNativeControlCompiledIn':True,'includeExperimentalCapture':True,
                           'nativeCaptureAvailable':False,'publicUpdateChannel':False})
        old.write(path,data); P.verify_dev_report(path,COMMIT)
        data['build']['appVersion']='2.2.0-preview'; old.write(path,data)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT)
        data['build']['appVersion']=P.VERSION;data['extra']='unexpected';old.write(path,data)
        with self.assertRaises(ValueError): P.verify_dev_report(path,COMMIT)

    def test_exact_version_is_opt_in_old_cli_contract_unchanged(self):
        files,deps,config=static.fixture()
        expected=P.I.framework_contract(files,deps,config)
        libs={key.replace('/2.2.0-preview','/2.3.0-preview'):value for key,value in deps['libraries'].items()}
        deps['libraries']=libs;deps['targets'][P.C.TARGET]={key:{} for key in libs}
        with self.assertRaises(ValueError): P.I.framework_contract(files,deps,config)
        self.assertEqual(P.I.framework_contract(files,deps,config,expected_version=P.VERSION),expected)
        with self.assertRaises(ValueError): P.I.framework_contract(files,deps,config,expected_version='2.3.0')

    def test_static_windows_entry_identity_and_no_publication_commands(self):
        source=(ROOT/'build/stage-23-preview-fdd.ps1').read_text(encoding='utf-8')
        for token in ('$ExpectedCommit','$ExpectedTree','$ExpectedHeadRef','2.3.0-preview','pull_request','-cne $ExpectedHeadRef','[int]$event.number -ne 14','[int]$pr.number -ne 14',
                      'OptiBlockUnsafeLegacyEtw=true','OptiIncludeExperimentalCapture=true','OptiPublicUpdateChannel=false',
                      'windows-ui-smoke.ps1','--smoke-dev-report','else { 2 }','verify-dev-report','finalize-and-pack','test-artifacts/private-test-receipt.json'):
            self.assertIn(token,source)
        for token in ('gh release','git push','git tag','preview-fdd-approval.json','release.json','upload-artifact','promotion-approval.json'):
            self.assertNotIn(token,source)


if __name__=='__main__':unittest.main()
