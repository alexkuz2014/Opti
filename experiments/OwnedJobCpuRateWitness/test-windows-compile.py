"""Portable negative/source preflight checks; no fake compilation or native proof."""
import importlib.util
import pathlib
import struct
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("job_compile", ROOT/"verify-windows-compile.py")
GATE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(GATE)

class GateTests(unittest.TestCase):
    def test_exact_pinned_source(self):
        self.assertEqual(set(GATE.exact_source(ROOT)), set(GATE.SOURCES))

    def test_mutated_source_refused(self):
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp)
            for name, data in GATE.exact_source(ROOT).items():
                (path/name).write_bytes(data)
            source = path/"owned_job_cpu_windows.cpp"
            source.write_bytes(source.read_bytes().replace(b"NativeObservationEnabled=false",b"NativeObservationEnabled=true"))
            with self.assertRaisesRegex(GATE.Refused,"source-hash"):
                GATE.exact_source(path)

    def test_missing_source_refused(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaisesRegex(GATE.Refused,"source-missing"):
                GATE.exact_source(pathlib.Path(temp))

    def test_wrong_platform_refused(self):
        with self.assertRaisesRegex(GATE.Refused,"non-windows"):
            GATE.check_host("posix", GATE.HOST)

    def test_every_host_pin_is_required(self):
        for key in GATE.HOST:
            with self.subTest(key=key):
                altered = dict(GATE.HOST)
                altered.pop(key)
                with self.assertRaisesRegex(GATE.Refused,"host-scope"):
                    GATE.check_host("nt", altered)

    def test_mutation_gate_is_not_compile_permission(self):
        for key in ("OPTI_OWNED_JOB_CPU_RATE_WITNESS","OPTI_ECOQOS_GUARDIAN_WINDOWS_SMOKE","OPTI_BRAIN_HOSTED_GPU_PREFERENCE_WITNESS"):
            with self.subTest(key=key):
                with self.assertRaises(GATE.Refused):
                    GATE.check_host("nt", dict(GATE.HOST, **{key:"1"}))

    def test_build_flags_stripped_case_insensitively(self):
        self.assertEqual({"INCLUDE":"example"}, GATE.sanitized_environment({"INCLUDE":"example", "cl":"bad","_CL_":"bad","Link":"bad","_link_":"bad"}))

    def test_diagnostics_only_fixed_bounded_codes(self):
        data = b"C:/personal/path.cpp error C1234 error LNK1120 C1234 custom/private"
        self.assertEqual(GATE.diagnostic_codes(data), "C1234,LNK1120")
        self.assertEqual(GATE.diagnostic_codes(b"X"*65536+b" C1234"), "")
        self.assertEqual(len(GATE.diagnostic_codes(b" ".join(f"C{i:04d}".encode() for i in range(20))).split(",")),12)

    def test_commands_compile_and_link_only(self):
        commands = GATE.compile_commands("fixed-cl","fixed-link")
        self.assertEqual([cmd[0] for cmd in commands],["fixed-cl","fixed-cl","fixed-link"])
        self.assertTrue(all("/WX" in cmd and "/c" in cmd for cmd in commands[:2]))
        self.assertNotIn("owned_job_compile_only.exe",[cmd[0] for cmd in commands])
        self.assertIn("/MACHINE:X64",commands[2])

    def test_tool_wrong_name_or_digest(self):
        with tempfile.TemporaryDirectory() as temp:
            path=pathlib.Path(temp)/"cl.exe"
            path.write_bytes(b"not-a-real-compiler")
            with self.assertRaisesRegex(GATE.Refused,"tool-hash"):
                GATE.validate_tool(path,"0"*64,"cl.exe")
            with self.assertRaisesRegex(GATE.Refused,"tool-path"):
                GATE.validate_tool(path,GATE.sha(path.read_bytes()),"link.exe")

    def test_pe_header_bounds_and_x64_console_only(self):
        data=bytearray(0x200)
        data[:2]=b"MZ"
        struct.pack_into("<I",data,0x3c,0x80)
        data[0x80:0x84]=b"PE\0\0"
        struct.pack_into("<HHIIIHH",data,0x84,0x8664,1,0,0,0,0x70,2)
        struct.pack_into("<H",data,0x98,0x20b)
        struct.pack_into("<I",data,0x98+16,0x1000)
        struct.pack_into("<H",data,0x98+68,3)
        self.assertTrue(GATE.pe_x64_console(data)) # synthetic header only
        for offset,fmt,value in [(0x84,"<H",0x14c),(0x84+18,"<H",0x2002),(0x98,"<H",0x10b),(0x98+68,"<H",2),(0x98+16,"<I",0),(0x3c,"<I",0xffffff00)]:
            altered=bytearray(data)
            struct.pack_into(fmt,altered,offset,value)
            self.assertFalse(GATE.pe_x64_console(altered))
        self.assertFalse(GATE.pe_x64_console(data[:0x80]))

if __name__ == "__main__":
    unittest.main()
