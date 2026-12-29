import copy
import importlib.util
from pathlib import Path
import unittest

ROOT=Path(__file__).parents[2]
spec=importlib.util.spec_from_file_location("stable_producer",ROOT/"build/stable-fdd-producer.py")
S=importlib.util.module_from_spec(spec);spec.loader.exec_module(S)


class StableProducerTests(unittest.TestCase):
    def setUp(self):
        self.source,self.ci=S.identity("a"*40,"b"*40,"123","1")
        self.ro={"passed":True,"tests":3,"productAction":False,"gameFrameEffect":False,"receipts":{
            "OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage":{"memoryFields":4,"unsupported":4,
                "cpu":{"coverage":"Available","fields":2},"disk":{"coverage":"Unavailable","fields":0},
                "power":{"coverage":"Partial","fields":1},"acpi":{"coverage":"Unknown","fields":0}},
            "OptInSecurityStatusAndRetainedEventsTypedCoverage":{"center":{"coverage":"Complete","fields":1},
                "defender":{"coverage":"Unavailable","fields":0},"events":{"coverage":"CompleteRetained","fields":3}},
            "OptInActualOwnedTestHostSameHeldPair":{"enumerated":1,"opened":1,"paired":1,"cpu":1,"commit":1,"action":0}}}

    def test_exact_typed_readonly(self):
        proof=S.hardware_proof(self.ro,self.source,self.ci)
        self.assertIn("memory:4",proof["hardwareMarker"])
        self.assertIn("action:0",proof["ownPairMarker"])
        self.assertEqual(proof["source"],self.source)

    def test_no_forged_numeric_boolean(self):
        for key in ("tests","productAction","passed"):
            with self.subTest(key=key):
                v=copy.deepcopy(self.ro);v[key]=False if key=="tests" else int(v[key])
                with self.assertRaises(ValueError):S.hardware_proof(v,self.source,self.ci)

    def test_refuse_missing_hardware(self):
        del self.ro["receipts"]["OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage"]
        with self.assertRaises(ValueError):S.hardware_proof(self.ro,self.source,self.ci)

    def test_refuse_action(self):
        self.ro["receipts"]["OptInActualOwnedTestHostSameHeldPair"]["action"]=1
        with self.assertRaises(ValueError):S.hardware_proof(self.ro,self.source,self.ci)

    def test_hardware_coverage_conflict(self):
        self.ro["receipts"]["OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage"]["disk"]["fields"]=1
        with self.assertRaises(ValueError):S.hardware_proof(self.ro,self.source,self.ci)

    def test_first_hosted_attempt_only(self):
        with self.assertRaises(ValueError):S.identity("a"*40,"b"*40,"123","2")

    def test_exact_stable_graph_refuses_experimental_and_legacy(self):
        i=S.I
        libs={f"{p}/2.4.0":{"type":"project"} for p in i.PROJECTS}
        deps={"runtimeTarget":{"name":i.C.TARGET},"targets":{i.C.TARGET:dict(libs)},"libraries":dict(libs)}
        config={"runtimeOptions":{"tfm":"net10.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},
           {"name":"Microsoft.WindowsDesktop.App","version":"10.0.0"}]}}
        self.assertEqual(i.framework_contract({},deps,config),set())
        for member in ("Opti.AntiStutterCapture.Experimental.dll","coreclr.dll","Microsoft.Diagnostics.Tracing.TraceEvent.dll"):
            with self.subTest(member=member),self.assertRaises(ValueError):i.framework_contract({member:None},deps,config)
        with self.assertRaises(ValueError):i.framework_contract({},deps,config,"2.4.0-preview.4")
        deps["libraries"]["Opti.AntiStutterCapture.Experimental/2.4.0"]={"type":"project"}
        deps["targets"][i.C.TARGET]=dict(deps["libraries"])
        with self.assertRaises(ValueError):i.framework_contract({},deps,config)

    def test_no_old_graph_mutation(self):
        self.assertIn("Opti.AntiStutterCapture.Experimental",S.I.I.PROJECTS)
        self.assertNotIn("Opti.AntiStutterCapture.Experimental",S.I.PROJECTS)

    def workload_trx(self):
        ident="11111111-2222-3333-4444-555555555555"
        attrs=' '.join(k+'="0"' for k in ("failed","error","timeout","aborted","inconclusive",
            "passedButRunAborted","notRunnable","notExecuted","disconnected","warning","completed","inProgress","pending"))
        return (f'<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f'<ResultSummary><Counters total="1" executed="1" passed="1" {attrs}/></ResultSummary>'
            f'<TestDefinitions><UnitTest id="{ident}"><TestMethod className="Opti.Tests.WorkloadResourceEvidenceTests"'
            f' name="WindowsOptInReadOnlySmoke"/></UnitTest></TestDefinitions>'
            f'<Results><UnitTestResult testId="{ident}" testName="Opti.Tests.WorkloadResourceEvidenceTests.WindowsOptInReadOnlySmoke"'
            f' outcome="Passed"><Output><StdOut>OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE\n'
            f'OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE\n'
            f'OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED</StdOut></Output></UnitTestResult></Results></TestRun>').encode()

    def test_actual_workload_trx_exact_shape(self):
        proof=S.workload_proof(self.workload_trx(),self.source,self.ci)
        self.assertIs(proof["ownProcessCountersPositive"],True)
        self.assertEqual(proof["privateResidentCoverage"],"available-on-own-process")

    def test_workload_trx_negatives(self):
        b=self.workload_trx()
        for bad in (b.replace(b'outcome="Passed"',b'outcome="NotExecuted"'),
                    b.replace(b'passed="1"',b'passed="0"'),b.replace(b'WindowsOptInReadOnlySmoke',b'OtherTest'),
                    b.replace(b'PRIVATE_RESIDENT_AVAILABLE',b'PRIVATE_RESIDENT_NOT_CONFIRMED'),
                    b.replace(b'COHORT_ACCEPTED',b'COHORT_ACCEPTED\nOPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED'),
                    b'<!DOCTYPE TestRun [<!ENTITY x "x">]>'+b,
                    b.replace(b'<StdOut>',b'<StdOut><fake/>'),
                    b.replace(b'</Results>',b'<UnitTestResult xmlns="x"/></Results>'),
                    b' '*1048577):
            with self.subTest(bad=bad[:100]),self.assertRaises(ValueError):
                S.workload_proof(bad,self.source,self.ci)

    def test_static_stage_no_preview_invocation_or_retention(self):
        text=(ROOT/"build/stage-24-stable-fdd.ps1").read_text()
        self.assertIn("-p:OptiIncludeExperimentalCapture=false",text)
        self.assertNotIn("-p:OptiIncludeExperimentalCapture=true",text)
        self.assertNotIn("preview-235-private-stage.py",text)
        self.assertNotIn("gh release",text)
        self.assertNotIn("upload-artifact",text)
        self.assertNotIn("Stop-Process",text)
        self.assertIn("windows-stable-ui-smoke.ps1",text)
        stable=(ROOT/"build/windows-stable-ui-smoke.ps1").read_text()
        self.assertNotIn("Stop-Process",stable)
        self.assertIn("runner teardown",stable)
        generic=(ROOT/"build/windows-ui-smoke.ps1").read_text()
        for helper in (stable,generic):
            self.assertNotIn("Stop-Process",helper)
            self.assertNotIn("GetProcessById",helper)
            self.assertNotIn("$process.Id",helper)
            self.assertIn("$process.Dispose()",helper)
            self.assertIn("throw 'Opti UI did not finish in time.'",helper)
        self.assertIn("$ProductProofHead",text)
        self.assertIn("$PassiveProofHead",text)
        self.assertIn("$HardwareProofHead",text)


if __name__=="__main__":
    unittest.main()
