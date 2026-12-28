"""Pure invented PE metadata/XML tests; no fixture executable or native operation is launched."""
import struct
import unittest
from pathlib import Path
from runtime_bootstrapper_pe_audit import audit_pe, audit_manifest, AuditError


def fake_pe(imports=None):
    imports = imports or {'KERNEL32.dll': ['GetModuleHandleW', 'GetProcAddress'],
                          'COMCTL32.dll': ['InitCommonControlsEx', 'TaskDialog']}
    data = bytearray(0x2200)
    def put(fmt, off, *vals): struct.pack_into(fmt, data, off, *vals)
    def rva(off): return 0x1000 + off - 0x200
    data[:2] = b'MZ'; put('<I', 0x3c, 0x80); data[0x80:0x84] = b'PE\0\0'
    coff = 0x84; opt = coff + 20
    put('<HH', coff, 0x8664, 1); put('<HH', coff + 16, 240, 2)
    put('<H', opt, 0x20b); put('<I', opt + 16, 0x1000); put('<II', opt + 56, 0x3000, 0x200); put('<HH', opt + 68, 2, 0x4160)
    put('<I', opt + 108, 16)
    sec = opt + 240; data[sec:sec + 5] = b'.test'; put('<IIII', sec + 8, 0x2000, 0x1000, 0x2000, 0x200)
    put('<I', sec + 36, 0x60000020)
    desc = 0x240; put('<II', opt + 112 + 8, rva(desc), (len(imports) + 1) * 20)
    cursor = 0x400
    def alloc(blob):
        nonlocal cursor
        off = cursor; data[off:off + len(blob)] = blob; cursor += (len(blob) + 7) & ~7
        return off
    for n, (dll, syms) in enumerate(imports.items()):
        dn = alloc(dll.encode() + b'\0')
        names = [rva(alloc(b'\0\0' + s.encode() + b'\0')) for s in syms]
        ilt = alloc(struct.pack('<' + 'Q' * (len(names) + 1), *names, 0))
        iat = alloc(struct.pack('<' + 'Q' * (len(names) + 1), *names, 0))
        put('<IIIII', desc + n * 20, rva(ilt), 0, 0, rva(dn), rva(iat))
    return data, opt, desc


class AuditTests(unittest.TestCase):
    def setUp(self):
        self.manifest = (Path(__file__).resolve().parents[2] / 'experiments/RuntimeBootstrapper/bootstrap.manifest').read_bytes()

    def test_exact_native_only_shape(self):
        data, _, _ = fake_pe()
        report = audit_pe(data)
        self.assertEqual(report['machine'], 'AMD64'); self.assertEqual(report['importCount'], 4)
        self.assertFalse(report['clr']); self.assertFalse(report['delayImports'])
        self.assertEqual(audit_manifest(self.manifest)['executionLevel'], 'asInvoker')

    def test_unapproved_native_or_managed_dlls(self):
        for dll in ('mscoree.dll', 'hostfxr.dll', 'ucrtbase.dll', 'vcruntime140.dll', 'msvcp140.dll',
                    'winhttp.dll', 'shell32.dll', 'advapi32.dll', 'unexpected.dll'):
            with self.subTest(dll=dll), self.assertRaises(AuditError):
                audit_pe(fake_pe({'KERNEL32.dll': ['GetCurrentProcess'], 'COMCTL32.dll': ['InitCommonControlsEx', 'TaskDialog'], dll: ['Unknown']})[0])

    def test_unapproved_named_imports(self):
        for symbol in ('CreateProcessW', 'WinExec', 'CreateProcessAsUserW', 'RegSetValueW', 'OpenSCManagerW', 'Unexpected'):
            with self.subTest(symbol=symbol), self.assertRaises(AuditError):
                audit_pe(fake_pe({'KERNEL32.dll': [symbol], 'COMCTL32.dll': ['InitCommonControlsEx', 'TaskDialog']})[0])

    def test_clr_delay_bound_and_export_directories(self):
        for idx in (0, 11, 13, 14):
            with self.subTest(index=idx), self.assertRaises(AuditError):
                data, opt, _ = fake_pe(); struct.pack_into('<II', data, opt + 112 + idx * 8, 0x1100, 8); audit_pe(data)

    def test_wrong_machine_subsystem_security_or_bounds(self):
        for pos, value, fmt in ((0x84, 0x14c, '<H'), (0x98, 0x10b, '<H'), (0x98 + 68, 3, '<H'),
                                (0x98 + 70, 0x100, '<H'), (0x98 + 16, 0, '<I'), (0x3c, 0xffffffff, '<I')):
            with self.subTest(pos=pos), self.assertRaises(AuditError):
                d, _, _ = fake_pe(); struct.pack_into(fmt, d, pos, value); audit_pe(d)
        with self.assertRaises(AuditError): audit_pe(fake_pe()[0][:0x210])

    def test_ordinal_bad_rva_and_mismatched_thunk(self):
        for scenario in ('ordinal', 'bad-rva', 'unmatched-iat'):
            d, _, desc = fake_pe(); ilt, _, _, _, iat = struct.unpack_from('<IIIII', d, desc)
            io, ta = ilt - 0x1000 + 0x200, iat - 0x1000 + 0x200
            if scenario != 'unmatched-iat':
                val = 0x8000000000000010 if scenario == 'ordinal' else 0xffffffff
                struct.pack_into('<Q', d, io, val); struct.pack_into('<Q', d, ta, val)
            else: struct.pack_into('<Q', d, ta, 0)
            with self.subTest(scenario=scenario), self.assertRaises(AuditError): audit_pe(d)

    def test_duplicate_symbol_and_missing_dialog_rejected(self):
        for imports in ({'KERNEL32.dll': ['GetProcAddress', 'GetProcAddress'], 'COMCTL32.dll': ['InitCommonControlsEx', 'TaskDialog']},
                        {'KERNEL32.dll': ['GetProcAddress'], 'COMCTL32.dll': ['InitCommonControlsEx']}):
            with self.assertRaises(AuditError): audit_pe(fake_pe(imports)[0])

    def test_manifest_no_elevation_extra_runtime_or_dpi_drift(self):
        for old, new in ((b'asInvoker', b'requireAdministrator'), (b'uiAccess="false"', b'uiAccess="true"'),
                         (b'PerMonitorV2', b'System'), (b'Microsoft.Windows.Common-Controls', b'Microsoft.VC143.CRT'),
                         (b'processorArchitecture="amd64"', b'processorArchitecture="x86"')):
            with self.subTest(old=old), self.assertRaises(AuditError): audit_manifest(self.manifest.replace(old, new))
        with self.assertRaises(AuditError): audit_manifest(b'<!DOCTYPE assembly [<!ENTITY x "fake">]>' + self.manifest)


if __name__ == '__main__':
    unittest.main()
