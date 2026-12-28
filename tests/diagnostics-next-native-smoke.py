"""Structural guardrails, not a replacement for the real Windows SDK fixture."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "experiments/AntiStutterCapture/NativeSmoke"
CPP = (NATIVE / "owned_marker_smoke.cpp").read_text(encoding="utf-8")
PS = (ROOT / "tests/windows-owned-etw-smoke.ps1").read_text(encoding="utf-8")
CODE = re.sub(r"//[^\n]*", "", CPP)
METADATA = CODE.split("int describe_dxgi_manifest_only()", 1)[1].split("int run_smoke()", 1)[0]


class NativeFixtureSourceContract(unittest.TestCase):
    def test_only_acquired_control_handle_with_known_identity(self):
        self.assertIn("StartTraceW(&h,name(),&p.p)", CODE)
        self.assertEqual(len(re.findall(r"\bControlTraceW\(", CODE)), 2)
        self.assertIn("ControlTraceW(handle_,nullptr,&q.p,EVENT_TRACE_CONTROL_QUERY)", CODE)
        self.assertIn("ControlTraceW(handle_,nullptr,&after.p,EVENT_TRACE_CONTROL_STOP)", CODE)
        self.assertIn("if(!before_exact)", CODE)
        self.assertIn("stop_attempted_=true", CODE)
        self.assertIn("guid_equal(q.p.Wnode.Guid,id_)", CODE)
        for token in ("EVENT_TRACE_PRIVATE_LOGGER_MODE", "EVENT_TRACE_SYSTEM_LOGGER_MODE",
                      "EVENT_TRACE_KERNEL_LOGGER_MODE", "KERNEL_LOGGER_NAME",
                      "TraceSetInformation(", "TerminateProcess(", "TerminateThread("):
            self.assertNotIn(token, CODE)

    def test_exact_documented_returned_mode_only(self):
        mode = (NATIVE / "owned_trace_mode.hpp").read_text(encoding="utf-8")
        self.assertIn("trace_mode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING;", CODE)
        self.assertIn("p.LogFileMode=trace_mode;", CODE)
        self.assertIn("static_assert(trace_mode == opti::owned_marker_fixture::requested_trace_mode);", CODE)
        self.assertIn("static_assert(EVENT_TRACE_STOP_ON_HYBRID_SHUTDOWN == opti::owned_marker_fixture::returned_shutdown_stop);", CODE)
        self.assertIn("exact_returned_trace_mode(q.p.LogFileMode)?64u:0u", CODE)
        self.assertIn("return mode == requested_trace_mode || mode == (requested_trace_mode | returned_shutdown_stop);", mode)
        self.assertIn("requested_trace_mode = 0x10000100u;", mode)
        self.assertIn("returned_shutdown_stop = 0x00400000u;", mode)
        self.assertIn("static_assert(exact_returned_trace_mode(0x10400100u));", mode)
        self.assertIn("static_assert(rejects_every_other_added_bit());", mode)
        self.assertIn("identity_mask(q)==127u", CODE)
        self.assertIn("if(!before_exact)", CODE)
        for loss in ("EventsLost", "RealTimeBuffersLost", "LogBuffersLost"):
            self.assertIn(f"before.p.{loss}==0", CODE)
            self.assertIn(f"after.p.{loss}==0", CODE)

    def test_only_ephemeral_fixture_provider_and_processing_handle(self):
        self.assertEqual(CODE.count("EnableTraceEx2("), 1)
        self.assertIn("EnableTraceEx2(own.control(),&provider,", CODE)
        self.assertIn("EventRegister(&provider,nullptr,nullptr,&registration)", CODE)
        self.assertIn("filter.Type=EVENT_FILTER_TYPE_PID", CODE)
        self.assertIn("GetProcessTimes(process.value,", CODE)
        self.assertIn("PROC_THREAD_ATTRIBUTE_HANDLE_LIST", CODE)
        self.assertIn("guid_equal(record->EventHeader.ProviderId,c->provider)", CODE)
        self.assertIn("guid_equal(marker,c->nonce)", CODE)
        self.assertEqual(set(re.findall(r"CloseTrace\((.*?)\)", CODE)), {"work_->handle"})
        self.assertIn("result==ERROR_SUCCESS", CODE)
        self.assertIn("late==0", CODE)
        self.assertIn("sentinel.inspect()", CODE)

    def test_metadata_only_path_has_no_capture_or_provider_activation(self):
        self.assertIn("0xca11c036", METADATA)
        self.assertIn("event_id=42", METADATA)
        self.assertIn("TdhEnumerateManifestProviderEvents(", METADATA)
        self.assertIn("TdhGetManifestEventInformation(", METADATA)
        self.assertIn("metadata_size>max_bytes", METADATA)
        self.assertIn("same_descriptor(info->EventDescriptor,event)", METADATA)
        for token in ("StartTrace", "ControlTrace", "EnableTraceEx2", "EventRegister",
                      "OpenTrace", "ProcessTrace", "UserData", "CreateProcess"):
            self.assertNotIn(token, METADATA)

    def test_fixture_explicit_host_guard_and_no_product_linkage(self):
        self.assertIn('RUNNER_ENVIRONMENT -cne \'github-hosted\'', PS)
        self.assertIn('OPTI_NATIVE_ETW_SMOKE_AUTHORIZED -cne \'1\'', PS)
        self.assertIn("WaitForExit(120000)", PS)
        self.assertIn("WaitForExit(30000)", PS)
        self.assertIn("exit 77", PS)
        self.assertIn("Get-FileHash", PS)
        self.assertNotIn("Invoke-WebRequest", PS)
        self.assertNotIn("Stop-Process", PS)
        for path in ROOT.rglob("*.csproj"):
            if not any(seg in {"obj", "bin", ".git"} for seg in path.parts):
                self.assertNotIn("NativeSmoke", path.read_text(encoding="utf-8-sig"), str(path))

    def test_explicit_captured_parent_and_child_receipt_only(self):
        self.assertIn("STARTF_USESTDHANDLES", CODE)
        self.assertIn("HANDLE allow[5]{ready.value,go.value,finish.value,child_output.value,child_input.value}", CODE)
        self.assertIn("DuplicateHandle(GetCurrentProcess(),output,GetCurrentProcess(),&child_output.value", CODE)
        self.assertIn('CreateFileW(L"NUL",GENERIC_READ', CODE)
        self.assertEqual(CODE.count("CreateProcessW("), 1)
        self.assertIn("GetFileType(output)==FILE_TYPE_DISK", CODE)
        self.assertIn("WriteFile(GetStdHandle(STD_OUTPUT_HANDLE),line", CODE)
        self.assertEqual(PS.count("-RedirectStandardOutput"), 3)
        self.assertEqual(PS.count("-RedirectStandardError"), 3)
        self.assertIn("Publish-OwnedReceipt $ownedOut $ownedErr", PS)
        self.assertIn("Native owned fixture process exit=$nativeExit", PS)
        self.assertIn("Publish-DxgiReceipt $probeOut $probeErr", PS)
        self.assertNotIn("Get-Content", PS)
        self.assertIn("$Limit + 1", PS)
        self.assertIn("$RowLimit + 1", PS)
        self.assertIn("$receipt.Lifecycle", PS)

    def test_independent_sdk_mode_compiles_dormant_tus_without_owned_capture(self):
        self.assertIn("[switch]$SdkAndMetadataOnly", PS)
        owned = PS.split("if (-not $SdkAndMetadataOnly) {", 1)[1].split("if ($SdkAndMetadataOnly) {\n    # Compile/link", 1)[0]
        sdk = PS.split("if ($SdkAndMetadataOnly) {\n    # Compile/link", 1)[1]
        self.assertIn("--owned-session-smoke", owned)
        self.assertNotIn("--owned-session-smoke", sdk)
        self.assertNotIn("--dxgi-manifest-only", owned)
        self.assertIn("return\n}", owned)
        self.assertIn("--dxgi-manifest-only", sdk)
        for source in ("warp_producer.cpp", "candidate_tdh_decoder.cpp", "fixture_contract_tests.cpp"):
            self.assertIn(source, sdk)
        self.assertIn("d3d11.lib dxgi.lib user32.lib tdh.lib ole32.lib", sdk)
        self.assertIn("$child.WaitForExit(30000)", sdk)
        self.assertIn("Assert-DormantSdkProcess $warpExe 'dormant-warp-tdh-gate' 77 $false", sdk)
        self.assertIn("Assert-DormantSdkProcess $contractExe 'portable-warp-contract' 0 $true", sdk)
        self.assertLess(sdk.index("Assert-DormantSdkProcess $warpExe"), sdk.index("--dxgi-manifest-only"))
        self.assertLess(sdk.index("Assert-DormantSdkProcess $contractExe"), sdk.index("--dxgi-manifest-only"))
        self.assertEqual(sdk.count("-ArgumentList"), 1)
        self.assertIn("-ArgumentList '--dxgi-manifest-only'", sdk)
        self.assertIn("$probeExit -eq 77 -and $dxgiReceipt.Unavailable", sdk)
        self.assertNotIn("exit 77", sdk)
        warp = ROOT / "experiments/AntiStutterCapture/WarpProducerFixture"
        contract = (warp / "fixture_contract.hpp").read_text(encoding="utf-8")
        producer = (warp / "warp_producer.cpp").read_text(encoding="utf-8")
        decoder = (warp / "candidate_tdh_decoder.cpp").read_text(encoding="utf-8")
        self.assertIn("inline constexpr bool native_fixture_approved = false;", contract)
        self.assertIn("int wmain() { return static_cast<int>(opti::warp_fixture::ChildStatus::GateClosed); }", producer)
        self.assertIn("if (!native_fixture_approved) return ChildStatus::GateClosed;", producer)
        self.assertEqual(decoder.count("if (!native_fixture_approved) return NativeDecodeStatus::GateClosed;"), 2)

    def test_only_documented_complete_metadata_na_may_pass_after_sdk_gate(self):
        absent = CODE.split("bool manifest_absent(ULONG r)", 1)[1].split("int manifest_unavailable", 1)[0]
        self.assertIn("return r==ERROR_EMPTY || r==ERROR_NOT_FOUND || r==ERROR_FILE_NOT_FOUND;", absent)
        self.assertNotIn("is_denied", absent)
        self.assertIn("static_assert(ERROR_FILE_NOT_FOUND==2 && ERROR_NOT_FOUND==1168 && ERROR_EMPTY==4306);", CODE)
        self.assertEqual(METADATA.count("if(manifest_absent(code))return manifest_unavailable(code);"), 4)
        self.assertIn("PropertyHasCustomSchema", METADATA)
        pattern = re.compile(re.search(r"\$unavailablePattern = '([^']+)'", PS).group(1))
        for status in (2, 1168, 4306):
            self.assertIsNotNone(pattern.fullmatch(f"DXGI manifest N/A, status={status}"))
        for status in (0, 5, 50, 87, 122, 1314, 1460, 4294967295):
            self.assertIsNone(pattern.fullmatch(f"DXGI manifest N/A, status={status}"))
        for invalid in ("DXGI manifest N/A, status=02", "DXGI manifest N/A, status=2 additional", "DXGI manifest N/A, status=2\n", "unknown"):
            self.assertIsNone(pattern.fullmatch(invalid))
        self.assertIn("$data.Lines.Count -eq 1 -and $shown -eq 0 -and $descriptors -eq 0 -and $terminal -eq 0", PS)
        self.assertIn("$remaining -eq 0 -and $descriptors -gt 0 -and $terminal -eq 0 -and $absent -eq 0", PS)
        self.assertIn("Unavailable=($valid -and $absent -eq 1 -and $shown -eq 1 -and $descriptors -eq 0 -and $terminal -eq 0)", PS)
        self.assertIn("$data.Readable -and $data.Complete -and $bad -eq 0", PS)
        self.assertIn("$stderr.Bytes -eq 0 -and $remaining -eq 0", PS)
        self.assertIn("$probeExit -eq 0 -and $dxgiReceipt.Valid -and $dxgiReceipt.Terminal -eq 1 -and -not $dxgiReceipt.Unavailable", PS)
        self.assertIn("throw 'DXGI metadata query timed out; no manifest proof.'", PS)

    def test_framelab_own_render_only_executable_and_custody_boundary(self):
        warp = ROOT / "experiments/AntiStutterCapture/WarpProducerFixture"
        native = (warp / "own_render_supervisor.cpp").read_text(encoding="utf-8")
        code = re.sub(r"//[^\n]*", "", native)
        producer = (warp / "warp_producer.cpp").read_text(encoding="utf-8")
        script = (ROOT / "tests/windows-framelab-own-render-smoke.ps1").read_text(encoding="utf-8")
        self.assertIn("#ifndef OPTI_FRAME_LAB_RENDER_TEST", code)
        self.assertIn("static_assert(!native_fixture_approved)", code)
        self.assertIn("if(!authorized())return closed;", code)
        for gate in ("OPTI_FRAME_LAB_OWN_RENDER_AUTHORIZED", "OPTI_FRAME_LAB_VERIFIED_PREREQUISITES", "OPTI_FRAME_LAB_OWNED_HEAD", "OPTI_FRAME_LAB_SDK_HEAD"):
            self.assertIn(gate, code)
            self.assertIn(gate, script)
        self.assertIn("OPTI_FRAME_LAB_SOURCE_HEAD", code)
        self.assertIn("$env:OPTI_FRAME_LAB_SOURCE_HEAD=$ExpectedCommit", script)
        self.assertIn("-cne $ExpectedCommit", script)
        self.assertIn("PROC_THREAD_ATTRIBUTE_HANDLE_LIST", code)
        self.assertEqual(code.count("CreateProcessW("), 1)
        self.assertIn("CreateFileMappingW(INVALID_HANDLE_VALUE,&security,PAGE_READWRITE,0,static_cast<DWORD>(sizeof(CompletedRenderReceipt)),nullptr)", code)
        self.assertIn("CreateEventW(&security,TRUE,FALSE,nullptr)", code)
        self.assertIn("GetProcessTimes(process.h,&c,&e,&k,&u) && CompareFileTime(&creation,&c)==0", code)
        self.assertIn("WaitForMultipleObjects(2,waits,FALSE,timeout)==WAIT_OBJECT_0+1 && alive()", code)
        self.assertIn("child.wait_signal(values[0],ready_wait_ms)", code)
        self.assertIn("child.wait_signal(values[2],done_wait_ms)", code)
        self.assertIn("first.QuadPart,last.QuadPart,cadence)&&child.alive()", code)
        self.assertIn("child.wait_exit(child_exit)", code)
        self.assertIn("if(!released||!exit_confirmed||child_exit!=0)qualified=false", code)
        self.assertIn("std::memcpy(completed_receipt, &result, sizeof(result));", producer)
        self.assertLess(producer.index("std::memcpy(completed_receipt"), producer.index("SetEvent(signals.done)"))
        self.assertIn("if (!native_fixture_approved) return ChildStatus::GateClosed;", producer)
        self.assertIn("if ($gate.ExitCode -ne 77", script)
        self.assertIn("-ArgumentList '--own-warp-render-only'", script)
        self.assertEqual(script.count("-ArgumentList"),1)
        self.assertIn("WaitForExit(60000)", script)
        self.assertIn("nativeCapture=0", script)
        # The only trace API is a fixed read-only provider registration query, no
        # capture/control/foreign process options, and numeric aggregate receipt only.
        self.assertEqual(code.count("EnumerateTraceGuidsEx(TraceGuidQueryInfo,&provider"),2)
        self.assertIn("else if(instance.EnableCount!=0) {outcome=Registration::AlreadyEnabled;ledger=RegistrationClass::AlreadyEnabled;}", code)
        self.assertIn("if(++own_matches>1)return finish(Registration::Ambiguous,RegistrationPhase::OwnLedger,RegistrationClass::DuplicateOwn);", code)
        self.assertIn("if(!child.alive())return finish(Registration::StaleChild,RegistrationPhase::HeldTerminal,RegistrationClass::Stale);", code)
        for forbidden in ("EnableTraceEx2(","StartTraceW(","ControlTraceW(","OpenTraceW(","ProcessTrace(","CloseTrace(",
                          "TerminateProcess(","OpenProcess(","SuspendThread(","SetPriorityClass(","SetProcessAffinityMask("):
            self.assertNotIn(forbidden,code)
        for path in ROOT.rglob("*.csproj"):
            if not any(seg in {"obj", "bin", ".git"} for seg in path.parts):
                self.assertNotIn("own_render_supervisor", path.read_text(encoding="utf-8-sig"), str(path))

    def test_observed_five_field_schema_and_bounded_map_identity(self):
        warp = ROOT / "experiments/AntiStutterCapture/WarpProducerFixture"
        contract=(warp / "fixture_contract.hpp").read_text(encoding="utf-8")
        decoder=(warp / "candidate_tdh_decoder.cpp").read_text(encoding="utf-8")
        self.assertIn("candidate_property_count = 5",contract)
        self.assertIn("f.raw_in_type==16&&f.raw_out_type==19&&f.length==8",contract)
        self.assertIn("f.raw_in_type!=8||f.raw_out_type!=8||f.length!=4",contract)
        self.assertIn("f.has_map&&valid_map_identifier(f.map_name)",contract)
        self.assertIn("!same_map_identifier(x.map_name,y.map_name)",contract)
        self.assertIn("Field::DirtyRects,Field::ScrollRects",contract)
        self.assertIn("offset<metadata_minimum",decoder)
        self.assertIn("f.name!=Field::Flags || !bounded_map_identifier",decoder)
        self.assertIn('fixed_scalar_size(record,L"DirtyRects",4)',decoder)
        self.assertIn('fixed_scalar_size(record,L"ScrollRects",4)',decoder)
        self.assertIn("record.UserDataLength == 24",decoder)
        self.assertNotIn("TdhGetEventMapInformation(",decoder)
        self.assertEqual(decoder.count("if (!native_fixture_approved) return NativeDecodeStatus::GateClosed;"),2)
        self.assertIn("offset<first_string",CODE)
        self.assertIn("print_map_identity(buffer,metadata_size,first_string,property.nonStructType.MapNameOffset)",METADATA)
        pattern=re.compile(re.search(r"'\^ field=([^']+mapPresent=0 mapName=-[^']+)'",PS).group(0)[1:-1])
        prefix=" field=Flags flags=0 inputType=8 outputType=8 countOrIndex=1 lengthOrIndex=4 "
        self.assertIsNotNone(pattern.fullmatch(prefix+"mapPresent=1 mapName=Synthetic.Flags_Map"))
        self.assertIsNotNone(pattern.fullmatch(prefix+"mapPresent=0 mapName=-"))
        for invalid in ("mapPresent=1 mapName=-", "mapPresent=0 mapName=Unexpected", "mapPresent=1 mapName=C:/file", "mapPresent=1 mapName=", "mapPresent=1 mapName=x y", "mapPresent=1 mapName="+"x"*81):
            self.assertIsNone(pattern.fullmatch(prefix+invalid))

    def test_framelab_registration_failure_receipt_preserves_read_only_guards(self):
        warp=ROOT / "experiments/AntiStutterCapture/WarpProducerFixture"
        native=(warp / "own_render_supervisor.cpp").read_text(encoding="utf-8")
        types=(warp / "registration_receipt.hpp").read_text(encoding="utf-8")
        script=(ROOT / "tests/windows-framelab-own-render-smoke.ps1").read_text(encoding="utf-8")
        registration=native.split("RegistrationReceipt read_own_registration",1)[1].split("void print_registration",1)[0]
        emit=native.split("void print_registration",1)[1].split("bool validate_receipt",1)[0]
        # Exactly ordinary size/read query; no fallback, retry or new provider operation.
        self.assertEqual(registration.count("EnumerateTraceGuidsEx(TraceGuidQueryInfo,&provider"),2)
        self.assertIn("receipt.size_status=size_status;receipt.required=needed",registration)
        self.assertIn("receipt.read_status=read_status;receipt.returned=used",registration)
        self.assertIn("size_status!=ERROR_INSUFFICIENT_BUFFER",registration)
        self.assertIn("needed<sizeof(TRACE_GUID_INFO)||needed>max_bytes",registration)
        self.assertIn("read_status!=ERROR_SUCCESS",registration)
        self.assertIn("used<sizeof(TRACE_GUID_INFO)||used>needed",registration)
        self.assertIn("header.Reserved||header.InstanceCount>max_instances||(!header.InstanceCount&&used!=sizeof(header))",registration)
        self.assertIn("instance.EnableCount>(remaining-sizeof(instance))/sizeof(TRACE_ENABLE_INFO)",registration)
        self.assertIn("instance.NextOffset<block||instance.NextOffset>remaining||instance.NextOffset%alignof(std::uint64_t)",registration)
        self.assertIn("inspect_terminal_extent(instance.NextOffset,bytes+offset,remaining,block)",registration)
        self.assertIn("if(!terminal_extent_accepted(receipt.terminal))",registration)
        self.assertIn("receipt.live_after?outcome:Registration::StaleChild",registration)
        self.assertIn("registration_api_class(read_status)",registration)
        self.assertIn("RegistrationPhase::ReadCall,registration_api_class(read_status)",registration)
        self.assertIn("RegistrationClass ledger=header.InstanceCount?RegistrationClass::MissingOwn:RegistrationClass::EmptyLedger",registration)
        self.assertIn("if(outcome==Registration::ModernUnused&&other_uncertain)",registration)
        for forbidden in ("child.pid", "instance.Pid", "LoggerId", "EnableProperty", "MatchAnyKeyword", "provider", "TRACEHANDLE"):
            self.assertNotIn(forbidden,emit)
        self.assertIn("case 2: case 1168: return RegistrationClass::ApiNotFound",types)
        self.assertIn("case 50: case 120: return RegistrationClass::ApiUnsupported",types)
        self.assertIn("case 5: case 1314: return RegistrationClass::ApiDenied",types)
        self.assertIn("case 122: return RegistrationClass::ApiBufferChanged",types)
        pattern=re.compile(re.search(r"\$regPattern='([^']+)'",script).group(1).replace("(?<", "(?P<"))
        good=" registration=0 regPhase=size-call regClass=api-not-found regSizeStatus=1168 regReadStatus=4294967295 regRequired=0 regReturned=0 regLiveBefore=1 regLiveAfter=1 regExtent=not-examined regLastNext=4294967295 regTailBytes=0 regTailZero=2"
        self.assertIsNotNone(pattern.fullmatch(good))
        for bad in (good+" pid=15",good.replace("regClass=api-not-found","regClass=arbitrary"),good.replace("regPhase=size-call","regPhase=foreign"),good.replace("regRequired=0","regRequired=-1"),good.replace("regLiveAfter=1","regLiveAfter=2")):
            self.assertIsNone(pattern.fullmatch(bad))
        self.assertIn("$sizeStatus -ne 122 -or $readStatus -ne 0",script)
        self.assertIn("$phase -ceq 'classified' -and $ledger -ceq 'modern-unused'",script)
        self.assertIn("'api-empty-status' { return ($nativeStatus -eq 4306) }",script)
        self.assertIn("'api-unsupported' { return ($nativeStatus -in @(50,120)) }",script)
        self.assertIn("-not (Test-RegistrationFields $fields $true)",script)

    def test_terminal_extent_only_bounded_zero_tail_with_final_next_zero(self):
        warp=ROOT / "experiments/AntiStutterCapture/WarpProducerFixture"
        contract=(warp / "registration_receipt.hpp").read_text(encoding="utf-8")
        script=(ROOT / "tests/windows-framelab-own-render-smoke.ps1").read_text(encoding="utf-8")
        supervisor=(warp / "own_render_supervisor.cpp").read_text(encoding="utf-8")
        self.assertIn("maximum_zero_terminal_tail=64",contract)
        self.assertIn("complete_block>remaining",contract)
        self.assertIn("if(next!=0) {out.kind=TerminalExtent::NonzeroNext;return out;}",contract)
        self.assertIn("if(tail>maximum_zero_terminal_tail)",contract)
        self.assertIn("for(std::size_t i=complete_block;i<remaining;++i)",contract)
        self.assertIn("if(last_block[i]!=0)",contract)
        self.assertIn("return r.next==0&&r.tail_zero==1",contract)
        self.assertIn("receipt.terminal=inspect_terminal_extent(instance.NextOffset,bytes+offset,remaining,block)",supervisor)
        self.assertIn("for(ULONG i=0;i<header.InstanceCount;++i)",supervisor)
        self.assertIn("instance.NextOffset<block||instance.NextOffset>remaining||instance.NextOffset%alignof(std::uint64_t)",supervisor)
        self.assertIn("receipt.terminal.kind==TerminalExtent::OverBudget?RegistrationClass::OverBudget:RegistrationClass::Malformed",supervisor)
        self.assertIn("$lastNext -ne 0 -or $tailBytes -lt 1 -or $tailBytes -gt 64 -or $tailZero -ne 1",script)
        self.assertIn("$extentFailure -and ($phase -cne 'last-extent' -or $reg -notin @(0,6))",script)
        self.assertIn("-not $extentAccepted -and -not",script)
        self.assertIn("regExtent=(?<extent>not-examined|exact|zero-tail|nonzero-next|malformed|over-budget|nonzero-tail)",script)
        self.assertIn("regLastNext=(?<lastNext>[0-9]{1,10}) regTailBytes=(?<tailBytes>[0-9]{1,10}) regTailZero=(?<tailZero>[012])",script)

    def test_receipt_labels_and_privacy_allowlist(self):
        labels = set(re.findall(r'receipt\("([a-z0-9-]+)"', CODE))
        allowed = PS.split("$steps = @(", 1)[1].split(")", 1)[0]
        self.assertEqual(labels, set(re.findall(r"'([a-z0-9-]+)'", allowed)))
        pattern = re.compile(re.search(r"\$pattern = '([^']+)'", PS).group(1).replace("(?<", "(?P<"))
        good = ('{"kind":"opti-owned-etw-v1","role":"controller","phase":"marker",'
                '"step":"phase-result","status":0,"a":1,"b":1,"c":1,"d":1,"e":1,"f":0}')
        self.assertIsNotNone(pattern.fullmatch(good))
        for bad in (
            good.replace('"a":1', '"pid":123'),
            good.replace('"b":1', '"b":"C:/synthetic"'),
            good.replace('"role":"controller"', '"role":"outside"'),
            good.replace('"phase":"marker"', '"phase":"custom"'),
            good.replace('"status":0', '"status":-1'),
            good.replace('"step":"phase-result"', '"step":"path/secret"'),
            good + " additional text",
            good[:-1] + ',"nonce":"synthetic"}',
        ):
            self.assertIsNone(pattern.fullmatch(bad), bad)
        # Native stage details do not print raw identity even when a query fails.
        emit = CODE.split("void receipt(", 1)[1].split("bool guid_equal", 1)[0]
        for token in ("name_.c_str()", "logger", "pid", "nonce", "GetCommandLine", "GetModuleFileName"):
            self.assertNotIn(token, emit)
        self.assertIn("identity_mask(q)==127u", CODE)
        self.assertIn("EventEnabled(registration,&desc)", CODE)
        self.assertEqual(CODE.count("EventWrite(registration,&desc,1,&data)"), 1)
        self.assertIn("templateFlags=%lu", METADATA)
        self.assertIn("countOrIndex=%u lengthOrIndex=%u mapPresent=%u", METADATA)


if __name__ == "__main__":
    unittest.main()
