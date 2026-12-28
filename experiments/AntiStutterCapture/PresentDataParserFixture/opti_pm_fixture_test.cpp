// Real linked-parser fixture test for isolated Windows only. It never creates or
// enables ETW/session providers. Synthetic exact-width payloads use independently
// read installed Start and Stop schemas, and a held test-owned inert child.
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <evntcons.h>
#include <tdh.h>
#include <memory>
#include <array>
#include <vector>
#include <string>
#include <string_view>
#include <cstdio>
#include <cwchar>
#include <cstddef>
#include <cstring>
#include <cerrno>
#include <cstdlib>
#include <cstdint>
#include "opti_pm_fixture.h"

namespace {
constexpr GUID provider{0xca11c036,0x0102,0x4a2d,{0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
constexpr EVENT_DESCRIPTOR start_desc{42,0,0x10,0,1,9,0x8000000000000002ull};
constexpr EVENT_DESCRIPTOR stop_desc {43,0,0x10,0,2,9,0x8000000000000002ull};
struct H { HANDLE v{}; ~H(){if(v)CloseHandle(v);} H()=default;H(const H&)=delete;H&operator=(const H&)=delete; };
struct Child {
    H process,thread,stop;
    bool active=false;
    ~Child(){if(active){SetEvent(stop.v);WaitForSingleObject(process.v,5000);}}
    bool start(){
        std::vector<wchar_t> path(32768);DWORD n=GetModuleFileNameW(nullptr,path.data(),static_cast<DWORD>(path.size()));
        if(n==0||n>=path.size())return false;
        SECURITY_ATTRIBUTES sa{sizeof(sa),nullptr,TRUE};stop.v=CreateEventW(&sa,TRUE,FALSE,nullptr);if(!stop.v)return false;
        SIZE_T bytes=0;InitializeProcThreadAttributeList(nullptr,1,0,&bytes);if(bytes==0||bytes>65536)return false;
        std::vector<uint64_t> attrs((bytes+7)/8);auto* list=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attrs.data());
        if(!InitializeProcThreadAttributeList(list,1,0,&bytes))return false;
        struct Guard{LPPROC_THREAD_ATTRIBUTE_LIST p;~Guard(){DeleteProcThreadAttributeList(p);}} guard{list};
        if(!UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,&stop.v,sizeof(stop.v),nullptr,nullptr))return false;
        STARTUPINFOEXW si{};si.StartupInfo.cb=sizeof(si);si.lpAttributeList=list;PROCESS_INFORMATION pi{};
        std::wstring cmd=L"\""+std::wstring(path.data(),n)+L"\" --park-own-child "+std::to_wstring(reinterpret_cast<uintptr_t>(stop.v));
        if(!CreateProcessW(path.data(),cmd.data(),nullptr,nullptr,TRUE,EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW,nullptr,nullptr,&si.StartupInfo,&pi))return false;
        process.v=pi.hProcess;thread.v=pi.hThread;active=true;return true;
    }
    bool finish(){if(!active)return false; if(!SetEvent(stop.v))return false; if(WaitForSingleObject(process.v,5000)!=WAIT_OBJECT_0)return false;
        active=false;DWORD code=1;return GetExitCodeProcess(process.v,&code)&&code==0;}
};
int park(const wchar_t* text){
    wchar_t* end=nullptr;errno=0;const auto raw=std::wcstoull(text,&end,10);
    if(errno||!raw||!end||*end||raw==UINT64_MAX)return 2;
    HANDLE h=reinterpret_cast<HANDLE>(static_cast<uintptr_t>(raw));DWORD status=WaitForSingleObject(h,30000);CloseHandle(h);
    return status==WAIT_OBJECT_0?0:3;
}
struct Layout {unsigned offset[4]{},total{},mask{};};
constexpr const wchar_t* fields[]={L"pIDXGISwapChain",L"Flags",L"SyncInterval",L"Result"};
bool layout(bool start,Layout& out){
    auto g=provider;auto d=start?start_desc:stop_desc;ULONG need=0;
    if(TdhGetManifestEventInformation(&g,&d,nullptr,&need)!=ERROR_INSUFFICIENT_BUFFER||need<sizeof(TRACE_EVENT_INFO)||need>131072)return false;
    std::vector<uint64_t> buf((need+7)/8);auto* info=reinterpret_cast<PTRACE_EVENT_INFO>(buf.data());ULONG actual=need;
    if(TdhGetManifestEventInformation(&g,&d,info,&actual)!=ERROR_SUCCESS||actual>need)return false;
    unsigned n=start?3:1;size_t min=offsetof(TRACE_EVENT_INFO,EventPropertyInfoArray)+n*sizeof(EVENT_PROPERTY_INFO);
    if(actual<min||info->TopLevelPropertyCount!=n||info->PropertyCount!=n)return false;
    Layout a{};const auto* bytes=reinterpret_cast<const uint8_t*>(info);
    for(unsigned i=0;i<n;++i){
        ULONG at=info->EventPropertyInfoArray[i].NameOffset;
        if(at<min||at>=actual||at%2)return false;
        unsigned field=4;
        for(unsigned j=0;j<4;++j){
            size_t len=std::wcslen(fields[j]);if((len+1)*sizeof(wchar_t)>actual-at)continue;
            if(std::memcmp(bytes+at,fields[j],(len+1)*sizeof(wchar_t))==0){field=j;break;}
        }
        if(field>=4||(a.mask&(1u<<field))||(start?field==3:field!=3))return false;
        a.offset[field]=a.total;a.total+=field==0?8:4;a.mask|=1u<<field;
    }
    if(a.mask!=(start?7u:8u)||a.total!=(start?16u:4u))return false;
    out=a;return true;
}
uint64_t creation(FILETIME t){return (uint64_t(t.dwHighDateTime)<<32)|t.dwLowDateTime;}
struct Fixture {OpmFixture* value{};~Fixture(){opti_pm_fixture_destroy(value);}};
uint32_t emit(OpmFixture* fixture,const OpmConfig& c,const Layout& a,bool start,uint64_t qpc,uint64_t swap=0x1234,uint32_t pid=0){
    // Test values only. No raw target data, pointer dereference, or provider call.
    std::array<BYTE,16> payload{};
    if(start){uint32_t flags=0,sync=1;std::memcpy(payload.data()+a.offset[0],&swap,8);
        std::memcpy(payload.data()+a.offset[1],&flags,4);std::memcpy(payload.data()+a.offset[2],&sync,4);}
    EVENT_RECORD r{};r.EventHeader.Size=sizeof(EVENT_HEADER);r.EventHeader.Flags=EVENT_HEADER_FLAG_64_BIT_HEADER;
    r.EventHeader.ProviderId=provider;r.EventHeader.EventDescriptor=start?start_desc:stop_desc;
    r.EventHeader.ProcessId=pid?pid:c.target_pid;r.EventHeader.ThreadId=123;r.EventHeader.TimeStamp.QuadPart=qpc;
    r.UserDataLength=static_cast<USHORT>(a.total);r.UserData=payload.data();return opti_pm_fixture_ingest(fixture,&r);
}
OpmTerminal terminal(const OpmConfig& c){
    OpmTerminal t{};t.size=sizeof(t);t.abi=OPM_ABI_VERSION;t.source_kind=c.source_kind;t.target_pid=c.target_pid;
    t.owner_token_hi=c.owner_token_hi;t.owner_token_lo=c.owner_token_lo;t.target_creation_filetime=c.target_creation_filetime;
    t.qpc_frequency=c.qpc_frequency;t.qpc_first=c.qpc_first;t.qpc_measure_start=c.qpc_measure_start;t.qpc_last=c.qpc_last;
    t.receipt_flags=OPM_RECEIPT_SYNTHETIC_FINISHED;t.expected_start_count=6;t.expected_stop_count=6;t.expected_measure_pairs=4;
    t.query_status=t.stop_status=t.close_status=t.consumer_status=OPM_UNKNOWN_U32;
    t.provider_events_lost=t.log_buffers_lost=t.realtime_buffers_lost=t.callback_drops=t.normalization_drops=OPM_UNKNOWN_U32;
    return t;
}
bool fill(OpmFixture* f,const OpmConfig& c,const Layout& a,const Layout& b){
    const uint64_t delta=c.qpc_frequency/1000;
    for(unsigned i=0;i<6;++i){const auto q=i<2?c.qpc_first+(i+1)*2*delta:c.qpc_measure_start+(i-1)*2*delta;
        if(emit(f,c,a,true,q)!=OPM_OK||emit(f,c,b,false,q+delta)!=OPM_OK)return false;}
    return true;
}
} // namespace
int wmain(int argc,wchar_t** argv){
    if(argc==3&&std::wstring_view(argv[1])==L"--park-own-child")return park(argv[2]);
    if(argc!=1)return 2;
    OpmConfig wrong{};OpmFixture* out=nullptr;
    if(opti_pm_fixture_begin(&wrong,&out)!=OPM_INVALID||out)return 10;
    Layout a,b;if(!layout(true,a)||!layout(false,b)){std::puts("UNVERIFIED: installed start/stop metadata absent or shape mismatch");return 77;}
    Child child;if(!child.start())return 11;
    FILETIME c0{},e{},k{},u{};LARGE_INTEGER freq{},tick{};
    if(!GetProcessTimes(child.process.v,&c0,&e,&k,&u)||!QueryPerformanceFrequency(&freq)||!QueryPerformanceCounter(&tick)||freq.QuadPart<1000)return 12;
    OpmConfig c{sizeof(c),OPM_ABI_VERSION,OPM_SYNTHETIC_NO_ETW,GetProcessId(child.process.v),1,2,
        reinterpret_cast<uintptr_t>(child.process.v),creation(c0),uint64_t(freq.QuadPart),uint64_t(tick.QuadPart),
        uint64_t(tick.QuadPart)+uint64_t(freq.QuadPart)/2,uint64_t(tick.QuadPart)+uint64_t(freq.QuadPart)*2};
    auto owned=c;owned.source_kind=OPM_OWNED_WARP_RECEIPT;
    if(opti_pm_fixture_begin(&owned,&out)!=OPM_GATE_CLOSED||out)return 13;
    auto stale=c;++stale.target_creation_filetime;
    if(opti_pm_fixture_begin(&stale,&out)!=OPM_TARGET_REJECTED||out)return 14;
    {
        Fixture f;auto status=opti_pm_fixture_begin(&c,&f.value);
        if(status==OPM_SCHEMA_UNAVAILABLE||status==OPM_SCHEMA_REJECTED){std::puts("UNVERIFIED: exact installed Start/Stop parser schema");return 77;}
        if(status!=OPM_OK||!fill(f.value,c,a,b))return 15;
        auto t=terminal(c);OpmSummary s{};
        if(opti_pm_fixture_finish(f.value,&t,&s)!=OPM_MATCHED_UNQUALIFIED||s.matched_measure_pairs!=4||
           s.matched_warmup_pairs+s.intentional_startup_omissions!=2||s.native_capture_authenticated||s.displayed_fps_evidence||
           s.rendered_fps_evidence||s.can_authorize_action||s.parser_overflows||s.status!=OPM_MATCHED_UNQUALIFIED)return 16;
    }
    // Post-fix defensive refusal: wrong stream or missing synthetic terminal
    // must not return a measured count. No old/vulnerable implementation tested.
    {
        Fixture f; if(opti_pm_fixture_begin(&c,&f.value)!=OPM_OK)return 17;
        const auto q=c.qpc_first+1;
        if(emit(f.value,c,a,true,q)!=OPM_OK||emit(f.value,c,b,false,q+1)!=OPM_OK||
           emit(f.value,c,a,true,q+2,0x4567)!=OPM_EVENT_REJECTED)return 18;
        OpmSummary s{};auto t=terminal(c);
        if(opti_pm_fixture_finish(f.value,&t,&s)!=OPM_EVENT_REJECTED||s.matched_measure_pairs)return 19;
    }
    {
        Fixture f;if(opti_pm_fixture_begin(&c,&f.value)!=OPM_OK||!fill(f.value,c,a,b))return 20;
        auto t=terminal(c);t.provider_events_lost=0; // synthetic source must NOT fabricate zero native loss
        OpmSummary s{};if(opti_pm_fixture_finish(f.value,&t,&s)!=OPM_TERMINAL_UNKNOWN||s.matched_measure_pairs)return 21;
    }
    if(!child.finish())return 22;
    std::puts("PASS: pinned parser synthetic agreement; native provider/target capture/display unqualified");return 0;
}
