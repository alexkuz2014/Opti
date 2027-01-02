import importlib.util
import json
from pathlib import Path
import unittest
import hashlib

ROOT=Path(__file__).parents[2]
spec=importlib.util.spec_from_file_location("stable241_producer",ROOT/"build/stable-241-fdd-producer.py")
S=importlib.util.module_from_spec(spec);spec.loader.exec_module(S)


class Stable241ProducerTests(unittest.TestCase):
    def test_identity_is_exact_product_and_control(self):
        source,ci=S.identity("a"*40,"b"*40,"123","1","c"*40,"d"*40)
        self.assertEqual(source["version"],"2.4.1")
        self.assertEqual(ci["controlCommit"],"c"*40)
        self.assertEqual(ci["controlTree"],"d"*40)
        with self.assertRaises(ValueError):S.identity("a"*40,"b"*40,"123","2","c"*40,"d"*40)
        with self.assertRaises(ValueError):S.identity("a"*40,"b"*40,"123","1","other","d"*40)

    def test_exact_fdd_graph_refuses_experimental_runtime_legacy(self):
        i=S.I
        libs={f"{p}/2.4.1":{"type":"project"} for p in i.PROJECTS}
        deps={"runtimeTarget":{"name":i.C.TARGET},"targets":{i.C.TARGET:dict(libs)},"libraries":dict(libs)}
        config={"runtimeOptions":{"tfm":"net10.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},
           {"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}
        self.assertEqual(i.framework_contract({},deps,config),set())
        for member in ("Opti.AntiStutterCapture.Experimental.dll","coreclr.dll","Microsoft.Diagnostics.Tracing.TraceEvent.dll"):
            with self.subTest(member=member),self.assertRaises(ValueError):i.framework_contract({member:None},deps,config)
        with self.assertRaises(ValueError):i.framework_contract({},deps,config,"2.4.0")
        with self.assertRaises(ValueError):i.framework_contract({},deps,config,"2.4.1-preview")
        deps["libraries"]["Opti.AntiStutterCapture.Experimental/2.4.1"]={"type":"project"}
        deps["targets"][i.C.TARGET]=dict(deps["libraries"])
        with self.assertRaises(ValueError):i.framework_contract({},deps,config)

    def test_existing_notice_atlas_is_exact_and_all_licenses_present(self):
        n=ROOT/"build/fdd-notice-materials"
        m=json.loads((n/"NOTICE-MANIFEST.json").read_text())
        self.assertGreater(len(m["packages"]),0)
        paths=set()
        for pkg in m["packages"]:
            self.assertIn(pkg["license"],{"MIT","Apache-2.0"})
            self.assertEqual(sum(row["role"]=="license" for row in pkg["documents"]),1)
            for row in pkg["documents"]:
                self.assertEqual(row["sha256"],m["documents"][row["path"]]["sha256"]);paths.add(row["path"])
        self.assertEqual(paths,set(m["documents"]))
        for path,row in m["documents"].items():
            data=(n/path).read_bytes()
            self.assertEqual(len(data),row["bytes"])
            self.assertEqual(hashlib.sha256(data).hexdigest(),row["sha256"])
        self.assertIn("supplemental attribution",(n/"THIRD-PARTY-NOTICES.md").read_text())

    def test_static_stage_only_fdd_and_no_release_or_native_repeat(self):
        text=(ROOT/"build/stage-241-stable-fdd.ps1").read_text()
        for item in ("-p:OptiIncludeExperimentalCapture=false","-p:OptiBlockUnsafeLegacyEtw=true",
            "-p:OptiPublicUpdateChannel=false","'--self-contained','false'","OPTI_RC_VERIFY_RESULT","OPTI_RC_NATIVE_RESULT",
            "refs/heads/dots/opti-2.4.1-rc-20270102","VerifyControl","windows-stable-ui-smoke.ps1",
            "--smoke-dev-report","dotnet @('nuget','verify'"):
            self.assertIn(item,text)
        for item in ("-p:Version=","-p:OptiIncludeExperimentalCapture=true","gh release","upload-artifact","Stop-Process",
            "OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE = '1'","--self-contained','true'","release-fdd.yml"):
            self.assertNotIn(item,text)
        self.assertIn("2.4.1",(ROOT/"build/stable-241-metadata/Program.cs").read_text())
        for name in S.DOCS:
            self.assertIn("2.4.1",(ROOT/"build/stable-241-fdd-candidate-materials"/name).read_text())

if __name__=="__main__":unittest.main()
