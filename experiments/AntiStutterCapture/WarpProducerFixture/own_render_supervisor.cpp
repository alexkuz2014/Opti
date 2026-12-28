// Separate hosted Windows engineering fixture: exact same-executable WARP child,
// no game/foreign PID selector, no ETW control/enable, no frame/display inference.
#ifndef OPTI_FRAME_LAB_RENDER_TEST
#error Compile only the separate explicitly approved FrameLab render-test executable.
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include "warp_producer_native.hpp"
#include "own_submission_receipt.hpp"
#include "registration_receipt.hpp"
#include <evntrace.h>
#include <array>
#include <cerrno>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <string>
#include <new>
#include <vector>

using namespace opti::warp_fixture;
namespace {
constexpr int failure = 2, closed = 77;
constexpr DWORD ready_wait_ms = 15000, done_wait_ms = 12000, exit_wait_ms = 10000;
static_assert(sizeof(void*) == 8);
// This deliberate fixture does not authorize or change any other Opti native path.
static_assert(!native_fixture_approved);

bool equals_env(const wchar_t* key,const wchar_t* expected) {
    wchar_t value[96]{};
    const DWORD n=GetEnvironmentVariableW(key,value,_countof(value));
    return n && n<_countof(value) && std::wcscmp(value,expected)==0;
}
bool authorized() {
    // The trusted CI job must additionally require both *same source/run* predecessor
    // proofs, after independent review. This environment check is accident prevention,
    // not proof of a GitHub result or security boundary. No ordinary build links this TU.
    if(!equals_env(L"GITHUB_ACTIONS",L"true") || !equals_env(L"RUNNER_OS",L"Windows") ||
       !equals_env(L"RUNNER_ENVIRONMENT",L"github-hosted") ||
       !equals_env(L"OPTI_FRAME_LAB_OWN_RENDER_AUTHORIZED",L"1") ||
       !equals_env(L"OPTI_FRAME_LAB_VERIFIED_PREREQUISITES",L"owned-marker-and-sdk-exact-head")) return false;
    wchar_t head[96]{};
    if(GetEnvironmentVariableW(L"OPTI_FRAME_LAB_SOURCE_HEAD",head,_countof(head))!=40) return false;
    for(unsigned i=0;i<40;++i) if(!((head[i]>=L'0'&&head[i]<=L'9')||(head[i]>=L'a'&&head[i]<=L'f')))return false;
    return equals_env(L"OPTI_FRAME_LAB_OWNED_HEAD",head)&&equals_env(L"OPTI_FRAME_LAB_SDK_HEAD",head);
}
struct Handle {
    HANDLE h{};
    Handle()=default;
    Handle(const Handle&)=delete;
    Handle& operator=(const Handle&)=delete;
    ~Handle(){if(valid()) CloseHandle(h);}
    bool valid()const noexcept{return h&&h!=INVALID_HANDLE_VALUE;}
};
struct View {
    void* data{};
    ~View(){if(data) UnmapViewOfFile(data);}
};
struct OwnChild {
    Handle process, thread;
    DWORD pid{};
    FILETIME creation{};
    bool same_identity() const {
        FILETIME c{},e{},k{},u{};
        return process.valid() && pid && GetProcessId(process.h)==pid &&
            GetProcessTimes(process.h,&c,&e,&k,&u) && CompareFileTime(&creation,&c)==0;
    }
    bool alive() const { return same_identity() && WaitForSingleObject(process.h,0)==WAIT_TIMEOUT; }
    bool wait_signal(HANDLE signal,DWORD timeout) const {
        HANDLE waits[]{process.h,signal}; // early child exit always wins over a simultaneously signaled event
        return alive() && WaitForMultipleObjects(2,waits,FALSE,timeout)==WAIT_OBJECT_0+1 && alive();
    }
    bool wait_exit(DWORD& status) const {
        return process.valid() && WaitForSingleObject(process.h,exit_wait_ms)==WAIT_OBJECT_0 &&
            same_identity() && GetExitCodeProcess(process.h,&status) && status!=STILL_ACTIVE;
    }
};
HANDLE parsed_handle(const wchar_t* raw) {
    if(!raw||!*raw)return nullptr;
    for(const wchar_t* c=raw;*c;++c)if(*c<L'0'||*c>L'9')return nullptr;
    errno=0; wchar_t* end{};
    const auto value=std::wcstoull(raw,&end,10);
    if(errno||!end||*end||!value||value==UINTPTR_MAX)return nullptr;
    return reinterpret_cast<HANDLE>(static_cast<uintptr_t>(value));
}
// All values originate in the supervisor's anonymous inherited handle list. No
// named object, PID lookup, access escalation or arbitrary local target selection.
int child_main(int argc,wchar_t** argv) {
    if(argc!=8)return failure;
    HANDLE values[6]{};
    for(unsigned i=0;i<6;++i) {
        values[i]=parsed_handle(argv[i+2]);
        if(!values[i])return failure;
        for(unsigned j=0;j<i;++j)if(values[i]==values[j])return failure;
    }
    View view{MapViewOfFile(values[5],FILE_MAP_WRITE,0,0,sizeof(CompletedRenderReceipt))};
    if(!view.data)return failure;
    return static_cast<int>(run_own_render_child({values[0],values[1],values[2],values[3],values[4]},view.data));
}

// Read-only bounded registration preflight. It neither enables a provider nor reads
// any payload, process image, other logger's state or other process handle. Only a
// typed disposition about our exact still-held WARP child leaves this function.
static_assert(ERROR_FILE_NOT_FOUND==2&&ERROR_NOT_FOUND==1168&&ERROR_EMPTY==4306&&ERROR_NOT_SUPPORTED==50&&
    ERROR_CALL_NOT_IMPLEMENTED==120&&ERROR_ACCESS_DENIED==5&&ERROR_PRIVILEGE_NOT_HELD==1314&&ERROR_INSUFFICIENT_BUFFER==122);
RegistrationReceipt read_own_registration(const OwnChild& child) {
    RegistrationReceipt receipt{};
    receipt.live_before=child.alive();
    auto finish=[&](Registration outcome,RegistrationPhase phase,RegistrationClass ledger) {
        receipt.live_after=child.alive(); // retained original identity, even after an unsuccessful native query
        receipt.outcome=receipt.live_after?outcome:Registration::StaleChild;
        receipt.phase=phase;receipt.ledger=receipt.live_after?ledger:RegistrationClass::Stale;
        return receipt;
    };
    if(!receipt.live_before)return finish(Registration::StaleChild,RegistrationPhase::HeldBefore,RegistrationClass::Stale);
    GUID provider{0xca11c036,0x0102,0x4a2d,{0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
    constexpr ULONG max_bytes=65536, max_instances=256;
    ULONG needed{};
    const auto size_status=EnumerateTraceGuidsEx(TraceGuidQueryInfo,&provider,static_cast<ULONG>(sizeof(provider)),nullptr,0,&needed);
    receipt.size_status=size_status;receipt.required=needed;
    if(size_status!=ERROR_INSUFFICIENT_BUFFER)return finish(Registration::Unknown,RegistrationPhase::SizeCall,registration_api_class(size_status));
    if(needed<sizeof(TRACE_GUID_INFO)||needed>max_bytes)return finish(Registration::Unknown,RegistrationPhase::SizeBounds,
        needed>max_bytes?RegistrationClass::OverBudget:RegistrationClass::Malformed);
    if(!child.alive())return finish(Registration::StaleChild,RegistrationPhase::HeldAfterSize,RegistrationClass::Stale);
    std::vector<std::uint64_t> buffer;
    try { buffer.resize((needed+7u)/8u); } catch(const std::bad_alloc&) {
        return finish(Registration::Unknown,RegistrationPhase::Allocation,RegistrationClass::AllocationUnavailable);
    }
    ULONG used{};
    const auto read_status=EnumerateTraceGuidsEx(TraceGuidQueryInfo,&provider,static_cast<ULONG>(sizeof(provider)),buffer.data(),needed,&used);
    receipt.read_status=read_status;receipt.returned=used;
    if(read_status!=ERROR_SUCCESS)return finish(Registration::Unknown,RegistrationPhase::ReadCall,registration_api_class(read_status));
    if(used<sizeof(TRACE_GUID_INFO)||used>needed)return finish(Registration::Unknown,RegistrationPhase::ReadBounds,RegistrationClass::Malformed);
    if(!child.alive())return finish(Registration::StaleChild,RegistrationPhase::HeldAfterRead,RegistrationClass::Stale);
    const auto* bytes=reinterpret_cast<const unsigned char*>(buffer.data());
    TRACE_GUID_INFO header{};std::memcpy(&header,bytes,sizeof(header));
    if(header.Reserved||header.InstanceCount>max_instances||(!header.InstanceCount&&used!=sizeof(header)))
        return finish(Registration::Unknown,RegistrationPhase::Header,header.InstanceCount>max_instances?RegistrationClass::OverBudget:RegistrationClass::Malformed);
    std::size_t offset=sizeof(header); unsigned own_matches=0; bool other_uncertain=false;
    Registration outcome=Registration::MissingOwnRegistration;
    RegistrationClass ledger=header.InstanceCount?RegistrationClass::MissingOwn:RegistrationClass::EmptyLedger;
    for(ULONG i=0;i<header.InstanceCount;++i) {
        if(offset>used||used-offset<sizeof(TRACE_PROVIDER_INSTANCE_INFO))
            return finish(Registration::Unknown,RegistrationPhase::InstanceBounds,RegistrationClass::Malformed);
        TRACE_PROVIDER_INSTANCE_INFO instance{};std::memcpy(&instance,bytes+offset,sizeof(instance));
        const auto remaining=static_cast<std::size_t>(used)-offset;
        if(instance.EnableCount>(remaining-sizeof(instance))/sizeof(TRACE_ENABLE_INFO))
            return finish(Registration::Unknown,RegistrationPhase::EnableBounds,RegistrationClass::Malformed);
        const auto block=sizeof(instance)+static_cast<std::size_t>(instance.EnableCount)*sizeof(TRACE_ENABLE_INFO);
        if(i+1<header.InstanceCount) {
            if(instance.NextOffset<block||instance.NextOffset>remaining||instance.NextOffset%alignof(std::uint64_t))
                return finish(Registration::Unknown,RegistrationPhase::NextOffset,RegistrationClass::Malformed);
        } else {
            // Exactly the documented count and complete enable-record bounds are
            // already checked. Final NextOffset must still be zero. Only a bounded
            // all-zero terminal tail is admissible; never interpret or export it.
            receipt.terminal=inspect_terminal_extent(instance.NextOffset,bytes+offset,remaining,block);
            if(!terminal_extent_accepted(receipt.terminal))
                return finish(Registration::Unknown,RegistrationPhase::LastExtent,
                    receipt.terminal.kind==TerminalExtent::OverBudget?RegistrationClass::OverBudget:RegistrationClass::Malformed);
        }
        if(instance.Pid==child.pid) {
            if(++own_matches>1)return finish(Registration::Ambiguous,RegistrationPhase::OwnLedger,RegistrationClass::DuplicateOwn);
            if(instance.Flags&(TRACE_PROVIDER_FLAG_LEGACY|TRACE_PROVIDER_FLAG_PRE_ENABLE)) {
                outcome=Registration::LegacyOrPreEnabled;ledger=RegistrationClass::LegacyOrPreEnabled;
            } else if(instance.Flags!=0) {outcome=Registration::Ambiguous;ledger=RegistrationClass::UnknownOwnFlags;}
            else if(instance.EnableCount!=0) {outcome=Registration::AlreadyEnabled;ledger=RegistrationClass::AlreadyEnabled;}
            else {outcome=Registration::ModernUnused;ledger=RegistrationClass::ModernUnused;}
        } else if(instance.Flags!=0) {
            // No other identity/enabler is output or dereferenced. Uncertain provider
            // registration/flavor is a reason to withhold a *future* enable decision.
            other_uncertain=true;
        }
        offset+=instance.NextOffset;
    }
    if(!child.alive())return finish(Registration::StaleChild,RegistrationPhase::HeldTerminal,RegistrationClass::Stale);
    if(outcome==Registration::ModernUnused&&other_uncertain) {
        outcome=Registration::Ambiguous;ledger=RegistrationClass::OtherUncertain;
    }
    return finish(outcome,RegistrationPhase::Classified,ledger); // observation only, never provider-control authority
}
void print_registration(const RegistrationReceipt& r) {
    std::printf(" registration=%u regPhase=%s regClass=%s regSizeStatus=%u regReadStatus=%u regRequired=%u regReturned=%u regLiveBefore=%u regLiveAfter=%u regExtent=%s regLastNext=%u regTailBytes=%u regTailZero=%u",
        static_cast<unsigned>(r.outcome),registration_phase_name(r.phase),registration_class_name(r.ledger),
        static_cast<unsigned>(r.size_status),static_cast<unsigned>(r.read_status),static_cast<unsigned>(r.required),
        static_cast<unsigned>(r.returned),r.live_before?1u:0u,r.live_after?1u:0u,terminal_extent_name(r.terminal.kind),
        static_cast<unsigned>(r.terminal.next), static_cast<unsigned>(r.terminal.tail_bytes),r.terminal.tail_zero);
}

bool validate_receipt(const CompletedRenderReceipt& r,std::uint64_t frequency,std::int64_t first_tick,std::int64_t last_tick,OwnSubmissionCadence& out) {
    out={};
    return r.version==1&&r.status==ChildStatus::Complete&&
        summarize_own_submissions(r.producer,frequency,first_tick,last_tick,out);
}

bool launch_child(const std::array<HANDLE,6>& values,HANDLE nul,OwnChild& child) {
    std::wstring exe(32768,L'\0');
    const DWORD n=GetModuleFileNameW(nullptr,exe.data(),static_cast<DWORD>(exe.size()));
    if(!n||n>=exe.size())return false;
    exe.resize(n);if(exe.find(L'"')!=std::wstring::npos)return false;
    std::wstring command=L"\""+exe+L"\" --owned-render-child";
    for(auto h:values)command+=L" "+std::to_wstring(reinterpret_cast<uintptr_t>(h));
    SIZE_T bytes{};InitializeProcThreadAttributeList(nullptr,1,0,&bytes);
    if(!bytes)return false;
    auto* list=static_cast<PPROC_THREAD_ATTRIBUTE_LIST>(HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes));
    if(!list)return false;
    if(!InitializeProcThreadAttributeList(list,1,0,&bytes)){HeapFree(GetProcessHeap(),0,list);return false;}
    HANDLE allowed[]{values[0],values[1],values[2],values[3],values[4],values[5],nul};
    STARTUPINFOEXW si{};si.StartupInfo.cb=static_cast<DWORD>(sizeof(si));si.lpAttributeList=list;
    si.StartupInfo.dwFlags=STARTF_USESTDHANDLES;si.StartupInfo.hStdInput=nul;si.StartupInfo.hStdOutput=nul;si.StartupInfo.hStdError=nul;
    PROCESS_INFORMATION information{};
    const BOOL listed=UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,allowed,sizeof(allowed),nullptr,nullptr);
    const BOOL launched=listed&&CreateProcessW(exe.c_str(),command.data(),nullptr,nullptr,TRUE,
        EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW,nullptr,nullptr,&si.StartupInfo,&information);
    DeleteProcThreadAttributeList(list);HeapFree(GetProcessHeap(),0,list);
    if(!launched)return false;
    child.process.h=information.hProcess;child.thread.h=information.hThread;child.pid=information.dwProcessId;
    FILETIME e{},k{},u{};
    return child.pid&&GetProcessId(child.process.h)==child.pid&&
        GetProcessTimes(child.process.h,&child.creation,&e,&k,&u)&&child.alive();
}

int run_supervisor() {
    SECURITY_ATTRIBUTES security{static_cast<DWORD>(sizeof(security)),nullptr,TRUE};
    std::array<Handle,5> signals;
    for(auto& signal:signals) {
        signal.h=CreateEventW(&security,TRUE,FALSE,nullptr);
        if(!signal.valid()){std::puts("FRAME-LAB own-render setup failed");return failure;}
    }
    Handle mapping;mapping.h=CreateFileMappingW(INVALID_HANDLE_VALUE,&security,PAGE_READWRITE,0,static_cast<DWORD>(sizeof(CompletedRenderReceipt)),nullptr);
    if(!mapping.valid()){std::puts("FRAME-LAB own-render mapping failed");return failure;}
    View view{MapViewOfFile(mapping.h,FILE_MAP_READ,0,0,sizeof(CompletedRenderReceipt))};
    Handle nul;nul.h=CreateFileW(L"NUL",GENERIC_READ|GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,&security,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
    if(!view.data||!nul.valid()){std::puts("FRAME-LAB own-render mapping failed");return failure;}
    std::array<HANDLE,6> values{signals[0].h,signals[1].h,signals[2].h,signals[3].h,signals[4].h,mapping.h};
    OwnChild child;
    const char* stage="launch";
    RegistrationReceipt registration{};
    OwnSubmissionCadence cadence{};
    bool qualified=false;
    if(launch_child(values,nul.h,child)) {
        stage="ready";
        if(child.wait_signal(values[0],ready_wait_ms)) {
            stage="registration";
            registration=read_own_registration(child);
            if(child.alive()&&registration.outcome!=Registration::StaleChild) {
                stage="done";
                LARGE_INTEGER first{},last{},frequency{};
                if(QueryPerformanceFrequency(&frequency)&&frequency.QuadPart>0&&QueryPerformanceCounter(&first)&&
                   SetEvent(values[1])&&child.wait_signal(values[2],done_wait_ms)&&QueryPerformanceCounter(&last)) {
                    stage="receipt";
                    CompletedRenderReceipt result{};std::memcpy(&result,view.data,sizeof(result));
                    if(validate_receipt(result,static_cast<std::uint64_t>(frequency.QuadPart),first.QuadPart,last.QuadPart,cadence)&&child.alive())qualified=true;
                }
            }
        }
    }
    // Only our inherited cancellation/retire events; never terminate, reopen, or
    // send anything to a different process. Unconfirmed exit discards the runner.
    DWORD child_exit=0xffffffffu;
    bool exit_confirmed=false;
    if(child.process.valid()) {
        if(qualified)stage="retire";
        const bool cancel_signaled=qualified||(SetEvent(values[4])!=FALSE);
        const bool retire_signaled=SetEvent(values[3])!=FALSE; // independently release even if cancellation failed
        const bool released=cancel_signaled&&retire_signaled;
        exit_confirmed=child.wait_exit(child_exit);
        if(!released||!exit_confirmed||child_exit!=0)qualified=false;
    } else qualified=false;
    if(!qualified) {
        std::printf("FRAME-LAB own-render failed stage=%s childExit=%lu exitConfirmed=%u",stage,child_exit,exit_confirmed?1u:0u);
        print_registration(registration);std::putchar('\n');
        return failure;
    }
    // Only measured own API attempt-spacing aggregate, never rendered/displayed FPS.
    std::printf("FRAME-LAB own-render pass calls=%u intervals=%u minSubmissionUs=%u meanSubmissionUs=%u maxSubmissionUs=%u",
        cadence.count,cadence.intervals,cadence.low_us,cadence.mean_us,cadence.high_us);
    print_registration(registration);std::puts(" lifetime=1 retired=1 nativeCapture=0");
    return 0;
}
} // namespace
int wmain(int argc,wchar_t** argv) {
    if(!authorized())return closed;
    try {
        if(argc==2&&std::wcscmp(argv[1],L"--own-warp-render-only")==0)return run_supervisor();
        if(argc>1&&std::wcscmp(argv[1],L"--owned-render-child")==0)return child_main(argc,argv);
        return closed;
    } catch(...) {
        // No recovery by process/logger enumeration or foreign handle. A failed
        // supervisor leaves completion unconfirmed and requires runner disposal.
        std::puts("FRAME-LAB own-render supervisor exception; completion unconfirmed");return failure;
    }
}
