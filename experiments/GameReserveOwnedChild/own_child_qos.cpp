// Standalone engineering fixture only. Never linked into Opti; no external PID/path/setting selector.
#ifndef OPTI_GAME_RESERVE_OWN_CHILD_TEST
#error Compile only the separate explicitly approved Game Reserve own-child fixture.
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include "qos_contract.hpp"
#include <array>
#include <atomic>
#include <cstdio>
#include <cwchar>
#include <string>
using namespace opti::owned_qos;
namespace {
constexpr int locked_exit=77, failed_exit=2;
constexpr DWORD child_lifetime_ms=25000, forward_deadline_ms=15000, cleanup_wait_ms=3000, owned_exit_code=0x4F505449;
static_assert(sizeof(void*)==8 && sizeof(DWORD)==sizeof(std::uint32_t));
static_assert(PROCESS_POWER_THROTTLING_CURRENT_VERSION==current_power_version &&
    PROCESS_POWER_THROTTLING_EXECUTION_SPEED==execution_speed && PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION==timer_resolution);
static_assert(MEMORY_PRIORITY_NORMAL==memory_normal && MEMORY_PRIORITY_BELOW_NORMAL==memory_below_normal);
std::atomic<bool> stop_requested{false};
static_assert(std::atomic<bool>::is_always_lock_free);
BOOL WINAPI stop_handler(DWORD type) noexcept {
    if(type==CTRL_C_EVENT || type==CTRL_BREAK_EVENT){stop_requested.store(true,std::memory_order_relaxed);return TRUE;}
    return FALSE; // abnormal process termination closes its private kill-on-close job
}
struct Deadline {
    ULONGLONG start{GetTickCount64()};
    bool expired() const noexcept {return stop_requested.load(std::memory_order_relaxed)||GetTickCount64()-start>=forward_deadline_ms;}
};
bool equals_env(const wchar_t* key,const wchar_t* expected) noexcept {
    wchar_t value[96]{};const DWORD n=GetEnvironmentVariableW(key,value,_countof(value));
    return n && n<_countof(value) && std::wcscmp(value,expected)==0;
}
bool authorized() noexcept {
    // Accident prevention only. A trusted reviewed workflow must separately authorize the exact head on a disposable hosted runner.
    if(!equals_env(L"GITHUB_ACTIONS",L"true")||!equals_env(L"RUNNER_OS",L"Windows")||
       !equals_env(L"RUNNER_ENVIRONMENT",L"github-hosted")||!equals_env(L"OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED",L"1"))return false;
    wchar_t head[96]{};
    if(GetEnvironmentVariableW(L"OPTI_GAME_RESERVE_SOURCE_HEAD",head,_countof(head))!=40)return false;
    for(unsigned i=0;i<40;++i)if(!((head[i]>=L'0'&&head[i]<=L'9')||(head[i]>=L'a'&&head[i]<=L'f')))return false;
    return equals_env(L"OPTI_GAME_RESERVE_APPROVED_HEAD",head);
}
struct Handle {
    HANDLE h{};
    Handle()=default;Handle(const Handle&)=delete;Handle& operator=(const Handle&)=delete;
    ~Handle(){close();}
    bool valid()const noexcept{return h&&h!=INVALID_HANDLE_VALUE;}
    void close()noexcept{if(valid())CloseHandle(h);h=nullptr;}
    bool noninherited()const noexcept{DWORD flags{};return valid()&&GetHandleInformation(h,&flags)&&!(flags&HANDLE_FLAG_INHERIT);}
};
struct Attributes {
    LPPROC_THREAD_ATTRIBUTE_LIST list{};bool initialized{};
    ~Attributes(){if(initialized)DeleteProcThreadAttributeList(list);if(list)HeapFree(GetProcessHeap(),0,list);}
    bool prepare(HANDLE* job,DWORD& error)noexcept{
        SIZE_T bytes{};
        if(InitializeProcThreadAttributeList(nullptr,1,0,&bytes)){error=ERROR_INVALID_DATA;return false;}
        error=GetLastError();if(error!=ERROR_INSUFFICIENT_BUFFER||!bytes||bytes>65536)return false;
        list=static_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes));
        if(!list){error=ERROR_NOT_ENOUGH_MEMORY;return false;}
        if(!InitializeProcThreadAttributeList(list,1,0,&bytes)){error=GetLastError();return false;}
        initialized=true;
        if(!UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,job,sizeof(*job),nullptr,nullptr)){
            error=GetLastError();return false;
        }
        error=0;return true;
    }
};
enum class Setup : unsigned { not_started, ready, path_unavailable, job_unavailable, attribute_unavailable, spawn_failed, identity_unconfirmed, cancelled, supervisor_failed };
enum class Cleanup : unsigned { not_created, already_exited, terminated_waited, private_job_closed_waited, unconfirmed };
struct SetupReceipt {Setup stage{Setup::not_started};DWORD error{};};
struct OwnedChild {
    Handle job,process,thread;DWORD pid{};FILETIME created{};bool creation_known{}, retired{};
    Cleanup cleanup{Cleanup::not_created};
    ~OwnedChild(){retire();}
    bool same_identity()const noexcept{
        FILETIME c{},e{},k{},u{};
        return creation_known&&process.valid()&&pid&&pid!=GetCurrentProcessId()&&GetProcessId(process.h)==pid&&
            GetProcessTimes(process.h,&c,&e,&k,&u)&&CompareFileTime(&created,&c)==0;
    }
    bool alive()const noexcept{
        BOOL member=FALSE;
        return same_identity()&&job.valid()&&IsProcessInJob(process.h,job.h,&member)&&member&&
            WaitForSingleObject(process.h,0)==WAIT_TIMEOUT;
    }
    SetupReceipt create(const Deadline& deadline){
        wchar_t module[32768]{};
        const DWORD count=GetModuleFileNameW(nullptr,module,_countof(module));
        if(!count||count>=_countof(module))return {Setup::path_unavailable,count?ERROR_INSUFFICIENT_BUFFER:GetLastError()};
        // Exact local executable path, never search PATH or accept a target supplied by the caller.
        if(count<4||!((module[0]>=L'A'&&module[0]<=L'Z')||(module[0]>=L'a'&&module[0]<=L'z'))||module[1]!=L':'||module[2]!=L'\\')return {Setup::path_unavailable,ERROR_INVALID_NAME};
        std::wstring command=L"\"";command+=module;command+=L"\" --owned-idle-child";
        if(deadline.expired())return {Setup::cancelled,0};
        job.h=CreateJobObjectW(nullptr,nullptr); // anonymous; only this parent retains its handle
        if(!job.valid())return {Setup::job_unavailable,GetLastError()};
        if(!job.noninherited())return {Setup::job_unavailable,ERROR_INVALID_HANDLE};
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE|JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
        limits.BasicLimitInformation.ActiveProcessLimit=1;
        if(!SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limits,static_cast<DWORD>(sizeof(limits))))
            return {Setup::job_unavailable,GetLastError()};
        // Assign the fresh job as part of CreateProcess, not by opening a PID later. No breakaway/fallback.
        HANDLE job_list[]{job.h};Attributes attributes;DWORD error{}; // attribute value outlives attribute list
        if(!attributes.prepare(job_list,error))return {Setup::attribute_unavailable,error};
        STARTUPINFOEXW si{};si.StartupInfo.cb=static_cast<DWORD>(sizeof(si));si.lpAttributeList=attributes.list;
        PROCESS_INFORMATION pi{};
        if(deadline.expired())return {Setup::cancelled,0};
        if(!CreateProcessW(module,command.data(),nullptr,nullptr,FALSE,EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW,
            nullptr,nullptr,&si.StartupInfo,&pi))return {Setup::spawn_failed,GetLastError()};
        process.h=pi.hProcess;thread.h=pi.hThread;pid=pi.dwProcessId; // retain exact returned object; NEVER OpenProcess or replace the handle
        FILETIME e{},k{},u{};
        if(process.valid()&&GetProcessId(process.h)==pid&&pid&&pid!=GetCurrentProcessId()&&
            GetProcessTimes(process.h,&created,&e,&k,&u)&&(created.dwHighDateTime||created.dwLowDateTime))creation_known=true;
        if(!process.noninherited()||!thread.noninherited()||!alive())return {Setup::identity_unconfirmed,0};
        wchar_t image[32768]{};DWORD image_count=_countof(image);
        if(!QueryFullProcessImageNameW(process.h,0,image,&image_count))return {Setup::identity_unconfirmed,GetLastError()};
        if(!image_count||image_count>=_countof(image)||CompareStringOrdinal(module,static_cast<int>(count),image,static_cast<int>(image_count),TRUE)!=CSTR_EQUAL||!alive())
            return {Setup::identity_unconfirmed,0};
        thread.close(); // original process handle and creation time remain held
        return deadline.expired()?SetupReceipt{Setup::cancelled,0}:SetupReceipt{Setup::ready,0};
    }
    Cleanup retire()noexcept{
        if(retired)return cleanup;
        retired=true;thread.close();
        if(!process.valid()){job.close();return cleanup=Cleanup::not_created;}
        const DWORD before=WaitForSingleObject(process.h,0);
        if(before==WAIT_OBJECT_0){job.close();return cleanup=Cleanup::already_exited;}
        // Only the retained object returned by our own creation; no PID lookup or tree kill.
        if(before==WAIT_TIMEOUT&&same_identity()&&TerminateProcess(process.h,owned_exit_code)&&
            WaitForSingleObject(process.h,cleanup_wait_ms)==WAIT_OBJECT_0&&same_identity()){
            DWORD status{};
            if(GetExitCodeProcess(process.h,&status)&&status==owned_exit_code){job.close();return cleanup=Cleanup::terminated_waited;}
        }
        // On failed/ambiguous explicit retirement, release only our anonymous job (one child max),
        // then wait on the exact held process. This can prove cleanup, not a successful QoS trial.
        job.close();
        return cleanup=WaitForSingleObject(process.h,cleanup_wait_ms)==WAIT_OBJECT_0?
            Cleanup::private_job_closed_waited:Cleanup::unconfirmed;
    }
};
CallStatus classify(DWORD error) noexcept{
    if(error==ERROR_NOT_SUPPORTED||error==ERROR_CALL_NOT_IMPLEMENTED||error==ERROR_INVALID_FUNCTION)return CallStatus::unsupported;
    if(error==ERROR_ACCESS_DENIED||error==ERROR_PRIVILEGE_NOT_HELD)return CallStatus::denied;
    return CallStatus::failed; // an invalid parameter or unexpected error is not proof of absent capability
}
template<class State> struct NativeTraits;
template<> struct NativeTraits<PowerState>{
    using Raw=PROCESS_POWER_THROTTLING_STATE;
    static constexpr PROCESS_INFORMATION_CLASS kind=ProcessPowerThrottling;
    static Raw for_read()noexcept{return {PROCESS_POWER_THROTTLING_CURRENT_VERSION,0,0};}
    static Raw for_write(PowerState v)noexcept{return {v.version,v.control,v.state};}
    static PowerState decode(Raw v)noexcept{return {v.Version,v.ControlMask,v.StateMask};}
};
template<> struct NativeTraits<MemoryState>{
    using Raw=MEMORY_PRIORITY_INFORMATION;
    static constexpr PROCESS_INFORMATION_CLASS kind=ProcessMemoryPriority;
    static Raw for_read()noexcept{return {};}
    static Raw for_write(MemoryState v)noexcept{return {v.priority};}
    static MemoryState decode(Raw v)noexcept{return {v.MemoryPriority};}
};
// Closed adapter: no caller-supplied handle, PID, class or arbitrary value. The
// only write is the exact proposal derived from this port's confirmed original,
// and at most one exact restoration if that write was attempted.
template<class State> struct NativePort {
    OwnedChild& child;const Deadline& deadline;
    std::optional<State> original{};bool original_read{}, forward_attempted{}, restoration_attempted{};
    CallStatus forward_status()const noexcept{return guard(Phase::forward);}
    CallStatus guard(Phase phase)const noexcept{
        if(phase==Phase::forward&&deadline.expired())return CallStatus::cancelled;
        if(!child.alive())return CallStatus::identity_lost;
        return phase==Phase::forward&&deadline.expired()?CallStatus::cancelled:CallStatus::ok;
    }
    Call completion(BOOL result,DWORD error)const noexcept{
        if(!child.alive())return {CallStatus::identity_lost,true,error};
        return {result?CallStatus::ok:classify(error),true,error};
    }
    Read<State> read(Phase phase)noexcept{
        using T=NativeTraits<State>;
        typename T::Raw raw=T::for_read();
        const auto gate=guard(phase);if(gate!=CallStatus::ok)return {{gate,false,0},{}};
        const BOOL result=GetProcessInformation(child.process.h,T::kind,&raw,static_cast<DWORD>(sizeof(raw)));
        const DWORD error=result?0:GetLastError();
        const auto call=completion(result,error);
        const std::optional<State> value=call.confirmed()?std::optional<State>(T::decode(raw)):std::nullopt;
        if(phase==Phase::forward&&!original_read){original_read=true;original=value;}
        return {call,value};
    }
    Call write(State value,Phase phase)noexcept{
        using T=NativeTraits<State>;
        if(!original)return {CallStatus::failed,false,0};
        if(phase==Phase::forward){
            const auto planned=propose(*original).value;
            if(forward_attempted||!planned||!(value==*planned))return {CallStatus::failed,false,0};
        }else if(!forward_attempted||restoration_attempted||!(value==*original))return {CallStatus::failed,false,0};
        typename T::Raw raw=T::for_write(value);
        const auto gate=guard(phase);if(gate!=CallStatus::ok)return {gate,false,0};
        if(phase==Phase::forward)forward_attempted=true;else restoration_attempted=true;
        const BOOL result=SetProcessInformation(child.process.h,T::kind,&raw,static_cast<DWORD>(sizeof(raw)));
        const DWORD error=result?0:GetLastError();
        return completion(result,error);
    }
};
void value(const std::optional<PowerState>& v)noexcept{
    if(!v){std::printf("-");return;}std::printf("%u:%u:%u",static_cast<unsigned>(v->version),static_cast<unsigned>(v->control),static_cast<unsigned>(v->state));
}
void value(const std::optional<MemoryState>& v)noexcept{
    if(!v){std::printf("-");return;}std::printf("%u",static_cast<unsigned>(v->priority));
}
void call(Call c)noexcept{std::printf("%u:%u:%u",static_cast<unsigned>(c.status),c.attempted?1u:0u,static_cast<unsigned>(c.error));}
template<class State> void print_trial(const char* label,const TrialReceipt<State>& r)noexcept{
    std::printf(" %sOutcome=%u %sOriginal=",label,static_cast<unsigned>(r.outcome),label);value(r.original.value);
    std::printf(" %sProposed=",label);value(r.proposed);std::printf(" %sApplied=",label);value(r.applied.value);
    std::printf(" %sRestored=",label);value(r.restored.value);std::printf(" %sCalls=",label);
    call(r.original.call);std::printf(",");call(r.apply);std::printf(",");call(r.applied.call);std::printf(",");call(r.restore);std::printf(",");call(r.restored.call);
}
int supervisor(){
    Deadline deadline;OwnedChild child;SetupReceipt setup;TrialReceipt<PowerState> power;TrialReceipt<MemoryState> memory;
    bool lifetime=false;
    const BOOL handling=SetConsoleCtrlHandler(stop_handler,TRUE);
    if(!handling)setup={Setup::supervisor_failed,GetLastError()};
    else{
        setup=child.create(deadline);
        if(setup.stage==Setup::ready){
            NativePort<PowerState> power_port{child,deadline};power=run_trial<PowerState>(power_port);
            if(power.safe_to_inspect_next()&&!deadline.expired()&&child.alive()){
                NativePort<MemoryState> memory_port{child,deadline};memory=run_trial<MemoryState>(memory_port);
            }
            lifetime=child.alive();
        }
    }
    const bool expired_before_cleanup=deadline.expired();const auto cleanup=child.retire();
    const bool cancelled=expired_before_cleanup||stop_requested.load(std::memory_order_relaxed);
    if(handling)SetConsoleCtrlHandler(stop_handler,FALSE);
    const bool pass=setup.stage==Setup::ready&&power.passed()&&memory.passed()&&lifetime&&!cancelled&&cleanup==Cleanup::terminated_waited;
    std::printf("GAME-RESERVE-QOS v1 setup=%u setupError=%u lifetime=%u cleanup=%u cancelled=%u",
        static_cast<unsigned>(setup.stage),static_cast<unsigned>(setup.error),lifetime?1u:0u,static_cast<unsigned>(cleanup),cancelled?1u:0u);
    print_trial("power",power);print_trial("memory",memory);std::printf(" nativeProduct=0 fps=0\n");
    return pass?0:failed_exit;
}
} // namespace
int wmain(int argc,wchar_t** argv){
    if(argc!=2||!authorized())return locked_exit;
    if(std::wcscmp(argv[1],L"--owned-idle-child")==0){Sleep(child_lifetime_ms);return 0;} // no child action/IPC/data
    if(std::wcscmp(argv[1],L"--run-owned-child-qos-proof")!=0)return locked_exit;
    try{return supervisor();}catch(...){return failed_exit;} // the retained private job closes on unwinding; never a positive receipt
}
