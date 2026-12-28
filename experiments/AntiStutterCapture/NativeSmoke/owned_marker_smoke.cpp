// Windows SDK-only isolated test. No production linkage, native capture enablement,
// system/kernel logger, file trace, manifest installation, real game or FPS evidence.
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <evntrace.h>
#include <evntprov.h>
#include <evntcons.h>
#include <tdh.h>
#include <objbase.h>
#include <array>
#include <atomic>
#include <cerrno>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <memory>
#include <string>
#include <vector>
#include "owned_trace_mode.hpp"

namespace {
constexpr int fail = 2, unavailable = 77;
constexpr DWORD ready_timeout = 8000, marker_timeout = 8000, drain_timeout = 6000;
constexpr ULONG trace_mode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING;
static_assert(trace_mode == opti::owned_marker_fixture::requested_trace_mode);
static_assert(EVENT_TRACE_STOP_ON_HYBRID_SHUTDOWN == opti::owned_marker_fixture::returned_shutdown_stop);
constexpr USHORT marker_id = 1;
constexpr ULONGLONG marker_keyword = 1;

// Diagnostic only. Fixed labels and numeric statuses/counts/boolean masks, never raw GUIDs,
// names, paths, PIDs, addresses, payload, environment, handles or another session's data.
// One synchronous WriteFile per bounded JSON line to the wrapper's own redirected file.
const char* receipt_role="controller";
const char* receipt_phase="main";
bool receipt_sink_ok() {
    const HANDLE output=GetStdHandle(STD_OUTPUT_HANDLE);
    return output && output!=INVALID_HANDLE_VALUE && GetFileType(output)==FILE_TYPE_DISK;
}
void receipt(const char* step,ULONG status=0,ULONG a=0,ULONG b=0,ULONG c=0,ULONG d=0,ULONG e=0,ULONG f=0) noexcept {
    char line[384]{};
    const int size=std::snprintf(line,sizeof(line),
        "{\"kind\":\"opti-owned-etw-v1\",\"role\":\"%s\",\"phase\":\"%s\","
        "\"step\":\"%s\",\"status\":%lu,\"a\":%lu,\"b\":%lu,\"c\":%lu,\"d\":%lu,\"e\":%lu,\"f\":%lu}\n",
        receipt_role,receipt_phase,step,status,a,b,c,d,e,f);
    if(size<=0 || static_cast<std::size_t>(size)>=sizeof(line) || !receipt_sink_ok())return;
    DWORD written{};
    // Diagnostics do not alter trace ownership/cleanup on a failed output write. Wrapper rejects absent/incomplete receipt.
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE),line,static_cast<DWORD>(size),&written,nullptr);
}
bool guid_equal(const GUID& a, const GUID& b) { return !!IsEqualGUID(a,b); }
bool is_denied(ULONG r) { return r == ERROR_ACCESS_DENIED || r == ERROR_PRIVILEGE_NOT_HELD || r == ERROR_NOT_SUPPORTED; }
bool env_equals(const wchar_t* name, const wchar_t* expected) {
    wchar_t buffer[96]{};
    const DWORD n = GetEnvironmentVariableW(name, buffer, _countof(buffer));
    return n && n < _countof(buffer) && std::wcscmp(buffer,expected)==0;
}
bool authorized_runner() {
    // This is an invocation guard, not a sandbox or proof about a host.
    return env_equals(L"GITHUB_ACTIONS",L"true") && env_equals(L"RUNNER_OS",L"Windows") &&
           env_equals(L"RUNNER_ENVIRONMENT",L"github-hosted") &&
           env_equals(L"OPTI_NATIVE_ETW_SMOKE_AUTHORIZED",L"1");
}
struct Handle {
    HANDLE value{};
    Handle() = default;
    explicit Handle(HANDLE h):value(h){}
    Handle(const Handle&)=delete;
    Handle& operator=(const Handle&)=delete;
    ~Handle(){if(value && value!=INVALID_HANDLE_VALUE) CloseHandle(value);}
    bool valid() const { return value && value!=INVALID_HANDLE_VALUE; }
};
GUID random_guid() {
    GUID value{};
    if (CoCreateGuid(&value)!=S_OK) throw 1;
    return value;
}
std::wstring guid_text(const GUID& guid) {
    wchar_t buffer[40]{};
    if (!StringFromGUID2(guid, buffer, _countof(buffer))) throw 1;
    return buffer;
}

struct Properties {
    EVENT_TRACE_PROPERTIES p{};
    wchar_t logger[1024]{};
    wchar_t file[1024]{};
    explicit Properties(const GUID& guid, bool start) {
        p.Wnode.BufferSize=static_cast<ULONG>(sizeof(*this));
        p.Wnode.Flags=WNODE_FLAG_TRACED_GUID;
        p.Wnode.Guid=guid;
        p.LoggerNameOffset=static_cast<ULONG>(offsetof(Properties,logger));
        p.LogFileNameOffset=start ? 0 : static_cast<ULONG>(offsetof(Properties,file));
        if(start) {
            p.Wnode.ClientContext=1; // QPC, but no frame or clock inference in this test
            p.BufferSize=16;
            p.MinimumBuffers=2;
            p.MaximumBuffers=8;
            p.FlushTimer=1;
            p.LogFileMode=trace_mode;
        }
    }
};
static_assert(offsetof(Properties,p)==0);

class OwnedSession {
    const GUID id_;
    const std::wstring name_;
    TRACEHANDLE handle_{};
    bool owned_{};
    bool stop_attempted_{};
    ULONG identity_mask(const Properties& q) const {
        const bool terminated=std::wmemchr(q.logger,L'\0',_countof(q.logger))!=nullptr;
        return (guid_equal(q.p.Wnode.Guid,id_)?1u:0u) |
               (q.p.LoggerNameOffset==offsetof(Properties,logger)?2u:0u) |
               (terminated?4u:0u) | (terminated&&name_==q.logger?8u:0u) |
               (q.p.EnableFlags==0?16u:0u) | ((q.p.LogFileMode & EVENT_TRACE_REAL_TIME_MODE)!=0?32u:0u) |
               (opti::owned_marker_fixture::exact_returned_trace_mode(q.p.LogFileMode)?64u:0u);
    }
    bool identity(const Properties& q) const {
        // Seven receipt predicates, including the exact reviewed returned-mode alternatives.
        // The mask is only failure visibility.
        // Keep guid_equal(q.p.Wnode.Guid,id_) as an explicit required predicate.
        return guid_equal(q.p.Wnode.Guid,id_) && identity_mask(q)==127u;
    }
public:
    OwnedSession(const GUID& id,const wchar_t* role):id_(id),name_(L"Opti.NativeSmoke."+std::wstring(role)+L"."+guid_text(id)){}
    OwnedSession(const OwnedSession&)=delete;
    OwnedSession& operator=(const OwnedSession&)=delete;
    const GUID& id() const {return id_;}
    TRACEHANDLE control() const {return handle_;}
    const wchar_t* name() const {return name_.c_str();}
    bool owned() const {return owned_;}
    ULONG start() {
        Properties p(id_,true);
        TRACEHANDLE h{};
        // Only a positively successful StartTrace owns a handle. ERROR_ALREADY_EXISTS
        // never opens/queries/adopts/stops the colliding logger.
        const ULONG code=StartTraceW(&h,name(),&p.p);
        receipt("trace-start",code,h!=0?1u:0u,guid_equal(p.p.Wnode.Guid,id_)?1u:0u);
        if(code!=ERROR_SUCCESS || h==0) return code==ERROR_SUCCESS ? ERROR_INVALID_HANDLE : code;
        handle_=h; owned_=true;
        Properties q(id_,false);
        if(!guid_equal(p.p.Wnode.Guid,id_) || !query(q)) return ERROR_INVALID_DATA;
        receipt("trace-buffers",0,q.p.BufferSize,q.p.MaximumBuffers,q.p.NumberOfBuffers);
        if(q.p.BufferSize>64 || q.p.MaximumBuffers>64 || q.p.NumberOfBuffers>64) return ERROR_INVALID_DATA;
        return ERROR_SUCCESS;
    }
    bool query(Properties& q) const {
        if(!owned_ || stop_attempted_ || handle_==0) return false;
        // Handle-only, with exact GUID and name checked from the native receipt.
        const ULONG code=ControlTraceW(handle_,nullptr,&q.p,EVENT_TRACE_CONTROL_QUERY);
        const bool ok=code==ERROR_SUCCESS && identity(q);
        receipt("trace-query",code,code==ERROR_SUCCESS?identity_mask(q):0u,
                q.p.EventsLost,q.p.RealTimeBuffersLost,q.p.LogBuffersLost,q.p.LogFileMode,ok?1u:0u);
        return ok;
    }
    bool inspect() const {Properties q(id_,false);return query(q);}
    bool stop() {
        if(!owned_ || stop_attempted_) return false;
        Properties before(id_,false);
        const bool before_exact=query(before);
        stop_attempted_=true;
        if(!before_exact) {
            // Do not stop a possibly changed handle, even on cleanup. The disposable CI
            // runner must be discarded after an unconfirmed lifecycle.
            receipt("trace-stop-withheld",ERROR_INVALID_DATA);
            return false;
        }
        Properties after(id_,false);
        const ULONG code=ControlTraceW(handle_,nullptr,&after.p,EVENT_TRACE_CONTROL_STOP);
        owned_=false; // never retry an ambiguous native stop or switch to name
        const bool exact=code==ERROR_SUCCESS && identity(after);
        receipt("trace-stop",code,code==ERROR_SUCCESS?identity_mask(after):0u,
                after.p.EventsLost,after.p.RealTimeBuffersLost,after.p.LogBuffersLost,after.p.LogFileMode,exact?1u:0u);
        return exact && before.p.EventsLost==0 && before.p.RealTimeBuffersLost==0 && before.p.LogBuffersLost==0 &&
               after.p.EventsLost==0 && after.p.RealTimeBuffersLost==0 && after.p.LogBuffersLost==0;
    }
    ~OwnedSession() {
        if(owned_ && !stop_attempted_ && !stop()) receipt("trace-cleanup-unconfirmed",ERROR_INVALID_DATA);
    }
};

struct Child {
    Handle process,initialThread,ready,go,finish;
    DWORD pid{};
    FILETIME creation{};
    bool start(const wchar_t* mode,const GUID& provider,const GUID& nonce) {
        SECURITY_ATTRIBUTES sa{static_cast<DWORD>(sizeof(sa)),nullptr,TRUE};
        ready.value=CreateEventW(&sa,FALSE,FALSE,nullptr);
        if(!ready.valid()){receipt("child-events-failed",GetLastError(),1);return false;}
        go.value=CreateEventW(&sa,FALSE,FALSE,nullptr);
        if(!go.valid()){receipt("child-events-failed",GetLastError(),2);return false;}
        finish.value=CreateEventW(&sa,TRUE,FALSE,nullptr);
        if(!finish.valid()){receipt("child-events-failed",GetLastError(),3);return false;}
        // Explicitly pass only the three existing control events plus the wrapper's own
        // redirected output and an inert NUL stdin. No ambient handle inheritance.
        Handle child_output,child_input;
        const HANDLE output=GetStdHandle(STD_OUTPUT_HANDLE);
        if(!receipt_sink_ok() || !DuplicateHandle(GetCurrentProcess(),output,GetCurrentProcess(),&child_output.value,
            0,TRUE,DUPLICATE_SAME_ACCESS)) {receipt("child-output-failed",GetLastError());return false;}
        child_input.value=CreateFileW(L"NUL",GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,
            &sa,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
        if(!child_input.valid()) {receipt("child-input-failed",GetLastError());return false;}
        std::wstring exe(32768,L'\0');
        const DWORD size=GetModuleFileNameW(nullptr,exe.data(),static_cast<DWORD>(exe.size()));
        if(!size || size>=exe.size()) {receipt("child-exe-failed",GetLastError());return false;}
        exe.resize(size);
        auto htext=[](HANDLE h){return std::to_wstring(reinterpret_cast<uintptr_t>(h));};
        // Only our own just-launched executable, no shell, user path, arguments, or privileges.
        std::wstring cmd=L"\""+exe+L"\" "+mode+L" "+guid_text(provider)+L" "+guid_text(nonce)+
                         L" "+htext(ready.value)+L" "+htext(go.value)+L" "+htext(finish.value);
        SIZE_T bytes{};
        InitializeProcThreadAttributeList(nullptr,1,0,&bytes);
        if(!bytes) {receipt("child-attributes-size-failed",GetLastError());return false;}
        auto list=static_cast<PPROC_THREAD_ATTRIBUTE_LIST>(HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes));
        if(!list) {receipt("child-attributes-alloc-failed",ERROR_NOT_ENOUGH_MEMORY);return false;}
        if(!InitializeProcThreadAttributeList(list,1,0,&bytes)) {
            const auto code=GetLastError();HeapFree(GetProcessHeap(),0,list);receipt("child-attributes-init-failed",code);return false;
        }
        HANDLE allow[5]{ready.value,go.value,finish.value,child_output.value,child_input.value};
        STARTUPINFOEXW si{};si.StartupInfo.cb=static_cast<DWORD>(sizeof(si));si.lpAttributeList=list;
        si.StartupInfo.dwFlags=STARTF_USESTDHANDLES;
        si.StartupInfo.hStdOutput=child_output.value;si.StartupInfo.hStdError=child_output.value;
        si.StartupInfo.hStdInput=child_input.value;
        const BOOL listed=UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,allow,sizeof(allow),nullptr,nullptr);
        PROCESS_INFORMATION pi{};
        const BOOL launched=listed && CreateProcessW(exe.c_str(),cmd.data(),nullptr,nullptr,TRUE,
            EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW,nullptr,nullptr,&si.StartupInfo,&pi);
        const ULONG launch_status=launched?ERROR_SUCCESS:GetLastError();
        DeleteProcThreadAttributeList(list);HeapFree(GetProcessHeap(),0,list);
        receipt("child-launch",launch_status,listed?1u:0u,launched?1u:0u);
        if(!launched) return false;
        process.value=pi.hProcess;initialThread.value=pi.hThread;pid=pi.dwProcessId;
        FILETIME exit{},kernel{},user{};
        const bool identity=pid!=0 && GetProcessId(process.value)==pid &&
               GetProcessTimes(process.value,&creation,&exit,&kernel,&user);
        receipt("child-identity",identity?ERROR_SUCCESS:ERROR_INVALID_DATA,identity?1u:0u);
        return identity;
    }
    bool alive() const {
        FILETIME c{},e{},k{},u{};
        return process.valid() && WaitForSingleObject(process.value,0)==WAIT_TIMEOUT &&
            GetProcessId(process.value)==pid && GetProcessTimes(process.value,&c,&e,&k,&u) &&
            c.dwLowDateTime==creation.dwLowDateTime && c.dwHighDateTime==creation.dwHighDateTime;
    }
    bool wait_ready() const {
        if(!process.valid()||!ready.valid())return false;
        HANDLE handles[]{ready.value,process.value};
        const DWORD wait=WaitForMultipleObjects(2,handles,FALSE,ready_timeout);
        const ULONG error=wait==WAIT_FAILED?GetLastError():ERROR_SUCCESS;
        const bool ok=wait==WAIT_OBJECT_0 && alive();
        receipt("child-ready-wait",wait,ok?1u:0u,error);
        return ok;
    }
    int wait_exit(DWORD ms) const {
        if(!process.valid()){receipt("child-exit-no-handle",ERROR_INVALID_HANDLE);return fail;}
        const DWORD wait=WaitForSingleObject(process.value,ms);
        const ULONG error=wait==WAIT_FAILED?GetLastError():ERROR_SUCCESS;
        receipt("child-exit-wait",wait,error);
        if(wait!=WAIT_OBJECT_0)return fail;
        DWORD code{};
        const bool read=GetExitCodeProcess(process.value,&code)!=FALSE;
        receipt("child-exit",read?code:GetLastError(),read?1u:0u);
        return read?static_cast<int>(code):fail;
    }
    void request_finish() const {if(finish.valid()) SetEvent(finish.value);}
    ~Child(){request_finish();} // child has separate finite waits, no TerminateProcess or PID-based kill
};

HANDLE decode_handle(const wchar_t* arg) {
    wchar_t* end=nullptr;errno=0;
    const unsigned long long value=std::wcstoull(arg,&end,10);
    if(errno || end==arg || *end!=L'\0' || !value || value>UINTPTR_MAX) return nullptr;
    return reinterpret_cast<HANDLE>(static_cast<uintptr_t>(value));
}
bool decode_guid(const wchar_t* arg,GUID& value) {
    const std::wstring s(arg);
    const GUID empty{};
    return s.size()==38 && CLSIDFromString(s.c_str(),&value)==S_OK && !guid_equal(value,empty);
}
int marker_child(const GUID& provider,const GUID& nonce,HANDLE ready,HANDLE go,HANDLE finish) {
    REGHANDLE registration{};
    const ULONG registered=EventRegister(&provider,nullptr,nullptr,&registration);
    receipt("provider-register",registered);
    if(registered!=ERROR_SUCCESS) return is_denied(registered)?unavailable:fail;
    bool ok=SetEvent(ready)!=FALSE;
    HANDLE waits[]{finish,go};
    const DWORD first=ok?WaitForMultipleObjects(2,waits,FALSE,20000):WAIT_FAILED;
    receipt("marker-child-wait",first,ok?1u:0u);
    if(first==WAIT_OBJECT_0+1) {
        EVENT_DESCRIPTOR desc{};
        desc.Id=marker_id;desc.Level=TRACE_LEVEL_INFORMATION;desc.Keyword=marker_keyword;
        EVENT_DATA_DESCRIPTOR data{};
        EventDataDescCreate(&data,&nonce,static_cast<ULONG>(sizeof(nonce)));
        // EventEnabled is a best-effort diagnostic about this registered own provider only;
        // it does not gate the same single write or prove delivery.
        const bool event_enabled=EventEnabled(registration,&desc)!=FALSE;
        const ULONG wrote=EventWrite(registration,&desc,1,&data);
        receipt("provider-write",wrote,event_enabled?1u:0u);
        const DWORD finish_wait=wrote==ERROR_SUCCESS?WaitForSingleObject(finish,30000):WAIT_FAILED;
        receipt("marker-finish-wait",finish_wait);
        ok=wrote==ERROR_SUCCESS && finish_wait==WAIT_OBJECT_0;
    } else ok=first==WAIT_OBJECT_0; // explicit cancellation before marker
    const ULONG unregistered=EventUnregister(registration);
    receipt("provider-unregister",unregistered,ok?1u:0u);
    return unregistered==ERROR_SUCCESS && ok ? 0 : fail;
}
int sentinel_child(const GUID& session,HANDLE ready,HANDLE go,HANDLE finish) {
    // Separate process owns a separate ephemeral test logger; parent never receives its
    // control handle or stops it. No provider is enabled on this sentinel.
    OwnedSession sentinel(session,L"Sentinel");
    const ULONG started=sentinel.start();
    receipt("sentinel-start-result",started,sentinel.owned()?1u:0u);
    if(started!=ERROR_SUCCESS) return !sentinel.owned()&&is_denied(started)?unavailable:fail;
    bool ok=SetEvent(ready)!=FALSE;
    HANDLE waits[]{finish,go};
    const DWORD choice=ok?WaitForMultipleObjects(2,waits,FALSE,70000):WAIT_FAILED;
    receipt("sentinel-child-wait",choice,ok?1u:0u);
    ok=(choice==WAIT_OBJECT_0+1 || choice==WAIT_OBJECT_0) && sentinel.inspect();
    const bool stopped=sentinel.stop();
    receipt("sentinel-child-result",ok&&stopped?0u:2u,ok?1u:0u,stopped?1u:0u);
    return ok&&stopped?0:fail;
}

struct ReaderContext {
    GUID provider{},nonce{};
    DWORD pid{};
    Handle marker{CreateEventW(nullptr,TRUE,FALSE,nullptr)};
    std::atomic<bool> accepting{true};
    std::atomic<unsigned> good{},bad{},late{};
    static void bump(std::atomic<unsigned>& v) {
        unsigned n=v.load();
        while(n<16 && !v.compare_exchange_weak(n,n+1)) {}
    }
};
void WINAPI on_record(PEVENT_RECORD record) {
    auto* c=static_cast<ReaderContext*>(record->UserContext);
    if(!c || !guid_equal(record->EventHeader.ProviderId,c->provider)) return; // never inspect other payloads
    if(!c->accepting.load()) {ReaderContext::bump(c->late);return;}
    const auto& d=record->EventHeader.EventDescriptor;
    GUID marker{};
    if(record->EventHeader.ProcessId!=c->pid || d.Id!=marker_id || d.Version!=0 ||
       d.Keyword!=marker_keyword || record->UserDataLength!=sizeof(marker) || !record->UserData) {
        ReaderContext::bump(c->bad);SetEvent(c->marker.value);return;
    }
    std::memcpy(&marker,record->UserData,sizeof(marker)); // the sole ephemeral fixture GUID
    if(guid_equal(marker,c->nonce)) ReaderContext::bump(c->good);
    else ReaderContext::bump(c->bad);
    SetEvent(c->marker.value);
}
struct ProcessWork {
    TRACEHANDLE handle{};
    std::atomic<ULONG> status{ERROR_IO_PENDING};
    std::unique_ptr<ReaderContext> callback;
    EVENT_TRACE_LOGFILEW log{};
    std::wstring name;
};
DWORD WINAPI process_worker(LPVOID parameter) {
    auto* work=static_cast<ProcessWork*>(parameter);
    TRACEHANDLE handle=work->handle;
    work->status=ProcessTrace(&handle,1,nullptr,nullptr);
    return 0;
}
class Reader {
    std::unique_ptr<ProcessWork> work_;
    Handle worker_;
    bool open_{};
    bool closed_{};
public:
    bool open(OwnedSession& own,const GUID& provider,const GUID& nonce,DWORD pid) {
        if(!own.inspect()) return false;
        work_=std::make_unique<ProcessWork>();
        work_->callback=std::make_unique<ReaderContext>();
        auto& c=*work_->callback;
        if(!c.marker.valid()){receipt("reader-marker-event-failed",GetLastError());return false;}
        c.provider=provider;c.nonce=nonce;c.pid=pid;
        work_->name=own.name();
        auto& log=work_->log;
        log.LoggerName=work_->name.data();
        log.ProcessTraceMode=PROCESS_TRACE_MODE_REAL_TIME|PROCESS_TRACE_MODE_EVENT_RECORD;
        log.EventRecordCallback=on_record;
        log.Context=&c;
        const TRACEHANDLE handle=OpenTraceW(&log);
        const bool opened=handle!=INVALID_PROCESSTRACE_HANDLE && handle!=0;
        receipt("reader-open",opened?ERROR_SUCCESS:GetLastError(),opened?1u:0u);
        if(!opened) return false;
        work_->handle=handle;open_=true;
        if(!own.inspect()) {close_without_worker();return false;}
        worker_.value=CreateThread(nullptr,0,process_worker,work_.get(),0,nullptr);
        receipt("reader-thread",worker_.valid()?ERROR_SUCCESS:GetLastError(),worker_.valid()?1u:0u);
        if(!worker_.valid()){close_without_worker();return false;}
        return true;
    }
    void close_without_worker() {
        if(open_&&!closed_&&work_) {
            const ULONG r=CloseTrace(work_->handle);closed_=true;
            receipt("reader-close-no-worker",r);
        }
    }
    HANDLE marker() const {return work_->callback->marker.value;}
    void freeze() {if(work_&&work_->callback)work_->callback->accepting=false;}
    bool drain() {
        if(!open_)return false;
        receipt("reader-thread",worker_.valid()?ERROR_SUCCESS:GetLastError(),worker_.valid()?1u:0u);
        if(!worker_.valid()){close_without_worker();return false;}
        freeze();
        const DWORD first_wait=WaitForSingleObject(worker_.value,drain_timeout);
        bool normal=first_wait==WAIT_OBJECT_0;
        receipt("reader-initial-drain-wait",first_wait,normal?1u:0u);
        ULONG result=ERROR_INVALID_HANDLE;
        if(!closed_) {
            result=CloseTrace(work_->handle);closed_=true; // exact processing handle, never control handle
        }
        receipt("reader-close",result);
        const DWORD second_wait=normal?WAIT_OBJECT_0:WaitForSingleObject(worker_.value,drain_timeout);
        bool drained=normal||second_wait==WAIT_OBJECT_0;
        receipt("reader-final-drain-wait",second_wait,drained?1u:0u);
        if(!drained) {
            // No thread termination, no use-after-free: hold callback/handle storage until
            // isolated process exit. Never claim these queued native callbacks are drained.
            work_.release();
            receipt("reader-drain-unconfirmed",ERROR_TIMEOUT);
            return false;
        }
        receipt("reader-terminal",work_->status.load(),result,normal?1u:0u);
        // ClosePending is documented as accepted but not completed; an interrupted wait
        // never constitutes complete normal-drain proof. Reject even if it later returns.
        return normal && result==ERROR_SUCCESS && work_->status.load()==ERROR_SUCCESS;
    }
    bool counts(bool cancelled) const {
        if(!work_||!work_->callback)return false;
        auto& c=*work_->callback;
        const unsigned good=c.good.load(),bad=c.bad.load(),late=c.late.load();
        receipt("reader-counts",0,good,bad,late,cancelled?1u:0u);
        return good==(cancelled?0u:1u)&&bad==0&&late==0;
    }
    ~Reader() {
        if(open_&&!closed_) {
            if(worker_.valid()){freeze();const ULONG code=CloseTrace(work_->handle);closed_=true;
                receipt("reader-emergency-close",code);
                if(WaitForSingleObject(worker_.value,drain_timeout)!=WAIT_OBJECT_0) work_.release();
            }else close_without_worker();
        }
    }
};

int phase(bool cancelled) {
    receipt_phase=cancelled?"cancel":"marker";
    receipt("phase-begin");
    const GUID session=random_guid(),provider=random_guid(),nonce=random_guid();
    OwnedSession own(session,cancelled?L"Cancel":L"Marker");
    const ULONG started=own.start();
    receipt("phase-start-result",started,own.owned()?1u:0u);
    if(started!=ERROR_SUCCESS) return !own.owned()&&is_denied(started)?unavailable:fail;
    Child child; Reader reader;
    bool ok=child.start(L"--owned-marker-child",provider,nonce)&&child.wait_ready();
    ULONG enabled=ERROR_INVALID_FUNCTION;
    if(ok&&child.alive()&&own.inspect()) {
        // Only our unique modern EventRegister provider, constrained to our owned child PID.
        ULONG pid=child.pid;
        EVENT_FILTER_DESCRIPTOR filter{};
        filter.Ptr=reinterpret_cast<ULONGLONG>(&pid);filter.Size=static_cast<ULONG>(sizeof(pid));filter.Type=EVENT_FILTER_TYPE_PID;
        ENABLE_TRACE_PARAMETERS parameters{};
        parameters.Version=ENABLE_TRACE_PARAMETERS_VERSION_2;
        parameters.SourceId=own.id();parameters.EnableFilterDesc=&filter;parameters.FilterDescCount=1;
        enabled=EnableTraceEx2(own.control(),&provider,EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                                TRACE_LEVEL_INFORMATION,marker_keyword,0,2000,&parameters);
        receipt("provider-enable",enabled);
        ok=enabled==ERROR_SUCCESS;
    }else ok=false;
    const bool reader_open=ok&&child.alive()&&reader.open(own,provider,nonce,child.pid);
    receipt("phase-reader-ready",enabled,ok?1u:0u,reader_open?1u:0u);
    ok=ok&&reader_open;
    bool child_done=false;
    int child_status=fail;
    if(ok&&cancelled) {
        // Target ends before any marker. A signalled retained handle cannot become an
        // apparently active target by looking up the numeric PID again.
        reader.freeze();
        child.request_finish();
        child_status=child.wait_exit(ready_timeout);
        child_done=child_status==0;
        ok=child_done&&!child.alive();
    } else if(ok) {
        ok=child.alive()&&SetEvent(child.go.value)!=FALSE;
        if(ok) {
            HANDLE waits[]{reader.marker(),child.process.value};
            const DWORD wait=WaitForMultipleObjects(2,waits,FALSE,marker_timeout);
            ok=wait==WAIT_OBJECT_0&&child.alive();
            receipt("phase-marker-wait",wait,ok?1u:0u);
        }
        reader.freeze();
    }
    if(!ok)reader.freeze();
    const bool stopped=own.stop();
    const bool drained=reader_open&&reader.drain();
    const bool counts=reader_open&&reader.counts(cancelled);
    if(!child_done){child.request_finish();child_status=child.wait_exit(ready_timeout);child_done=child_status==0;}
    receipt("phase-result",ok&&stopped&&drained&&counts&&child_done?0u:2u,
            ok?1u:0u,stopped?1u:0u,drained?1u:0u,counts?1u:0u,child_done?1u:0u,static_cast<ULONG>(child_status));
    if(ok&&stopped&&drained&&counts&&child_done) return 0;
    if(stopped&&!reader_open&&((is_denied(enabled)&&child_done)||child_status==unavailable))return unavailable;
    return fail;
}

// Separately report only the installed, fixed DXGI PresentStart manifest schema. This path
// never calls a trace control, registers/enables a provider, opens a logger or reads event payload.
bool manifest_absent(ULONG r) {
    // These are the three absence statuses specifically documented for both TDH APIs.
    // Permission/privilege errors, generic unsupported and other failures are not absence.
    return r==ERROR_EMPTY || r==ERROR_NOT_FOUND || r==ERROR_FILE_NOT_FOUND;
}
static_assert(ERROR_FILE_NOT_FOUND==2 && ERROR_NOT_FOUND==1168 && ERROR_EMPTY==4306);
int manifest_unavailable(ULONG r) {
    if(!manifest_absent(r))return fail;
    std::printf("DXGI manifest N/A, status=%lu\n",r);
    return unavailable;
}
bool same_descriptor(const EVENT_DESCRIPTOR& a,const EVENT_DESCRIPTOR& b) {
    return a.Id==b.Id && a.Version==b.Version && a.Channel==b.Channel && a.Level==b.Level &&
           a.Opcode==b.Opcode && a.Task==b.Task && a.Keyword==b.Keyword;
}
bool print_field_name(const std::vector<uint64_t>& buffer,ULONG used,ULONG offset) {
    if(!offset || offset%alignof(wchar_t)!=0 || offset>=used) return false;
    const auto* name=reinterpret_cast<const wchar_t*>(reinterpret_cast<const unsigned char*>(buffer.data())+offset);
    const auto count=(used-offset)/sizeof(wchar_t);
    const auto* end=std::wmemchr(name,L'\0',count);
    if(!end || end==name || end-name>80)return false;
    for(auto at=name;at!=end;++at) {
        const wchar_t c=*at;
        if(!((c>=L'a'&&c<=L'z')||(c>=L'A'&&c<=L'Z')||(c>=L'0'&&c<=L'9')||c==L'_'))return false;
    }
    std::printf(" field=");
    for(auto at=name;at!=end;++at)std::putchar(static_cast<char>(*at));
    return true;
}
bool print_map_identity(const std::vector<uint64_t>& buffer,ULONG used,ULONG first_string,ULONG offset) {
    if(!offset){std::puts(" mapName=-");return true;}
    if(offset<first_string||offset%alignof(wchar_t)!=0||offset>=used)return false;
    const auto* name=reinterpret_cast<const wchar_t*>(reinterpret_cast<const unsigned char*>(buffer.data())+offset);
    const auto count=(used-offset)/sizeof(wchar_t);
    const auto* end=std::wmemchr(name,L'\0',count);
    if(!end||end==name||end-name>80)return false;
    for(auto at=name;at!=end;++at) {
        const wchar_t c=*at;
        const bool base=(c>=L'a'&&c<=L'z')||(c>=L'A'&&c<=L'Z')||(c>=L'0'&&c<=L'9')||c==L'_';
        if(!base&&(at==name||(c!=L'.'&&c!=L'-'&&c!=L':')))return false;
    }
    std::printf(" mapName=");
    for(auto at=name;at!=end;++at)std::putchar(static_cast<char>(*at));
    std::putchar('\n');
    return true; // bounded fixed-provider identifier, never map values or payload
}
int describe_dxgi_manifest_only() {
    // Existing Opti NativeDxgiProviderPlan constants; no arbitrary provider/event selection.
    GUID provider{0xca11c036,0x0102,0x4a2d,{0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
    constexpr USHORT event_id=42;
    constexpr ULONG max_bytes=1024u*1024u;
    constexpr ULONG max_properties=128;
    ULONG required{};
    ULONG code=TdhEnumerateManifestProviderEvents(&provider,nullptr,&required);
    if(manifest_absent(code))return manifest_unavailable(code);
    if(code!=ERROR_INSUFFICIENT_BUFFER || required<offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray) || required>max_bytes)
        return fail;
    const ULONG enumeration_capacity=required;
    std::vector<uint64_t> enumeration((required+sizeof(uint64_t)-1)/sizeof(uint64_t));
    auto* all=reinterpret_cast<PPROVIDER_EVENT_INFO>(enumeration.data());
    code=TdhEnumerateManifestProviderEvents(&provider,all,&required);
    if(manifest_absent(code))return manifest_unavailable(code);
    if(code!=ERROR_SUCCESS || required>enumeration_capacity || required<offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray) ||
       all->NumberOfEvents>(required-offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray))/sizeof(EVENT_DESCRIPTOR))return fail;
    unsigned matches{};
    for(ULONG i=0;i<all->NumberOfEvents;++i) {
        EVENT_DESCRIPTOR event=all->EventDescriptorsArray[i];
        if(event.Id!=event_id)continue;
        if(++matches>16)return fail;
        ULONG metadata_size{};
        code=TdhGetManifestEventInformation(&provider,&event,nullptr,&metadata_size);
        if(manifest_absent(code))return manifest_unavailable(code);
        if(code!=ERROR_INSUFFICIENT_BUFFER || metadata_size<offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray) || metadata_size>max_bytes)return fail;
        const ULONG metadata_capacity=metadata_size;
        std::vector<uint64_t> buffer((metadata_size+sizeof(uint64_t)-1)/sizeof(uint64_t));
        auto* info=reinterpret_cast<PTRACE_EVENT_INFO>(buffer.data());
        code=TdhGetManifestEventInformation(&provider,&event,info,&metadata_size);
        if(manifest_absent(code))return manifest_unavailable(code);
        if(code!=ERROR_SUCCESS || metadata_size>metadata_capacity || metadata_size<offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray) ||
           !guid_equal(info->ProviderGuid,provider) || !same_descriptor(info->EventDescriptor,event) ||
           info->DecodingSource!=DecodingSourceXMLFile || info->PropertyCount>max_properties ||
           info->TopLevelPropertyCount>info->PropertyCount ||
           info->PropertyCount>(metadata_size-offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray))/sizeof(EVENT_PROPERTY_INFO))return fail;
        // A reviewed SDK property flag proves that this schema is unsupported, not
        // that no provider exists. Emit an explicit bounded non-inference receipt
        // before any field values/names for this descriptor; mixed partial transcripts fail in the wrapper.
        for(ULONG k=0;k<info->PropertyCount;++k) {
            if(info->EventPropertyInfoArray[k].Flags&PropertyHasCustomSchema) {
                std::puts("DXGI PresentStart descriptor 42 unsupported custom schema; no metadata inference.");
                return unavailable;
            }
        }
        std::printf("DXGI manifest event=%u version=%u channel=%u level=%u opcode=%u task=%u keyword=0x%llx properties=%lu topLevel=%lu templateFlags=%lu\n",
            static_cast<unsigned>(event.Id), static_cast<unsigned>(event.Version), static_cast<unsigned>(event.Channel),
            static_cast<unsigned>(event.Level), static_cast<unsigned>(event.Opcode), static_cast<unsigned>(event.Task),
            static_cast<unsigned long long>(event.Keyword),info->PropertyCount,info->TopLevelPropertyCount,static_cast<ULONG>(info->Flags));
        for(ULONG k=0;k<info->PropertyCount;++k) {
            const auto& property=info->EventPropertyInfoArray[k];
            if(!print_field_name(buffer,metadata_size,property.NameOffset))return fail;
            if(property.Flags&PropertyStruct) {
                const ULONG first=property.structType.StructStartIndex,n=property.structType.NumOfStructMembers;
                if(first>info->PropertyCount || n>info->PropertyCount-first)return fail;
                std::printf(" flags=%lu structStart=%lu members=%lu\n",static_cast<ULONG>(property.Flags),first,n);
            } else {
                std::printf(" flags=%lu inputType=%u outputType=%u countOrIndex=%u lengthOrIndex=%u mapPresent=%u",
                    static_cast<ULONG>(property.Flags),static_cast<unsigned>(property.nonStructType.InType),
                    static_cast<unsigned>(property.nonStructType.OutType),static_cast<unsigned>(property.count),
                    static_cast<unsigned>(property.length),property.nonStructType.MapNameOffset?1u:0u);
                const auto first_string=static_cast<ULONG>(offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray)+
                    info->PropertyCount*sizeof(EVENT_PROPERTY_INFO));
                if(!print_map_identity(buffer,metadata_size,first_string,property.nonStructType.MapNameOffset))return fail;
            }
        }
    }
    if(!matches){std::puts("DXGI PresentStart descriptor 42 N/A");return unavailable;}
    std::puts("DXGI manifest metadata only; no provider activation, payload, stream/clock/sequence, coverage or frame evidence.");
    return 0;
}

int run_smoke() {
    receipt_phase="sentinel";
    receipt("run-begin");
    Child sentinel;
    const bool launched=sentinel.start(L"--owned-sentinel-child",random_guid(),random_guid());
    if(!launched)return fail;
    if(!sentinel.wait_ready()) {
        sentinel.request_finish();
        return sentinel.wait_exit(ready_timeout)==unavailable?unavailable:fail;
    }
    const int first=phase(false);
    const int second=first==0?phase(true):first;
    receipt_phase="sentinel";
    receipt("primary-exits",static_cast<ULONG>(first),static_cast<ULONG>(second));
    // Sentinel runs in its own child process, queries its own logger after primary
    // sessions stop and closes exclusively its own handle. No external logger lookup.
    const bool checked=sentinel.alive()&&SetEvent(sentinel.go.value)!=FALSE;
    if(!checked)sentinel.request_finish();
    const int survived=sentinel.wait_exit(ready_timeout);
    receipt("sentinel-result",static_cast<ULONG>(survived),checked?1u:0u);
    if(!checked||survived!=0)return fail;
    if(first==unavailable||second==unavailable)return unavailable;
    if(first!=0||second!=0)return fail;
    receipt("owned-fixture-pass");
    return 0;
}
} // namespace

int wmain(int argc,wchar_t** argv) {
    if(!authorized_runner())return unavailable;
    if(!receipt_sink_ok())return fail;
    try {
        if(argc==2&&std::wcscmp(argv[1],L"--owned-session-smoke")==0){
            const int code=run_smoke();receipt_phase="main";receipt("run-result",static_cast<ULONG>(code));return code;
        }
        if(argc==2&&std::wcscmp(argv[1],L"--dxgi-manifest-only")==0)return describe_dxgi_manifest_only();
        const bool marker_mode=argc>=2&&std::wcscmp(argv[1],L"--owned-marker-child")==0;
        const bool sentinel_mode=argc>=2&&std::wcscmp(argv[1],L"--owned-sentinel-child")==0;
        if(marker_mode){receipt_role="marker-child";receipt_phase="child";}
        if(sentinel_mode){receipt_role="sentinel-child";receipt_phase="sentinel";}
        if(argc!=7||(!marker_mode&&!sentinel_mode)){receipt("child-args-invalid",ERROR_INVALID_PARAMETER,1);return fail;}
        GUID provider{},nonce{};
        if(!decode_guid(argv[2],provider)||!decode_guid(argv[3],nonce)){receipt("child-args-invalid",ERROR_INVALID_DATA,2);return fail;}
        HANDLE ready=decode_handle(argv[4]),go=decode_handle(argv[5]),finish=decode_handle(argv[6]);
        if(!ready||!go||!finish||ready==go||go==finish||ready==finish){receipt("child-args-invalid",ERROR_INVALID_HANDLE,3);return fail;}
        if(marker_mode){
            const int code=marker_child(provider,nonce,ready,go,finish);receipt("child-result",static_cast<ULONG>(code));return code;
        }
        if(sentinel_mode){
            const int code=sentinel_child(provider,ready,go,finish);receipt("child-result",static_cast<ULONG>(code));return code;
        }
        return fail;
    } catch(...) {
        receipt("exception-failure",ERROR_INVALID_DATA);
        if(std::strcmp(receipt_role,"controller")==0){receipt_phase="main";receipt("run-result",fail);}
        return fail;
    }
}
