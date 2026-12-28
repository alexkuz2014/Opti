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

namespace {
constexpr int fail = 2, unavailable = 77;
constexpr DWORD ready_timeout = 8000, marker_timeout = 8000, drain_timeout = 6000;
constexpr ULONG trace_mode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING;
constexpr USHORT marker_id = 1;
constexpr ULONGLONG marker_keyword = 1;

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
    bool identity(const Properties& q) const {
        return guid_equal(q.p.Wnode.Guid,id_) &&
               q.p.LoggerNameOffset==offsetof(Properties,logger) &&
               std::wmemchr(q.logger,L'\0',_countof(q.logger))!=nullptr &&
               name_==q.logger && q.p.EnableFlags==0 &&
               (q.p.LogFileMode & EVENT_TRACE_REAL_TIME_MODE)!=0 &&
               (q.p.LogFileMode & ~trace_mode)==0;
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
        if(code!=ERROR_SUCCESS || h==0) {
            std::printf("StartTrace status=%lu; no owned handle\n",code);
            return code==ERROR_SUCCESS ? ERROR_INVALID_HANDLE : code;
        }
        handle_=h; owned_=true;
        Properties q(id_,false);
        if(!guid_equal(p.p.Wnode.Guid,id_) || !query(q)) return ERROR_INVALID_DATA;
        if(q.p.BufferSize>64 || q.p.MaximumBuffers>64 || q.p.NumberOfBuffers>64) return ERROR_INVALID_DATA;
        return ERROR_SUCCESS;
    }
    bool query(Properties& q) const {
        if(!owned_ || stop_attempted_ || handle_==0) return false;
        // Handle-only, with exact GUID and name checked from the native receipt.
        const ULONG code=ControlTraceW(handle_,nullptr,&q.p,EVENT_TRACE_CONTROL_QUERY);
        const bool ok=code==ERROR_SUCCESS && identity(q);
        std::printf("Query status=%lu exact=%d; eventLoss=%lu realTimeLoss=%lu logLoss=%lu\n",
                    code,ok?1:0,q.p.EventsLost,q.p.RealTimeBuffersLost,q.p.LogBuffersLost);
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
            std::puts("Stop withheld: exact own query unconfirmed");
            return false;
        }
        Properties after(id_,false);
        const ULONG code=ControlTraceW(handle_,nullptr,&after.p,EVENT_TRACE_CONTROL_STOP);
        owned_=false; // never retry an ambiguous native stop or switch to name
        const bool exact=code==ERROR_SUCCESS && identity(after);
        std::printf("Stop status=%lu exact=%d; eventLoss=%lu realTimeLoss=%lu logLoss=%lu\n",
                    code,exact?1:0,after.p.EventsLost,after.p.RealTimeBuffersLost,after.p.LogBuffersLost);
        return exact && before.p.EventsLost==0 && before.p.RealTimeBuffersLost==0 && before.p.LogBuffersLost==0 &&
               after.p.EventsLost==0 && after.p.RealTimeBuffersLost==0 && after.p.LogBuffersLost==0;
    }
    ~OwnedSession() {
        if(owned_ && !stop_attempted_ && !stop()) std::puts("Cleanup unconfirmed; disposable runner required");
    }
};

struct Child {
    Handle process,initialThread,ready,go,finish;
    DWORD pid{};
    FILETIME creation{};
    bool start(const wchar_t* mode,const GUID& provider,const GUID& nonce) {
        SECURITY_ATTRIBUTES sa{static_cast<DWORD>(sizeof(sa)),nullptr,TRUE};
        ready.value=CreateEventW(&sa,FALSE,FALSE,nullptr);
        go.value=CreateEventW(&sa,FALSE,FALSE,nullptr);
        finish.value=CreateEventW(&sa,TRUE,FALSE,nullptr);
        if(!ready.valid() || !go.valid() || !finish.valid()) return false;
        std::wstring exe(32768,L'\0');
        const DWORD size=GetModuleFileNameW(nullptr,exe.data(),static_cast<DWORD>(exe.size()));
        if(!size || size>=exe.size()) return false;
        exe.resize(size);
        auto htext=[](HANDLE h){return std::to_wstring(reinterpret_cast<uintptr_t>(h));};
        // Only our own just-launched executable, no shell, user path, arguments, or privileges.
        std::wstring cmd=L"\""+exe+L"\" "+mode+L" "+guid_text(provider)+L" "+guid_text(nonce)+
                         L" "+htext(ready.value)+L" "+htext(go.value)+L" "+htext(finish.value);
        SIZE_T bytes{};
        InitializeProcThreadAttributeList(nullptr,1,0,&bytes);
        if(!bytes) return false;
        auto list=static_cast<PPROC_THREAD_ATTRIBUTE_LIST>(HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes));
        if(!list) return false;
        if(!InitializeProcThreadAttributeList(list,1,0,&bytes)) {HeapFree(GetProcessHeap(),0,list);return false;}
        HANDLE allow[3]{ready.value,go.value,finish.value};
        STARTUPINFOEXW si{};si.StartupInfo.cb=static_cast<DWORD>(sizeof(si));si.lpAttributeList=list;
        const BOOL listed=UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,allow,sizeof(allow),nullptr,nullptr);
        PROCESS_INFORMATION pi{};
        const BOOL launched=listed && CreateProcessW(exe.c_str(),cmd.data(),nullptr,nullptr,TRUE,
            EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW,nullptr,nullptr,&si.StartupInfo,&pi);
        DeleteProcThreadAttributeList(list);HeapFree(GetProcessHeap(),0,list);
        if(!launched) return false;
        process.value=pi.hProcess;initialThread.value=pi.hThread;pid=pi.dwProcessId;
        FILETIME exit{},kernel{},user{};
        return pid!=0 && GetProcessId(process.value)==pid &&
               GetProcessTimes(process.value,&creation,&exit,&kernel,&user);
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
        return WaitForMultipleObjects(2,handles,FALSE,ready_timeout)==WAIT_OBJECT_0 && alive();
    }
    int wait_exit(DWORD ms) const {
        if(!process.valid() || WaitForSingleObject(process.value,ms)!=WAIT_OBJECT_0) return fail;
        DWORD code{};
        return GetExitCodeProcess(process.value,&code)?static_cast<int>(code):fail;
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
    if(registered!=ERROR_SUCCESS) return is_denied(registered)?unavailable:fail;
    bool ok=SetEvent(ready)!=FALSE;
    HANDLE waits[]{finish,go};
    const DWORD first=ok?WaitForMultipleObjects(2,waits,FALSE,20000):WAIT_FAILED;
    if(first==WAIT_OBJECT_0+1) {
        EVENT_DESCRIPTOR desc{};
        desc.Id=marker_id;desc.Level=TRACE_LEVEL_INFORMATION;desc.Keyword=marker_keyword;
        EVENT_DATA_DESCRIPTOR data{};
        EventDataDescCreate(&data,&nonce,static_cast<ULONG>(sizeof(nonce)));
        ok=EventWrite(registration,&desc,1,&data)==ERROR_SUCCESS &&
           WaitForSingleObject(finish,30000)==WAIT_OBJECT_0;
    } else ok=first==WAIT_OBJECT_0; // explicit cancellation before marker
    return EventUnregister(registration)==ERROR_SUCCESS && ok ? 0 : fail;
}
int sentinel_child(const GUID& session,HANDLE ready,HANDLE go,HANDLE finish) {
    // Separate process owns a separate ephemeral test logger; parent never receives its
    // control handle or stops it. No provider is enabled on this sentinel.
    OwnedSession sentinel(session,L"Sentinel");
    const ULONG started=sentinel.start();
    if(started!=ERROR_SUCCESS) return !sentinel.owned()&&is_denied(started)?unavailable:fail;
    bool ok=SetEvent(ready)!=FALSE;
    HANDLE waits[]{finish,go};
    const DWORD choice=ok?WaitForMultipleObjects(2,waits,FALSE,70000):WAIT_FAILED;
    ok=(choice==WAIT_OBJECT_0+1 || choice==WAIT_OBJECT_0) && sentinel.inspect();
    const bool stopped=sentinel.stop();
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
        if(!c.marker.valid())return false;
        c.provider=provider;c.nonce=nonce;c.pid=pid;
        work_->name=own.name();
        auto& log=work_->log;
        log.LoggerName=work_->name.data();
        log.ProcessTraceMode=PROCESS_TRACE_MODE_REAL_TIME|PROCESS_TRACE_MODE_EVENT_RECORD;
        log.EventRecordCallback=on_record;
        log.Context=&c;
        const TRACEHANDLE handle=OpenTraceW(&log);
        if(handle==INVALID_PROCESSTRACE_HANDLE || handle==0) return false;
        work_->handle=handle;open_=true;
        if(!own.inspect()) {close_without_worker();return false;}
        worker_.value=CreateThread(nullptr,0,process_worker,work_.get(),0,nullptr);
        if(!worker_.valid()){close_without_worker();return false;}
        return true;
    }
    void close_without_worker() {
        if(open_&&!closed_&&work_) {
            const ULONG r=CloseTrace(work_->handle);closed_=true;
            std::printf("Close without worker status=%lu\n",r);
        }
    }
    HANDLE marker() const {return work_->callback->marker.value;}
    void freeze() {if(work_&&work_->callback)work_->callback->accepting=false;}
    bool drain() {
        if(!open_)return false;
        if(!worker_.valid()){close_without_worker();return false;}
        freeze();
        bool normal=WaitForSingleObject(worker_.value,drain_timeout)==WAIT_OBJECT_0;
        ULONG result=ERROR_INVALID_HANDLE;
        if(!closed_) {
            result=CloseTrace(work_->handle);closed_=true; // exact processing handle, never control handle
        }
        bool drained=normal||WaitForSingleObject(worker_.value,drain_timeout)==WAIT_OBJECT_0;
        if(!drained) {
            // No thread termination, no use-after-free: hold callback/handle storage until
            // isolated process exit. Never claim these queued native callbacks are drained.
            work_.release();
            std::puts("Processing drain timeout; lifecycle incomplete");
            return false;
        }
        std::printf("Processing status=%lu close status=%lu; normal drain=%d\n",
                    work_->status.load(),result,normal?1:0);
        // ClosePending is documented as accepted but not completed; an interrupted wait
        // never constitutes complete normal-drain proof. Reject even if it later returns.
        return normal && result==ERROR_SUCCESS && work_->status.load()==ERROR_SUCCESS;
    }
    bool counts(bool cancelled) const {
        if(!work_||!work_->callback)return false;
        auto& c=*work_->callback;
        const unsigned good=c.good.load(),bad=c.bad.load(),late=c.late.load();
        std::printf("Fixture marker count=%u invalid=%u late=%u\n",good,bad,late);
        return good==(cancelled?0u:1u)&&bad==0&&late==0;
    }
    ~Reader() {
        if(open_&&!closed_) {
            if(worker_.valid()){freeze();const ULONG code=CloseTrace(work_->handle);closed_=true;
                std::printf("Emergency processing close status=%lu\n",code);
                if(WaitForSingleObject(worker_.value,drain_timeout)!=WAIT_OBJECT_0) work_.release();
            }else close_without_worker();
        }
    }
};

int phase(bool cancelled) {
    const GUID session=random_guid(),provider=random_guid(),nonce=random_guid();
    OwnedSession own(session,cancelled?L"Cancel":L"Marker");
    const ULONG started=own.start();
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
        std::printf("Enable own provider status=%lu\n",enabled);
        ok=enabled==ERROR_SUCCESS;
    }else ok=false;
    const bool reader_open=ok&&child.alive()&&reader.open(own,provider,nonce,child.pid);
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
            ok=WaitForMultipleObjects(2,waits,FALSE,marker_timeout)==WAIT_OBJECT_0&&child.alive();
        }
        reader.freeze();
    }
    if(!ok)reader.freeze();
    const bool stopped=own.stop();
    const bool drained=reader_open&&reader.drain();
    const bool counts=reader_open&&reader.counts(cancelled);
    if(!child_done){child.request_finish();child_status=child.wait_exit(ready_timeout);child_done=child_status==0;}
    if(ok&&stopped&&drained&&counts&&child_done) return 0;
    if(stopped&&!reader_open&&((is_denied(enabled)&&child_done)||child_status==unavailable))return unavailable;
    return fail;
}

// Separately report only the installed, fixed DXGI PresentStart manifest schema. This path
// never calls a trace control, registers/enables a provider, opens a logger or reads event payload.
bool manifest_absent(ULONG r) {
    return r==ERROR_EMPTY || r==ERROR_NOT_FOUND || r==ERROR_FILE_NOT_FOUND || is_denied(r);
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
int describe_dxgi_manifest_only() {
    // Existing Opti NativeDxgiProviderPlan constants; no arbitrary provider/event selection.
    GUID provider{0xca11c036,0x0102,0x4a2d,{0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
    constexpr USHORT event_id=42;
    constexpr ULONG max_bytes=1024u*1024u;
    constexpr ULONG max_properties=128;
    ULONG required{};
    ULONG code=TdhEnumerateManifestProviderEvents(&provider,nullptr,&required);
    if(manifest_absent(code)){std::printf("DXGI manifest N/A, status=%lu\n",code);return unavailable;}
    if(code!=ERROR_INSUFFICIENT_BUFFER || required<offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray) || required>max_bytes)
        return fail;
    const ULONG enumeration_capacity=required;
    std::vector<uint64_t> enumeration((required+sizeof(uint64_t)-1)/sizeof(uint64_t));
    auto* all=reinterpret_cast<PPROVIDER_EVENT_INFO>(enumeration.data());
    code=TdhEnumerateManifestProviderEvents(&provider,all,&required);
    if(manifest_absent(code))return unavailable;
    if(code!=ERROR_SUCCESS || required>enumeration_capacity || required<offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray) ||
       all->NumberOfEvents>(required-offsetof(PROVIDER_EVENT_INFO,EventDescriptorsArray))/sizeof(EVENT_DESCRIPTOR))return fail;
    unsigned matches{};
    for(ULONG i=0;i<all->NumberOfEvents;++i) {
        EVENT_DESCRIPTOR event=all->EventDescriptorsArray[i];
        if(event.Id!=event_id)continue;
        if(++matches>16)return fail;
        ULONG metadata_size{};
        code=TdhGetManifestEventInformation(&provider,&event,nullptr,&metadata_size);
        if(manifest_absent(code))return unavailable;
        if(code!=ERROR_INSUFFICIENT_BUFFER || metadata_size<offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray) || metadata_size>max_bytes)return fail;
        const ULONG metadata_capacity=metadata_size;
        std::vector<uint64_t> buffer((metadata_size+sizeof(uint64_t)-1)/sizeof(uint64_t));
        auto* info=reinterpret_cast<PTRACE_EVENT_INFO>(buffer.data());
        code=TdhGetManifestEventInformation(&provider,&event,info,&metadata_size);
        if(manifest_absent(code))return unavailable;
        if(code!=ERROR_SUCCESS || metadata_size>metadata_capacity || metadata_size<offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray) ||
           !guid_equal(info->ProviderGuid,provider) || !same_descriptor(info->EventDescriptor,event) ||
           info->DecodingSource!=DecodingSourceXMLFile || info->PropertyCount>max_properties ||
           info->TopLevelPropertyCount>info->PropertyCount ||
           info->PropertyCount>(metadata_size-offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray))/sizeof(EVENT_PROPERTY_INFO))return fail;
        std::printf("DXGI manifest event=%u version=%u channel=%u level=%u opcode=%u task=%u keyword=0x%llx properties=%lu topLevel=%lu\n",
            static_cast<unsigned>(event.Id), static_cast<unsigned>(event.Version), static_cast<unsigned>(event.Channel),
            static_cast<unsigned>(event.Level), static_cast<unsigned>(event.Opcode), static_cast<unsigned>(event.Task),
            static_cast<unsigned long long>(event.Keyword),info->PropertyCount,info->TopLevelPropertyCount);
        for(ULONG k=0;k<info->PropertyCount;++k) {
            const auto& property=info->EventPropertyInfoArray[k];
            if(!print_field_name(buffer,metadata_size,property.NameOffset))return fail;
            if(property.Flags&PropertyHasCustomSchema) {
                std::printf(" flags=%lu unsupported custom schema; no metadata inference\n",static_cast<ULONG>(property.Flags));
                return unavailable;
            }
            if(property.Flags&PropertyStruct) {
                const ULONG first=property.structType.StructStartIndex,n=property.structType.NumOfStructMembers;
                if(first>info->PropertyCount || n>info->PropertyCount-first)return fail;
                std::printf(" flags=%lu structStart=%lu members=%lu\n",static_cast<ULONG>(property.Flags),first,n);
            } else {
                std::printf(" flags=%lu inputType=%u outputType=%u\n",static_cast<ULONG>(property.Flags),
                    static_cast<unsigned>(property.nonStructType.InType),static_cast<unsigned>(property.nonStructType.OutType));
            }
        }
    }
    if(!matches){std::puts("DXGI PresentStart descriptor 42 N/A");return unavailable;}
    std::puts("DXGI manifest metadata only; no provider activation, payload, stream/clock/sequence, coverage or frame evidence.");
    return 0;
}

int run_smoke() {
    Child sentinel;
    const bool launched=sentinel.start(L"--owned-sentinel-child",random_guid(),random_guid());
    if(!launched)return fail;
    if(!sentinel.wait_ready()) {
        sentinel.request_finish();
        return sentinel.wait_exit(ready_timeout)==unavailable?unavailable:fail;
    }
    const int first=phase(false);
    const int second=first==0?phase(true):first;
    // Sentinel runs in its own child process, queries its own logger after primary
    // sessions stop and closes exclusively its own handle. No external logger lookup.
    const bool checked=sentinel.alive()&&SetEvent(sentinel.go.value)!=FALSE;
    if(!checked)sentinel.request_finish();
    const int survived=sentinel.wait_exit(ready_timeout);
    std::printf("Separate test-owned process query after primary stop and its own cleanup: %s\n",
                checked&&survived==0?"confirmed":"unconfirmed");
    if(!checked||survived!=0)return fail;
    if(first==unavailable||second==unavailable)return unavailable;
    if(first!=0||second!=0)return fail;
    std::puts("PASS: isolated custom marker and cancelled/retired target lifecycle only; no native frame or production capability proof.");
    return 0;
}
} // namespace

int wmain(int argc,wchar_t** argv) {
    if(!authorized_runner()){std::puts("N/A: explicitly authorized Windows CI runner required");return unavailable;}
    try {
        if(argc==2&&std::wcscmp(argv[1],L"--owned-session-smoke")==0)return run_smoke();
        if(argc==2&&std::wcscmp(argv[1],L"--dxgi-manifest-only")==0)return describe_dxgi_manifest_only();
        if(argc!=7)return fail;
        GUID provider{},nonce{};
        if(!decode_guid(argv[2],provider)||!decode_guid(argv[3],nonce))return fail;
        HANDLE ready=decode_handle(argv[4]),go=decode_handle(argv[5]),finish=decode_handle(argv[6]);
        if(!ready||!go||!finish||ready==go||go==finish||ready==finish)return fail;
        if(std::wcscmp(argv[1],L"--owned-marker-child")==0)return marker_child(provider,nonce,ready,go,finish);
        if(std::wcscmp(argv[1],L"--owned-sentinel-child")==0)return sentinel_child(provider,ready,go,finish);
        return fail;
    } catch(...) {
        std::puts("Native smoke failed; discard isolated runner if cleanup is unconfirmed.");
        return fail;
    }
}
