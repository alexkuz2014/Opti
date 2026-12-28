"""Synthetic FDD composition invariants; no product execution, external IO or Windows."""
import importlib.util
import pathlib
import struct
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT=pathlib.Path(__file__).resolve().parents[2]
S=importlib.util.spec_from_file_location('fdd',ROOT/'build/preview-fdd-inventory.py')
F=importlib.util.module_from_spec(S);S.loader.exec_module(F)


def fixture():
    libs={f'{p}/{F.VERSION}':{'type':'project'} for p in F.PROJECTS}
    libs['SQLitePCLRaw.core/2.1.11']={'type':'package'}
    deps={'runtimeTarget':{'name':F.C.TARGET},'libraries':libs,'targets':{F.C.TARGET:{k:{} for k in libs}}}
    config={'runtimeOptions':{'tfm':'net10.0','frameworks':[{'name':'Microsoft.NETCore.App','version':'10.0.0'},{'name':'Microsoft.WindowsDesktop.App','version':'10.0.0'}]}}
    files={p+'.dll':None for p in F.PROJECTS}
    return files,deps,config


class FddEvidenceTests(unittest.TestCase):
    def test_external_frameworks_and_aux_eventlog_only_when_present(self):
        files,deps,config=fixture()
        self.assertEqual(F.framework_contract(files,deps,config),{('SQLitePCLRaw.core','2.1.11')})
        files[F.AUX_MESSAGE]=None
        self.assertEqual(F.framework_contract(files,deps,config),{('SQLitePCLRaw.core','2.1.11'),F.AUX_PACKAGE})

    def test_reject_bundled_or_wrong_framework(self):
        for change in ('included','single','wrong','duplicate'):
            with self.subTest(change=change):
                files,deps,config=fixture();rt=config['runtimeOptions']
                if change=='included':rt['includedFrameworks']=rt['frameworks']
                elif change=='single':rt['framework']=rt.pop('frameworks')[0]
                elif change=='wrong':rt['frameworks'][1]['version']='9.0.0'
                else:rt['frameworks'].append(rt['frameworks'][0])
                with self.assertRaises(ValueError):F.framework_contract(files,deps,config)

    def test_no_guarded_traceevent_runtimepacks_or_native_helpers(self):
        for path in ('amd64/msdia140.dll','arm64/KernelTraceControl.dll','x86/KernelTraceControl.Win61.dll','CoreCLR.dll','PresentationNative_cor3.dll','Microsoft.Diagnostics.Tracing.TraceEvent.dll'):
            files,deps,config=fixture();files[path]=None
            with self.subTest(path=path),self.assertRaises(ValueError):F.framework_contract(files,deps,config)
        for key,kind in [('Microsoft.Diagnostics.Tracing.TraceEvent/3.1.16','package'),('Microsoft.Diagnostics.NETCore.Client/0.2.510501','package'),('runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.16','runtimepack')]:
            files,deps,config=fixture();deps['libraries'][key]={'type':kind};deps['targets'][F.C.TARGET][key]={}
            with self.subTest(key=key),self.assertRaises(ValueError):F.framework_contract(files,deps,config)

    def test_project_graph_version_and_identity_strict(self):
        for change in ('missing','version','unknown'):
            files,deps,config=fixture();key='Opti/'+F.VERSION
            del deps['libraries'][key];del deps['targets'][F.C.TARGET][key]
            if change!='missing':
                new='Opti/2.2.0' if change=='version' else 'Other/'+F.VERSION
                deps['libraries'][new]={'type':'project'};deps['targets'][F.C.TARGET][new]={}
            with self.subTest(change=change),self.assertRaises(ValueError):F.framework_contract(files,deps,config)

    def test_pe_text_bounded_synthetic_code_and_nonoverlapping_sections(self):
        raw=bytearray(1024);raw[:2]=b'MZ';struct.pack_into('<I',raw,0x3c,0x80);raw[0x80:0x84]=b'PE\0\0'
        struct.pack_into('<HHIIIHH',raw,0x84,0x8664,2,0,0,0,240,0)
        opt=0x98;struct.pack_into('<H',raw,opt,0x20b)
        sec=opt+240;raw[sec:sec+8]=b'.text\0\0\0';struct.pack_into('<II',raw,sec+16,16,768)
        sec2=sec+40;raw[sec2:sec2+8]=b'.rsrc\0\0\0';struct.pack_into('<II',raw,sec2+16,16,784)
        self.assertEqual(F.pe_text(raw)['textSha256'],F.sha_bytes(bytes(16)))
        bad=bytearray(raw);struct.pack_into('<II',bad,sec2+16,16,776)
        with self.assertRaises(ValueError):F.pe_text(bad)
        bad=bytearray(raw);struct.pack_into('<H',bad,0x84,0x14c)
        with self.assertRaises(ValueError):F.pe_text(bad)

    def test_recorded_exact_host_and_member_no_path_leak(self):
        with tempfile.TemporaryDirectory() as t:
            root=pathlib.Path(t);src=root/'source';src.mkdir();sdk=root/'sdk';sdk.mkdir();cache=root/'cache';cache.mkdir()
            host=sdk/'apphost.exe';host.write_bytes(b'fake host');member=src/'Opti.dll';member.write_bytes(b'fake member')
            record=root/'input.txt';h=F.sha(host);m=F.sha(member)
            roots={'source':src.resolve(),'nuget':cache.resolve(),'sdk':sdk.resolve()}
            record.write_text(f'host|{host}|{h}\nmember|Opti.dll|{member}|{m}\n',encoding='utf-8')
            with patch.object(F,'APPHOST_SHA',h):
                host_r,rows=F.read_inputs(record,roots);self.assertEqual(host_r['source'],{'root':'sdk','relativePath':'apphost.exe'})
                self.assertEqual(rows['opti.dll']['source'],{'root':'source','relativePath':'Opti.dll'})
                member.write_bytes(b'changed')
                with self.assertRaises(ValueError):F.read_inputs(record,roots)
                member.write_bytes(b'fake member')
                outside=root/'outside.dll';outside.write_bytes(b'fake member')
                record.write_text(f'host|{host}|{h}\nmember|Opti.dll|{outside}|{m}\n',encoding='utf-8')
                with self.assertRaises(ValueError):F.read_inputs(record,roots)

    def test_exact_package_member_and_license_document_not_claiming_clearance(self):
        with tempfile.TemporaryDirectory() as t:
            cache=pathlib.Path(t);folder=cache/'synthetic.package'/'1.0.0';folder.mkdir(parents=True)
            archive=folder/'synthetic.package.1.0.0.nupkg';data=b'fixture DLL content'
            with zipfile.ZipFile(archive,'w') as z:
                z.writestr('Synthetic.Package.nuspec','<package><metadata><id>Synthetic.Package</id><version>1.0.0</version><license type="expression">MIT</license></metadata></package>')
                z.writestr('LICENSE.txt','Fixture license text for inventory test only.')
                z.writestr('lib/net10.0/Fixture.dll',data)
            members={'Fixture.dll':{'bytes':len(data),'sha256':F.sha_bytes(data)}}
            records,docs,matches=F.package_inventory(cache,{('Synthetic.Package','1.0.0')},members)
            self.assertEqual(matches['Fixture.dll'][0]['archivePath'],'lib/net10.0/Fixture.dll')
            self.assertEqual(records[0]['legalReview'],'required')
            self.assertEqual(len(docs),1)
            members['Fixture.dll']['sha256']='0'*64
            _,_,matches=F.package_inventory(cache,{('Synthetic.Package','1.0.0')},members)
            self.assertFalse(matches['Fixture.dll'])


if __name__=='__main__':unittest.main()
